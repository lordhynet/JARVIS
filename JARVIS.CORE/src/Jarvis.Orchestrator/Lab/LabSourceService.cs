using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>A source as the owner sees it: what's stored, its current terms check, and what the registry permits right now.</summary>
public sealed record LabSourceView(string Key, string Name, string Root, SourceState State, SourceOperation Requested, bool NeverFetch,
    long Revision, TermsCheck? Terms, SourceOperation Permitted, bool MayFetch,
    // ADR 0049 owner answer 2: the practice topic a published lesson from this source goes under; null until the owner sets it.
    LearningDomain? PracticeDomain = null);

// SetPracticeTopic (ADR 0049) is appended, so stored and sent action values keep their meaning.
public enum LabSourceAction { RecordTerms, Approve, SetRequested, SetNeverFetch, Pause, Exclude, RestoreToProposed, SetPracticeTopic }

/// <summary>
/// One stored page of a source as the owner sees it (ADR 0047): where and when it was fetched, under which terms, and what became
/// of it. Never the page text.
/// </summary>
public sealed record LabSourceVersionView(int Sequence, string Url, string Title, LabStoredMode StoredMode, long TextBytes, DateTimeOffset RetrievedAt,
    string Licence, bool PrivateUseOnly, LabSourceVersionStatus Status, string? QuarantineReason, DateTimeOffset? TextPurgedAt, string ContentHash);

/// <summary>The newest stored pages of a source, and how many there are in all.</summary>
public sealed record LabSourceVersionsView(string Key, int Total, IReadOnlyList<LabSourceVersionView> Newest);

/// <summary>One owner action on a source, against the revision the owner last saw.</summary>
public sealed record LabSourceCommand(LabSourceAction Action, long BaseRevision, TermsCheck? Terms = null, SourceOperation? Requested = null,
    LearningDomain? PracticeDomain = null);

