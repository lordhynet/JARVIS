using System.Text;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Ingestion;

/// <summary>
/// ADR 0047: one owner-requested fetch of one page, stored as a source version. Three steps:
/// <list type="number">
/// <item><b>Before</b> (one short transaction, committed before any network use): fails fast with nothing written when real
/// fetching is switched off, the address is invalid or outside the source's root, the source is missing or not cleared to store,
/// a bound is reached, or the request id is a replay; otherwise records the request as started with the storage mode, terms
/// sequence and data epoch it saw.</item>
/// <item><b>Fetch</b>, outside any transaction, through the ingestion pipeline.</item>
/// <item><b>After</b> (a second transaction, the fence): an erasure or epoch change writes nothing at all (the transaction itself
/// refuses); a same-epoch change to the source discards the result; otherwise the page is deduplicated, quarantined or stored.</item>
/// </list>
/// No AI is called, nothing private goes into the request, and an interrupted request is never retried automatically.
/// </summary>
public sealed class LabIngestionService(ICoreTransaction transaction, IPrivacyReader privacy, IngestionPipeline pipeline, TimeProvider clock,
    IConfiguration configuration)
{
    public const string EnabledKey = "Lab:Ingestion:Enabled";
    /// <summary>The browser owner step-up scope a fetch needs: it causes outbound network use and storage (ADR 0047).</summary>
    public const string FetchScope = "lab.ingestion.fetch";
    public const string OwnerScope = LabSourceService.OwnerScope;
    public const int MaximumVersionsPerSource = 2_000;
    public const long MaximumTextBytes = 200L * 1024 * 1024;
    public const int MaximumRequests = 10_000;
    public const int ExcerptChars = 2_000;
    public const int MaximumUrl = 2_048;
    public const int MaximumTitle = 1_000;

    private sealed record Start(LabIngestionRequestRecord Request, SourceEntry? Entry);

    public async Task<LabIngestionRequestRecord> FetchAsync(LabActor actor, Guid requestId, string sourceKey, string url, CancellationToken ct = default)
    {
        Guard.Require(actor.Owner, 403, "Only the owner can fetch a source page.");
        // The operator's switch: off by default, and never changed by any code path.
        Guard.Require(bool.TryParse(configuration[EnabledKey], out var enabled) && enabled, 503, "Fetching Lab sources is switched off on this Core.");
        Guard.Require(requestId != Guid.Empty, 400, "A request ID is required.");
        Guard.Require(Uri.TryCreate(url, UriKind.Absolute, out var requested) && url.Length <= MaximumUrl, 400, "The address must be an absolute address.");
        var status = await privacy.StatusAsync(ct);
        var epoch = PrivacyContext.Epoch ?? status.Epoch;
        // ING1: this request is fenced to the data epoch it started in, even when the caller set none, so an erase and reopen
        // during the fetch makes the second transaction refuse instead of writing into the new epoch.
        using var fence = PrivacyContext.Enter(epoch);

        // 1. Before: decide on the current registry and record the request, then commit before any network use.
        var start = await transaction.ExecuteAsync(async writes =>
        {
            if (await writes.ReadLabIngestionRequestAsync(OwnerScope, requestId) is { } earlier)
            {
                // ADR 0075: checked first, because retirement scrubs the requested address the next check compares.
                Guard.Require(earlier.State != LabIngestionState.Retired, 410, LabRetention.RetiredRequest);
                Guard.Require(earlier.SourceKey == sourceKey && earlier.RequestedUrl == url, 409, "That request ID was already used for a different page.");
                Guard.Require(earlier.State != LabIngestionState.Started, 409,
                    "That request is still in progress or was interrupted. It is never retried automatically; send a new request.");
                return new Start(earlier, null);                    // a finished request: its recorded outcome, never a second fetch
            }
            var record = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == sourceKey);
            Guard.Require(record is not null, 404, "There's no source with that key.");
            var terms = await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, sourceKey);
            var entry = LabSourceService.EntryOf(record!, terms);
            // ING2: the fetcher's own address rules (scheme, user info, fragment, host form, origin) apply here, so a malformed address
            // is a 400 with nothing written rather than a recorded refusal.
            try { requested = IngestionDestination.RequireApproved(url, [new ApprovedOrigin(entry.Root.IdnHost.ToLowerInvariant(), entry.Root.Port, true)]); }
            catch (FetchRefusedException refused) { throw new DomainException(400, refused.Message); }
            Guard.Require(IngestionPipeline.Within(entry.Root, requested), 400, "That address isn't inside this source's registered root.");
            // Checked here, not left to the pipeline: a source cleared only to derive exercises is never fetched.
            Guard.Require(Mode(entry) is not null && terms is not null, 409, "This source isn't approved for storing pages.");
            Guard.Require(await writes.CountLabSourceVersionsAsync(OwnerScope, sourceKey) < MaximumVersionsPerSource, 409, "This source has too many stored versions.");
            Guard.Require(await writes.SumLabSourceTextBytesAsync(OwnerScope) < MaximumTextBytes, 409, "Lab source storage is full.");
            Guard.Require(await writes.CountLabIngestionRequestsAsync(OwnerScope) < MaximumRequests, 409, "Too many fetch requests are recorded.");
            var request = new LabIngestionRequestRecord(OwnerScope, requestId, sourceKey, url, LabIngestionState.Started, Mode(entry)!.Value,
                terms!.Sequence, epoch, clock.GetUtcNow());
            await writes.SaveLabIngestionRequestAsync(request);
            return new Start(request, entry);
        }, ct);
        if (start.Entry is null) return start.Request;

        // 2. Fetch: outside any transaction or lock.
        var result = await pipeline.IngestAsync(start.Entry, [start.Entry], url, ct);

        // 3. After: the fence. The transaction refuses across an erasure or epoch change, so then nothing at all is written.
        return await transaction.ExecuteAsync(async writes =>
        {
            var started = start.Request;
            async Task<LabIngestionRequestRecord> Finish(LabIngestionState state, string? reason)
            {
                var finished = started with { State = state, Reason = reason is { Length: > 300 } ? reason[..300] : reason, CompletedAt = clock.GetUtcNow() };
                await writes.SaveLabIngestionRequestAsync(finished);
                return finished;
            }

            var record = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == sourceKey);
            var terms = record is null ? null : await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, sourceKey);
            var now = record is null ? null : Mode(LabSourceService.EntryOf(record, terms));
            if (record is null || terms is null || now is null) return await Finish(LabIngestionState.Discarded, "The source is no longer approved for storing pages.");
            if (terms.Sequence != started.TermsSequence) return await Finish(LabIngestionState.Discarded, "The source's terms check changed during the fetch.");
            if (started.StorageMode == LabStoredMode.Full && now != LabStoredMode.Full)
                return await Finish(LabIngestionState.Discarded, "The source was narrowed during the fetch.");

            if (result.Outcome != IngestionOutcome.Ingested || result.Text is not { } text || result.FinalUri is not { } final)
                return await Finish(LabIngestionState.Refused, result.Detail);
            if (final.AbsoluteUri.Length > MaximumUrl) return await Finish(LabIngestionState.Refused, "The page's final address is too long to store.");

            var urlHash = PrivacyData.Hash(final.AbsoluteUri);
            var quarantine = text.Truncated ? "The page was too long and was cut by the extractor."
                : text.Text.Length == 0 ? "The page had no readable text."
                : text.Title.Length > MaximumTitle ? "The page's title is too long." : null;
            var stored = quarantine is not null ? null
                : started.StorageMode == LabStoredMode.Full || text.Text.Length <= ExcerptChars ? text.Text : text.Text[..(char.IsHighSurrogate(text.Text[ExcerptChars - 1]) ? ExcerptChars - 1 : ExcerptChars)];   // never end on half a character
            var bytes = stored is null ? 0L : Encoding.UTF8.GetByteCount(stored);

            // Deduplicate only against a stored version with text, the same content and the same mode.
            if (quarantine is null && await writes.ReadNewestLabSourceVersionAsync(OwnerScope, sourceKey, urlHash) is
                { Status: LabSourceVersionStatus.Stored, TextBytes: > 0 } newest && newest.ContentHash == text.ContentHash && newest.StoredMode == started.StorageMode)
                return await Finish(LabIngestionState.Unchanged, null);

            // The bounds again, now with this page's size.
            if (await writes.CountLabSourceVersionsAsync(OwnerScope, sourceKey) >= MaximumVersionsPerSource)
                return await Finish(LabIngestionState.Refused, "This source has too many stored versions.");
            if (await writes.SumLabSourceTextBytesAsync(OwnerScope) + bytes > MaximumTextBytes)
                return await Finish(LabIngestionState.Refused, "Lab source storage is full.");

            await writes.AddLabSourceVersionAsync(new(OwnerScope, sourceKey, record.NextVersionSequence, final.AbsoluteUri, urlHash, text.ContentHash,
                quarantine is null ? text.Title : "", started.StorageMode, stored, bytes, clock.GetUtcNow(), terms.Sequence, terms.Licence, terms.PrivateUseOnly,
                quarantine is null ? LabSourceVersionStatus.Stored : LabSourceVersionStatus.Quarantined, quarantine));
            // The version sequence advances under the source's revision (a concurrent owner change makes this transaction fail).
            await writes.SaveLabSourceAsync(record with { NextVersionSequence = record.NextVersionSequence + 1 });
            return await Finish(quarantine is null ? LabIngestionState.Stored : LabIngestionState.Quarantined, quarantine);
        }, ct);
    }

    // What this source may store right now: full text, an excerpt, or nothing (null), from the registry's permitted operations.
    private static LabStoredMode? Mode(SourceEntry entry)
    {
        if (entry.State != SourceState.Approved || entry.NeverFetch) return null;
        var permitted = SourceRegistryPolicy.Permitted(entry);
        return (permitted & SourceOperation.StoreFull) != 0 ? LabStoredMode.Full
            : (permitted & SourceOperation.Excerpt) != 0 ? LabStoredMode.Excerpt : null;
    }
}
