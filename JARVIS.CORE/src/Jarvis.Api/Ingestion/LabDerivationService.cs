using System.Text;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Ingestion;

/// <summary>
/// ADR 0048: one owner request for a cited lesson and one original question from one stored page. Three steps, as for fetches:
/// <list type="number">
/// <item>Decide and record in one transaction: the switch, replay and conflict, eligibility (§2) and the bounds (§5). Nothing is
/// reserved or called on a refusal.</item>
/// <item>Call the model outside any transaction, through the shared text-reasoning path, which reserves the worst-case cost under the
/// owner's global policy before dispatch and blocks automatic replay (ADR 0044). The route profile is <see cref="Profile"/>; until it
/// is configured the call is refused there.</item>
/// <item>Store in one transaction that re-checks the epoch and eligibility. A failed check rejects the whole answer and keeps none of its
/// text; only numbers are recorded.</item>
/// </list>
/// </summary>
/// <summary>A source's lessons for the owner, and whether asking for one is switched on.</summary>
public sealed record LabLessonsView(bool Enabled, IReadOnlyList<LabDerivedItemRecord> Items);

public sealed class LabDerivationService(ICoreTransaction transaction, IPrivacyReader privacy, ITextReasoningProvider reasoning, TimeProvider clock,
    IConfiguration configuration)
{
    public const string EnabledKey = "Lab:Derivation:Enabled";
    /// <summary>The browser owner step-up scope a request needs: it spends money (ADR 0048 §1).</summary>
    public const string DeriveScope = "lab.derive";
    public const string Profile = "LabDerivation";
    public const string OwnerScope = LabSourceService.OwnerScope;
    // Within the default output cap of every reviewed text profile, so a default-configured route accepts it. GSG-M1: when the owner
    // reviews an explicit AI:LabDerivation:MaxOutputTokens (a thinking model needs room for thinking plus the lesson), that cap governs.
    public const int OutputLimit = 2_000;
    public int? RequestedOutputLimit() =>
        string.IsNullOrWhiteSpace(configuration[ConfigKeys.AiProfilePrefix(Profile) + ConfigKeys.MaxOutputTokens]) ? OutputLimit : null;

    private sealed record Start(LabDerivationRequestRecord Request, string? Text, SourceProvenance? Provenance);

    public async Task<LabDerivationRequestRecord> DeriveAsync(LabActor actor, Guid requestId, string sourceKey, int versionSequence, CancellationToken ct = default)
    {
        Guard.Require(actor.Owner, 403, "Only the owner can ask for a lesson.");
        // The operator's switch: off by default, and never changed by any code path.
        Guard.Require(bool.TryParse(configuration[EnabledKey], out var enabled) && enabled, 503, "Lessons from Lab sources are switched off on this Core.");
        Guard.Require(requestId != Guid.Empty && versionSequence > 0 && !string.IsNullOrWhiteSpace(sourceKey), 400, "A request ID, a source and a version are required.");
        var status = await privacy.StatusAsync(ct);
        var epoch = PrivacyContext.Epoch ?? status.Epoch;
        // Fenced to the data epoch it started in, so an erasure during the call makes the store step refuse instead of writing.
        using var fence = PrivacyContext.Enter(epoch);

        // 1. Decide and record, then commit before any spend.
        var start = await transaction.ExecuteAsync(async writes =>
        {
            if (await writes.ReadLabDerivationRequestAsync(OwnerScope, requestId) is { } earlier)
            {
                Guard.Require(earlier.State != LabDerivationState.Retired, 410, LabRetention.RetiredRequest);   // ADR 0075
                Guard.Require(earlier.SourceKey == sourceKey && earlier.VersionSequence == versionSequence, 409, "That request ID was already used for a different page.");
                Guard.Require(earlier.State is not (LabDerivationState.Preparing or LabDerivationState.Dispatched), 409,
                    "That request is still in progress or was interrupted. It is never retried automatically; send a new request.");
                return new Start(earlier, null, null);          // a finished request: its recorded outcome, never a second call
            }
            var (refusal, version, _, _) = await EligibleAsync(writes, sourceKey, versionSequence);
            Guard.Require(refusal is null, 409, refusal ?? "");
            Guard.Require(await writes.CountLabDerivationRequestsAsync(OwnerScope) < LabDerivationLimits.RequestsPerOwner, 409, "Too many lesson requests are recorded.");
            Guard.Require(await writes.CountLabDerivedItemsAsync(OwnerScope, sourceKey, versionSequence) < LabDerivationLimits.ItemsPerVersion, 409,
                "This page already has the most lessons it can have.");
            Guard.Require(await writes.CountLabDerivedItemsAsync(OwnerScope) < LabDerivationLimits.ItemsPerOwner, 409, "Lab lesson storage is full.");
            var request = new LabDerivationRequestRecord(OwnerScope, requestId, sourceKey, versionSequence, LabDerivationState.Preparing, epoch, clock.GetUtcNow());
            await writes.SaveLabDerivationRequestAsync(request);
            return new Start(request, version!.Text, new SourceProvenance(new Uri(version.Url), version.Title, version.RetrievedAt, version.Licence, version.ContentHash));
        }, ct);
        if (start.Text is null) return start.Request;

        // Recorded as dispatched before the call: an interruption from here on is an unknown outcome, never retried automatically.
        var dispatched = start.Request with { State = LabDerivationState.Dispatched };
        await transaction.ExecuteAsync(async writes => { await writes.SaveLabDerivationRequestAsync(dispatched); return 0; }, ct);

        // 2. The model, outside any transaction. Only the framed page and the fixed instruction are sent.
        var prompt = LabDerivationPrompt.Build(start.Provenance!, start.Text);
        TextReasoningResult result;
        try
        {
            result = await reasoning.ReasonAsync(new TextReasoningTask(requestId, requestId, Profile, TextCapability.JsonReasoning, ReasoningDataClass.Public,
                AllowCloudProcessing: true, prompt.Instruction, [new ReasoningMessage(ChatRoles.User, prompt.FramedPage)], UsageLane.Background, RequestedOutputLimit(),
                DoNotCacheResult: true), ct);   // the reply is checked here and kept only as a lesson that passed (LDERIV2)
        }
        catch (DomainException refused)
        {
            // LDERIV1: what happened is read from the shared path's own records, never assumed.
            //  - An uncertain attempt or an unsettled hold: the outcome is unknown and the cost is still held, so the request stays
            //    Dispatched (never retried, a replay is a conflict) until reconciliation.
            //  - No reservation and no dispatched attempt: refused before any spend.
            //  - Otherwise a settled failure, paid if the settled cost was more than nothing.
            await transaction.ExecuteAsync(async writes =>
            {
                writes.Runtime.ProviderResults.Remove(requestId);
                var attempt = writes.Runtime.ProviderAttempts.GetValueOrDefault(requestId);
                var reservation = writes.Runtime.UsageReservations.GetValueOrDefault(requestId);
                var recorded = attempt?.Outcome == ProviderAttemptOutcome.Uncertain || reservation is { ActualUsd: null } or { ReconciliationRequired: true }
                    ? dispatched with { ReservationId = reservation?.Id, Reason = Bound(refused.Message) }
                    : reservation is null && (attempt is null || attempt.Outcome == ProviderAttemptOutcome.Refused)
                        ? dispatched with { State = LabDerivationState.Refused, Paid = false, ReservationId = null, Reason = Bound(refused.Message), CompletedAt = clock.GetUtcNow() }
                        : dispatched with { State = LabDerivationState.Failed, Paid = reservation?.ActualUsd is > 0m, ReservationId = reservation?.Id,
                            Reason = Bound(refused.Message), CompletedAt = clock.GetUtcNow() };
                await writes.SaveLabDerivationRequestAsync(recorded);
                return 0;
            }, CancellationToken.None);
            throw;
        }

        // Checks run on the reply outside the transaction; nothing of the reply is kept unless every check passed.
        var answer = LabDerivationPrompt.Parse(result.Text);
        var checks = LabDerivationChecks.Run(answer, start.Text, prompt.Nonce, LabDerivationPrompt.Instruction);
        var route = Bound(result.Route.Provider + "/" + result.Route.Model, 200);

        // 3. Store, behind the fence. The transaction refuses across an erasure, so then nothing at all is written.
        return await transaction.ExecuteAsync(async writes =>
        {
            async Task<LabDerivationRequestRecord> Finish(LabDerivationState state, string? reason, string? rejected = null)
            {
                // LDERIV-L1: paid and the reservation are read from the reservation itself. A defence in depth for LDERIV2: no raw reply
                // for this request is left in the shared cache, whatever the outcome.
                writes.Runtime.ProviderResults.Remove(requestId);
                var reservation = writes.Runtime.UsageReservations.GetValueOrDefault(requestId);
                var finished = dispatched with { State = state, ModelRoute = route, Paid = reservation is null || reservation.ActualUsd is null or > 0m,
                    ReservationId = reservation?.Id, RejectedCheck = rejected, Reason = Bound(reason), CompletedAt = clock.GetUtcNow() };
                await writes.SaveLabDerivationRequestAsync(finished);
                return finished;
            }
            // Eligibility again: a pause, exclusion, purge or material terms change during the call discards the answer.
            var (refusal, version, record, terms) = await EligibleAsync(writes, sourceKey, versionSequence);
            if (refusal is not null) return await Finish(LabDerivationState.Discarded, refusal);
            if (await writes.CountLabDerivedItemsAsync(OwnerScope, sourceKey, versionSequence) >= LabDerivationLimits.ItemsPerVersion ||
                await writes.CountLabDerivedItemsAsync(OwnerScope) >= LabDerivationLimits.ItemsPerOwner)
                return await Finish(LabDerivationState.Discarded, "The lesson limit was reached during the request.");

            if (!LabDerivationChecks.AllPassed(checks))
            {
                await writes.AddLabValidationRecordsAsync(checks.Select(c => Record(c, null)).ToArray());
                var first = checks.First(c => !c.Passed).Check.ToString();
                return await Finish(LabDerivationState.Rejected, "The answer failed a check and was not kept.", first);
            }
            var id = Guid.NewGuid();
            var content = JsonSerializer.Serialize(answer);
            await writes.AddLabDerivedItemAsync(new LabDerivedItemRecord(OwnerScope, id, requestId, sourceKey, versionSequence, version!.ContentHash, terms!.Sequence,
                terms.Licence, Bound($"{record!.Name}, {version.Url} ({terms.Licence})", 500)!, version.PrivateUseOnly || terms.PrivateUseOnly, route!,
                LabDerivedItemStatus.Draft, content, Encoding.UTF8.GetByteCount(content), clock.GetUtcNow(), 1));
            await writes.AddLabValidationRecordsAsync(checks.Select(c => Record(c, id)).ToArray());
            return await Finish(LabDerivationState.Stored, null);
        }, ct);
        LabValidationRecord Record(LabCheckResult c, Guid? item) => new(OwnerScope, requestId, c.Check.ToString(), c.Passed, c.Count, c.Position, c.Length, item);
    }

    // ADR 0048 §2: approved, allowed to derive exercises, the version stored with its text, and stored under the current terms. The
    // strict reading of "or under terms that differ only immaterially" is taken: any later terms check makes the version ineligible.
    private static async Task<(string? Refusal, LabSourceVersionRecord? Version, LabSourceRecord? Record, LabSourceTermsRecord? Terms)> EligibleAsync(
        ICoreTransactionWrites writes, string sourceKey, int versionSequence)
    {
        var record = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == sourceKey);
        if (record is null) return ("There's no source with that key.", null, null, null);
        var terms = await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, sourceKey);
        var entry = LabSourceService.EntryOf(record, terms);
        if (entry.State != SourceState.Approved || terms is null || (SourceRegistryPolicy.Permitted(entry) & SourceOperation.DeriveExercise) == 0)
            return ("This source isn't approved for lessons.", null, record, terms);
        var version = await writes.ReadLabSourceVersionTextAsync(OwnerScope, sourceKey, versionSequence);
        if (version is not { Status: LabSourceVersionStatus.Stored, Text.Length: > 0 }) return ("That page isn't stored.", null, record, terms);
        if (version.TermsSequence != terms.Sequence) return ("That page was stored under earlier terms. Fetch it again first.", null, record, terms);
        return (null, version, record, terms);
    }

    public const int MaximumListed = 50;

    /// <summary>A source's lessons, newest first, for the owner (ADR 0048 §8), and whether lessons are switched on.</summary>
    public async Task<LabLessonsView> ListAsync(LabActor actor, string sourceKey, CancellationToken ct = default)
    {
        Guard.Require(actor.Owner, 403, "Only the owner can see lessons.");
        var items = await transaction.ExecuteAsync(writes => writes.ListLabDerivedItemsAsync(OwnerScope, sourceKey, MaximumListed), ct);
        return new(bool.TryParse(configuration[EnabledKey], out var enabled) && enabled, items);
    }

    /// <summary>
    /// The owner accepts or rejects a lesson (ADR 0048 §8). A withdrawn lesson can't be changed; the revision guards against a
    /// concurrent change. Accepting doesn't put the question into practice: that is separate work (V12-08).
    /// </summary>
    public Task<LabDerivedItemRecord> ReviewAsync(LabActor actor, Guid id, int expectedRevision, bool accept, CancellationToken ct = default)
    {
        Guard.Require(actor.Owner, 403, "Only the owner can review a lesson.");
        return transaction.ExecuteAsync(async writes =>
        {
            var item = await writes.ReadLabDerivedItemAsync(OwnerScope, id);
            Guard.Require(item is not null, 404, "There's no lesson with that ID.");
            Guard.Require(item!.Status != LabDerivedItemStatus.Withdrawn, 409, "That lesson was withdrawn with its source.");
            // ADR 0049 §2: accept and reject move only between Draft, Accepted and Rejected; a lesson in practice, retired or quarantined
            // is changed only by its own actions.
            Guard.Require(item.Status is LabDerivedItemStatus.Draft or LabDerivedItemStatus.Accepted or LabDerivedItemStatus.Rejected, 409,
                "That lesson is in practice or was taken out of it, so it can't be accepted or rejected now.");
            Guard.Require(item.Revision == expectedRevision, 409, "That lesson changed. Reload it.");
            var reviewed = item with { Status = accept ? LabDerivedItemStatus.Accepted : LabDerivedItemStatus.Rejected, Revision = item.Revision + 1 };
            await writes.SaveLabDerivedItemAsync(reviewed);
            return reviewed;
        }, ct);
    }

    private static string? Bound(string? text, int max = 300) => text is { } t && t.Length > max ? t[..max] : text;
}