/// <summary>
/// ADR 0045: the source registry's owner actions applied to storage. Each call is one Core transaction:
/// <list type="number">
/// <item>Authority: the owner only (a Lab device grant is not owner authority); the scope is fixed, never from a request body. The
/// privacy epoch is fenced by the request's <see cref="PrivacyContext"/> and the transaction commit; an erased Core refuses writes.</item>
/// <item>The seed is inserted first when keys are missing (never approving, never touching existing rows), so the defaults are
/// present on first use and again after an erasure and reopen.</item>
/// <item>The base revision must be current (a stale base is a conflict and nothing is written).</item>
/// <item>The change-history cap refuses further actions except pause and exclude.</item>
/// <item><see cref="SourceRegistryActions"/> decides; the result, any terms check and one change row are written, each change and
/// terms check taking the next per-source sequence.</item>
/// </list>
/// </summary>
public sealed class LabSourceService(ICoreTransaction transaction, IPrivacyReader privacy, TimeProvider clock, LabNotebookService? lab = null)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;

    public async Task<IReadOnlyList<LabSourceView>> ListAsync(LabActor actor, CancellationToken ct = default)
    {
        RequireOwner(actor);
        if (Erased(await privacy.StatusAsync(ct))) return [];
        return await transaction.ExecuteAsync(async writes =>
        {
            await SeedAsync(writes);
            var views = new List<LabSourceView>();
            foreach (var record in await writes.ListLabSourcesAsync(OwnerScope)) views.Add(View(await Entry(writes, record), record.Revision, record.PracticeDomain));
            return (IReadOnlyList<LabSourceView>)views;
        }, ct);
    }

    /// <summary>
    /// What has been fetched, per source (supplement §3: sources, last run, quarantined items and failures). Owner only, read-only,
    /// counted from committed rows, and only for sources that have any stored version or fetch request. No page text is read.
    /// </summary>
    public async Task<IReadOnlyList<LabSourceIngestionTally>> IngestionSummaryAsync(LabActor actor, CancellationToken ct = default)
    {
        RequireOwner(actor);
        if (Erased(await privacy.StatusAsync(ct))) return [];
        return await transaction.ExecuteAsync(writes => writes.TallyLabIngestionAsync(OwnerScope), ct);
    }

    public const int MaximumVersionsListed = 50;

    /// <summary>
    /// What has been fetched and stored for one source (ADR 0047), newest first, at most <see cref="MaximumVersionsListed"/>. Owner
    /// only. Manifests only: the stored text is never returned here. Read-only: nothing is seeded or changed.
    /// </summary>
    public async Task<LabSourceVersionsView> VersionsAsync(LabActor actor, string key, CancellationToken ct = default)
    {
        RequireOwner(actor);
        return await VersionsCoreAsync(key, authority: null, ct);
    }

    /// <summary>
    /// The same list for a granted Lab device (ADR 0047: stored versions on the phone). Read-only and manifests only; the device's
    /// current credential, Lab grant and unlocked report are re-checked inside the transaction. No PIN is needed to read.
    /// </summary>
    public async Task<LabSourceVersionsView> VersionsForDeviceAsync(LabActor actor, string key, CancellationToken ct = default)
    {
        Guard.Require(lab is not null && actor is { Owner: false, DeviceId.Length: > 0 }, 403, "Lab access is not granted to this device.");
        return await VersionsCoreAsync(key, writes => lab!.RequireAuthorityAsync(writes, actor), ct);
    }

    private async Task<LabSourceVersionsView> VersionsCoreAsync(string key, Func<ICoreTransactionWrites, Task>? authority, CancellationToken ct)
    {
        Guard.Require(!Erased(await privacy.StatusAsync(ct)), 404, "There's no source with that key.");
        return await transaction.ExecuteAsync(async writes =>
        {
            if (authority is not null) await authority(writes);
            Guard.Require((await writes.ListLabSourcesAsync(OwnerScope)).Any(x => x.Key == key), 404, "There's no source with that key.");
            var newest = await writes.ListLabSourceVersionsAsync(OwnerScope, key, MaximumVersionsListed);
            return new LabSourceVersionsView(key, await writes.CountLabSourceVersionsAsync(OwnerScope, key), newest.Select(v => new LabSourceVersionView(
                v.Sequence, v.Url, v.Title, v.StoredMode, v.TextBytes, v.RetrievedAt, v.Licence, v.PrivateUseOnly, v.Status, v.QuarantineReason, v.TextPurgedAt,
                v.ContentHash)).ToArray());
        }, ct);
    }

    /// <summary>
    /// The registry as the ingestion pipeline needs it: one short transaction, committed before any network I/O (ADR 0045). The
    /// pipeline decides on this snapshot; a later effect fence re-checks before storing anything.
    /// </summary>
    public async Task<IReadOnlyList<SourceEntry>> SnapshotAsync(CancellationToken ct = default)
    {
        if (Erased(await privacy.StatusAsync(ct))) return [];
        return await transaction.ExecuteAsync(async writes =>
        {
            var entries = new List<SourceEntry>();
            foreach (var record in await writes.ListLabSourcesAsync(OwnerScope)) entries.Add(await Entry(writes, record));
            return (IReadOnlyList<SourceEntry>)entries;
        }, ct);
    }

    public Task<LabSourceView> AddAsync(LabActor actor, SourceEntry candidate, CancellationToken ct = default)
    {
        RequireOwner(actor);
        RequireStorable(candidate);
        return transaction.ExecuteAsync(async writes =>
        {
            await SeedAsync(writes);
            var existing = new List<SourceEntry>();
            foreach (var record in await writes.ListLabSourcesAsync(OwnerScope)) existing.Add(await Entry(writes, record));
            var decision = SourceRegistryActions.Add(candidate, existing);
            Guard.Require(decision.Allowed, existing.Count >= SourceRegistryActions.MaximumSources ? 409 : 400, decision.Refusal ?? "Refused.");
            var added = decision.Result!;
            var now = clock.GetUtcNow();
            var sequence = 1;
            if (added.Terms is { } terms) await writes.AddLabSourceTermsAsync(TermsRecord(added.Key, sequence++, terms, now));
            await writes.AddLabSourceChangeAsync(new(OwnerScope, added.Key, sequence++, "Add", (int)added.State, (int)added.State, 1, now));
            await writes.SaveLabSourceAsync(Record(added, 1, sequence, now, now, nextVersionSequence: 1));
            return View(added, 1);
        }, ct);
    }

    public Task<LabSourceView> ApplyAsync(LabActor actor, string key, LabSourceCommand command, CancellationToken ct = default)
    {
        RequireOwner(actor);
        Validate(command);
        return ApplyCoreAsync(key, command, origin: null, authority: null, ct);
    }

    /// <summary>
    /// The registry as a granted Lab device may see it (ADR 0045: the owner's controls are on the phone too). Read-only: the
    /// device's current credential, Lab grant and unlocked report are re-checked inside the transaction. Nothing is seeded by a
    /// device; an untouched registry is empty until the owner opens it.
    /// </summary>
    public async Task<IReadOnlyList<LabSourceView>> ListForDeviceAsync(LabActor actor, CancellationToken ct = default)
    {
        Guard.Require(lab is not null && actor is { Owner: false, DeviceId.Length: > 0 }, 403, "Lab access is not granted to this device.");
        if (Erased(await privacy.StatusAsync(ct))) return [];
        return await transaction.ExecuteAsync(async writes =>
        {
            await lab!.RequireAuthorityAsync(writes, actor);
            var views = new List<LabSourceView>();
            foreach (var record in await writes.ListLabSourcesAsync(OwnerScope)) views.Add(View(await Entry(writes, record), record.Revision, record.PracticeDomain));
            return (IReadOnlyList<LabSourceView>)views;
        }, ct);
    }

    /// <summary>
    /// ADR 0046: one owner action from the phone, authorised by a verified PIN step-up for exactly this action. The device never
    /// becomes the owner: the proof must be for this device, this scope, this epoch and this target, and the device's credential,
    /// Lab grant and unlocked report are re-checked in the same transaction that applies the action. The change records the
    /// device as its origin.
    /// </summary>
    public async Task<LabSourceView> ApplyFromPhoneAsync(LabActor actor, LabPhoneStepUp proof, string key, LabSourceCommand command, CancellationToken ct = default)
    {
        Guard.Require(lab is not null && actor is { Owner: false, DeviceId.Length: > 0 }, 403, "Lab access is not granted to this device.");
        Validate(command);
        var status = await privacy.StatusAsync(ct);
        Guard.Require(proof.DeviceId == actor.DeviceId && proof.Scope == LabSourcePin.Scope && proof.Epoch == status.Epoch &&
            proof.Target == TargetOf(key, command), 403, "The PIN check was for a different request.");
        return await ApplyCoreAsync(key, command, origin: actor.DeviceId, authority: writes => lab!.RequireAuthorityAsync(writes, actor), ct);
    }

    /// <summary>
    /// What a PIN challenge is bound to for an action: the source, the action, the revision, and the SHA-256 of the action's
    /// payload in a fixed form (the terms check for a terms action, the operations for a request change, otherwise empty).
    /// </summary>
    public static LabSourcePinTarget TargetOf(string key, LabSourceCommand command)
    {
        var payload = command.Action switch
        {
            LabSourceAction.RecordTerms when command.Terms is { } t => string.Join('\n', "terms", t.TermsUrl.AbsoluteUri,
                t.CheckedOn.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), Length(t.Reviewer), Length(t.Licence), Length(t.Evidence),
                ((int)t.Allowed).ToString(System.Globalization.CultureInfo.InvariantCulture), t.PrivateUseOnly ? "1" : "0"),
            LabSourceAction.SetRequested when command.Requested is { } r => "requested\n" + ((int)r).ToString(System.Globalization.CultureInfo.InvariantCulture),
            LabSourceAction.SetPracticeTopic when command.PracticeDomain is { } d => "topic\n" + ((int)d).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
        var hash = payload is null ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
        return new(key, command.Action.ToString(), command.BaseRevision, hash);
        // Each text field is written with its length first, so no field's content can be mistaken for a field boundary.
        static string Length(string text) => text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + text;
    }

    /// <summary>The request-shape checks shared by the browser and phone paths. Malformed input is 400 and nothing is written.</summary>
    public static void Validate(LabSourceCommand command)
    {
        Guard.Require(command.BaseRevision > 0, 400, "The base revision is required.");
        // SVC3: malformed input is a bad request (400), never a conflict; conflicts (409) are revision, cap and state refusals.
        Guard.Require(Enum.IsDefined(command.Action), 400, "Unknown action.");
        if (command.Action == LabSourceAction.RecordTerms)
        {
            Guard.Require(command.Terms is not null, 400, "A terms check is required.");
            RequireStorable(command.Terms!);
        }
        if (command.Action == LabSourceAction.SetRequested)
        {
            Guard.Require(command.Requested is not null, 400, "The requested operations are required.");
            Guard.Require((command.Requested!.Value & ~SourceRegistryActions.KnownOperations) == SourceOperation.None, 400, "That isn't a known operation.");
        }
        if (command.Action == LabSourceAction.SetPracticeTopic)
            Guard.Require(command.PracticeDomain is { } domain && Enum.IsDefined(domain), 400, "Choose a practice topic.");
    }

    private Task<LabSourceView> ApplyCoreAsync(string key, LabSourceCommand command, string? origin, Func<ICoreTransactionWrites, Task>? authority,
        CancellationToken ct)
    {
        return transaction.ExecuteAsync(async writes =>
        {
            if (authority is not null) await authority(writes);
            // Only the owner seeds: a device never creates registry rows, here or when it lists the registry.
            if (origin is null) await SeedAsync(writes);
            var record = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == key);
            Guard.Require(record is not null, 404, "There's no source with that key.");
            Guard.Require(record!.Revision == command.BaseRevision, 409,
                $"The source has changed since you last looked (it's now at revision {record.Revision}). Reload it and try again.");
            Guard.Require(await writes.CountLabSourceChangesAsync(OwnerScope, key) < SourceRegistryActions.MaximumChanges
                || SourceRegistryActions.AllowedAtChangeCap(command.Action.ToString()), 409,
                "This source's change history is full. It can still be paused or excluded.");
            var entry = await Entry(writes, record);
            // SVC3: an incomplete terms check is malformed input (400, nothing written), as ADR 0045 says.
            if (command.Action == LabSourceAction.RecordTerms && SourceRegistryPolicy.Problems(entry with { Terms = command.Terms }) is { Count: > 0 } problems)
                throw new DomainException(400, problems[0]);
            var decision = command.Action switch
            {
                LabSourceAction.RecordTerms => command.Terms is { } terms
                    ? SourceRegistryActions.RecordTerms(entry, terms, await writes.CountLabSourceTermsAsync(OwnerScope, key))
                    : SourceDecision.Refuse("A terms check is required."),
                LabSourceAction.Approve => SourceRegistryActions.Approve(entry),
                LabSourceAction.SetRequested => command.Requested is { } requested
                    ? SourceRegistryActions.SetRequested(entry, requested)
                    : SourceDecision.Refuse("The requested operations are required."),
                LabSourceAction.SetNeverFetch => SourceRegistryActions.SetNeverFetch(entry),
                LabSourceAction.Pause => SourceRegistryActions.Pause(entry),
                LabSourceAction.Exclude => SourceRegistryActions.Exclude(entry),
                LabSourceAction.RestoreToProposed => SourceRegistryActions.RestoreToProposed(entry),
                // ADR 0049 (ADR4950-L1): the topic changes nothing the registry decides, so the state is kept (an approved source stays
                // approved); an excluded source is refused, like a change to its requested operations.
                LabSourceAction.SetPracticeTopic => entry.State == SourceState.Excluded
                    ? SourceDecision.Refuse("An excluded source can't be given a practice topic.")
                    // LTOP-L1: as for SetRequested (ACT2), setting the topic it already has changes nothing and writes nothing.
                    : command.PracticeDomain == record.PracticeDomain ? SourceDecision.Refuse("Nothing would change.")
                    : new SourceDecision(entry, null),
                _ => SourceDecision.Refuse("Unknown action."),
            };
            Guard.Require(decision.Allowed, 409, decision.Refusal ?? "Refused.");
            var result = decision.Result!;
            var now = clock.GetUtcNow();
            var sequence = record.NextSequence;
            var revision = record.Revision + 1;
            if (command.Action == LabSourceAction.RecordTerms) await writes.AddLabSourceTermsAsync(TermsRecord(key, sequence++, result.Terms!, now));
            await writes.AddLabSourceChangeAsync(new(OwnerScope, key, sequence++, command.Action.ToString(), (int)entry.State, (int)result.State, revision, now, origin));
            // ADR 0047: excluding a source deletes its stored page text (hashes and metadata stay as tombstones).
            if (command.Action == LabSourceAction.Exclude) await writes.PurgeLabSourceTextAsync(OwnerScope, key, now);
            // ADR 0048 (owner answer 3): excluding a source also withdraws its lessons and deletes their text; ADR 0049 §6: and removes
            // every copy of the practice cards made from them.
            if (command.Action == LabSourceAction.Exclude) await LabPracticeRemoval.WithdrawAsync(writes, OwnerScope, key, now);
            // ADR 0049 §5: any other action after which the source can't give lessons (not approved, or not permitted to derive exercises,
            // which covers pause, restore to proposed, a material terms change, narrowing the operations and never-fetch) quarantines
            // its published lessons and removes their cards. An immaterial terms change keeps the source approved, so nothing moves.
            else if (!(result.State == SourceState.Approved && (SourceRegistryPolicy.Permitted(result) & SourceOperation.DeriveExercise) != 0))
                await LabPracticeRemoval.QuarantineAsync(writes, OwnerScope, key, LabPracticeRemoval.ReasonFor(command.Action), now);
            // VERSTORE1: owner actions keep the version sequence. LPST1: every action but SetPracticeTopic keeps the practice topic.
            var topic = command.Action == LabSourceAction.SetPracticeTopic ? command.PracticeDomain : record.PracticeDomain;
            await writes.SaveLabSourceAsync(Record(result, revision, sequence, record.CreatedAt, now, record.NextVersionSequence) with { PracticeDomain = topic });
            return View(result, revision, topic);
        }, ct);
    }

    // Seed import (ADR 0045): only keys that are absent, always proposed, never touching existing rows. Called inside a write
    // transaction, which an erased Core refuses, so nothing is seeded while erased.
    private async Task SeedAsync(ICoreTransactionWrites writes)
    {
        var existing = await writes.ListLabSourcesAsync(OwnerScope);
        var keys = existing.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var roots = existing.Select(x => x.NormalizedRoot).ToHashSet(StringComparer.Ordinal);
        var count = existing.Count;
        var now = clock.GetUtcNow();
        // SVC2: a seed whose key OR root is already present is skipped (an owner may have added that site under another key), and
        // seeding stops at the registry cap, so a seed can never make the registry unusable.
        foreach (var seed in SourceRegistrySeed.Entries)
        {
            if (count >= SourceRegistryActions.MaximumSources) break;
            if (keys.Contains(seed.Key) || roots.Contains(SourceRegistryActions.NormalizedRoot(seed.Root))) continue;
            count++;
            var entry = seed with { State = SourceState.Proposed };
            var sequence = 1;
            if (entry.Terms is { } terms) await writes.AddLabSourceTermsAsync(TermsRecord(entry.Key, sequence++, terms, now));
            await writes.AddLabSourceChangeAsync(new(OwnerScope, entry.Key, sequence++, "Seed", (int)SourceState.Proposed, (int)SourceState.Proposed, 1, now));
            await writes.SaveLabSourceAsync(Record(entry, 1, sequence, now, now, nextVersionSequence: 1));
        }
    }

    private static void RequireOwner(LabActor actor) =>
        Guard.Require(actor.Owner, 403, "Only the owner can manage the source registry.");

    // SVC3: while Core is erased there's nothing to list, but a request from before the erasure is told to reconnect (409),
    // exactly as a write would be.
    private static bool Erased(PrivacyStatus status)
    {
        if (!status.Erased) return false;
        Guard.Require(PrivacyContext.Epoch is null || PrivacyContext.Epoch == status.Epoch, 409,
            "This request predates data erasure. Reconnect before continuing.");
        return true;
    }

    // SVC1: the stored column sizes, checked before any write so an oversized value is a clear 400, never a database error.
    public const int MaximumName = 200, MaximumAddress = 2048, MaximumReviewer = 200, MaximumLicence = 200, MaximumEvidence = 4000;

    private static void RequireStorable(SourceEntry entry)
    {
        Guard.Require(entry.Name.Length <= MaximumName, 400, $"The name is longer than {MaximumName} characters.");
        Guard.Require(!entry.Root.IsAbsoluteUri || entry.Root.AbsoluteUri.Length <= MaximumAddress, 400, $"The root is longer than {MaximumAddress} characters.");
        if (entry.Terms is { } terms) RequireStorable(terms);
    }

    private static void RequireStorable(TermsCheck terms)
    {
        Guard.Require(!terms.TermsUrl.IsAbsoluteUri || terms.TermsUrl.AbsoluteUri.Length <= MaximumAddress, 400, $"The terms address is longer than {MaximumAddress} characters.");
        Guard.Require(terms.Reviewer.Length <= MaximumReviewer, 400, $"The reviewer is longer than {MaximumReviewer} characters.");
        Guard.Require(terms.Licence.Length <= MaximumLicence, 400, $"The licence is longer than {MaximumLicence} characters.");
        Guard.Require(terms.Evidence.Length <= MaximumEvidence, 400, $"The evidence is longer than {MaximumEvidence} characters.");
    }

    private static async Task<SourceEntry> Entry(ICoreTransactionWrites writes, LabSourceRecord record) =>
        EntryOf(record, await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, record.Key));

    /// <summary>The registry entry for a stored source and its current terms check (null when none is recorded).</summary>
    public static SourceEntry EntryOf(LabSourceRecord record, LabSourceTermsRecord? terms)
    {
        return new SourceEntry(record.Key, record.Name, new Uri(record.Root), (SourceState)record.State, (SourceOperation)record.Requested,
            terms is null ? null : new TermsCheck(new Uri(terms.TermsUrl), terms.CheckedOn, terms.Reviewer, terms.Licence, terms.Evidence,
                (SourceOperation)terms.Allowed, terms.PrivateUseOnly),
            record.NeverFetch);
    }

    private static LabSourceRecord Record(SourceEntry entry, long revision, int nextSequence, DateTimeOffset created, DateTimeOffset updated,
        int nextVersionSequence) =>
        new(OwnerScope, entry.Key, entry.Name, entry.Root.AbsoluteUri, SourceRegistryActions.NormalizedRoot(entry.Root), (int)entry.State,
            (int)entry.Requested, entry.NeverFetch, revision, nextSequence, created, updated, nextVersionSequence);

    private static LabSourceTermsRecord TermsRecord(string key, int sequence, TermsCheck terms, DateTimeOffset now) =>
        new(OwnerScope, key, sequence, terms.CheckedOn, terms.TermsUrl.AbsoluteUri, terms.Reviewer, terms.Licence, terms.Evidence,
            (int)terms.Allowed, terms.PrivateUseOnly, now);

    private static LabSourceView View(SourceEntry entry, long revision, LearningDomain? practiceDomain = null) =>
        new(entry.Key, entry.Name, entry.Root.AbsoluteUri, entry.State, entry.Requested, entry.NeverFetch, revision, entry.Terms,
            SourceRegistryPolicy.Permitted(entry), SourceRegistryPolicy.MayFetch(entry), practiceDomain);
}
