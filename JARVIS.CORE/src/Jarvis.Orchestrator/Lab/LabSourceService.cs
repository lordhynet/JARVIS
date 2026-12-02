using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>A source as the owner sees it: what's stored, its current terms check, and what the registry permits right now.</summary>
public sealed record LabSourceView(string Key, string Name, string Root, SourceState State, SourceOperation Requested, bool NeverFetch,
    long Revision, TermsCheck? Terms, SourceOperation Permitted, bool MayFetch);

public enum LabSourceAction { RecordTerms, Approve, SetRequested, SetNeverFetch, Pause, Exclude, RestoreToProposed }

/// <summary>One owner action on a source, against the revision the owner last saw.</summary>
public sealed record LabSourceCommand(LabSourceAction Action, long BaseRevision, TermsCheck? Terms = null, SourceOperation? Requested = null);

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
public sealed class LabSourceService(ICoreTransaction transaction, IPrivacyReader privacy, TimeProvider clock)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;

    public async Task<IReadOnlyList<LabSourceView>> ListAsync(LabActor actor, CancellationToken ct = default)
    {
        RequireOwner(actor);
        if ((await privacy.StatusAsync(ct)).Erased) return [];
        return await transaction.ExecuteAsync(async writes =>
        {
            await SeedAsync(writes);
            var views = new List<LabSourceView>();
            foreach (var record in await writes.ListLabSourcesAsync(OwnerScope)) views.Add(View(await Entry(writes, record), record.Revision));
            return (IReadOnlyList<LabSourceView>)views;
        }, ct);
    }

    /// <summary>
    /// The registry as the ingestion pipeline needs it: one short transaction, committed before any network I/O (ADR 0045). The
    /// pipeline decides on this snapshot; a later effect fence re-checks before storing anything.
    /// </summary>
    public async Task<IReadOnlyList<SourceEntry>> SnapshotAsync(CancellationToken ct = default)
    {
        if ((await privacy.StatusAsync(ct)).Erased) return [];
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
            await writes.SaveLabSourceAsync(Record(added, 1, sequence, now, now));
            return View(added, 1);
        }, ct);
    }

    public Task<LabSourceView> ApplyAsync(LabActor actor, string key, LabSourceCommand command, CancellationToken ct = default)
    {
        RequireOwner(actor);
        Guard.Require(command.BaseRevision > 0, 400, "The base revision is required.");
        return transaction.ExecuteAsync(async writes =>
        {
            await SeedAsync(writes);
            var record = (await writes.ListLabSourcesAsync(OwnerScope)).SingleOrDefault(x => x.Key == key);
            Guard.Require(record is not null, 404, "There's no source with that key.");
            Guard.Require(record!.Revision == command.BaseRevision, 409,
                $"The source has changed since you last looked (it's now at revision {record.Revision}). Reload it and try again.");
            Guard.Require(await writes.CountLabSourceChangesAsync(OwnerScope, key) < SourceRegistryActions.MaximumChanges
                || SourceRegistryActions.AllowedAtChangeCap(command.Action.ToString()), 409,
                "This source's change history is full. It can still be paused or excluded.");
            var entry = await Entry(writes, record);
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
                _ => SourceDecision.Refuse("Unknown action."),
            };
            Guard.Require(decision.Allowed, 409, decision.Refusal ?? "Refused.");
            var result = decision.Result!;
            var now = clock.GetUtcNow();
            var sequence = record.NextSequence;
            var revision = record.Revision + 1;
            if (command.Action == LabSourceAction.RecordTerms) await writes.AddLabSourceTermsAsync(TermsRecord(key, sequence++, result.Terms!, now));
            await writes.AddLabSourceChangeAsync(new(OwnerScope, key, sequence++, command.Action.ToString(), (int)entry.State, (int)result.State, revision, now));
            await writes.SaveLabSourceAsync(Record(result, revision, sequence, record.CreatedAt, now));
            return View(result, revision);
        }, ct);
    }

    // Seed import (ADR 0045): only keys that are absent, always proposed, never touching existing rows. Called inside a write
    // transaction, which an erased Core refuses, so nothing is seeded while erased.
    private async Task SeedAsync(ICoreTransactionWrites writes)
    {
        var present = (await writes.ListLabSourcesAsync(OwnerScope)).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        foreach (var seed in SourceRegistrySeed.Entries.Where(e => !present.Contains(e.Key)))
        {
            var entry = seed with { State = SourceState.Proposed };
            var sequence = 1;
            if (entry.Terms is { } terms) await writes.AddLabSourceTermsAsync(TermsRecord(entry.Key, sequence++, terms, now));
            await writes.AddLabSourceChangeAsync(new(OwnerScope, entry.Key, sequence++, "Seed", (int)SourceState.Proposed, (int)SourceState.Proposed, 1, now));
            await writes.SaveLabSourceAsync(Record(entry, 1, sequence, now, now));
        }
    }

    private static void RequireOwner(LabActor actor) =>
        Guard.Require(actor.Owner, 403, "Only the owner can manage the source registry.");

    private static async Task<SourceEntry> Entry(ICoreTransactionWrites writes, LabSourceRecord record)
    {
        var terms = await writes.ReadCurrentLabSourceTermsAsync(OwnerScope, record.Key);
        return new SourceEntry(record.Key, record.Name, new Uri(record.Root), (SourceState)record.State, (SourceOperation)record.Requested,
            terms is null ? null : new TermsCheck(new Uri(terms.TermsUrl), terms.CheckedOn, terms.Reviewer, terms.Licence, terms.Evidence,
                (SourceOperation)terms.Allowed, terms.PrivateUseOnly),
            record.NeverFetch);
    }

    private static LabSourceRecord Record(SourceEntry entry, long revision, int nextSequence, DateTimeOffset created, DateTimeOffset updated) =>
        new(OwnerScope, entry.Key, entry.Name, entry.Root.AbsoluteUri, SourceRegistryActions.NormalizedRoot(entry.Root), (int)entry.State,
            (int)entry.Requested, entry.NeverFetch, revision, nextSequence, created, updated);

    private static LabSourceTermsRecord TermsRecord(string key, int sequence, TermsCheck terms, DateTimeOffset now) =>
        new(OwnerScope, key, sequence, terms.CheckedOn, terms.TermsUrl.AbsoluteUri, terms.Reviewer, terms.Licence, terms.Evidence,
            (int)terms.Allowed, terms.PrivateUseOnly, now);

    private static LabSourceView View(SourceEntry entry, long revision) =>
        new(entry.Key, entry.Name, entry.Root.AbsoluteUri, entry.State, entry.Requested, entry.NeverFetch, revision, entry.Terms,
            SourceRegistryPolicy.Permitted(entry), SourceRegistryPolicy.MayFetch(entry));
}
