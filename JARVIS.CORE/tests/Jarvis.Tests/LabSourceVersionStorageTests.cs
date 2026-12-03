using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0047 storage: stored source versions (write-once, purge of text only), fetch requests, the storage sum, and privacy export
// (manifests without text), counts and erasure. The same scenario runs on the in-memory store and on PostgreSQL.
public sealed class LabSourceVersionStorageTests
{
    private const string Owner = "owner";
    private const string Book = "google-sre-book";
    private static readonly DateTimeOffset At = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

    internal static LabSourceVersionRecord Version(int sequence, string urlHash = "u1", string text = "Blameless postmortems.",
        LabSourceVersionStatus status = LabSourceVersionStatus.Stored, LabStoredMode mode = LabStoredMode.Full, string key = Book) =>
        new(Owner, key, sequence, "https://sre.google/sre-book/postmortem-culture/", urlHash, new string('c', 64), "Postmortem Culture", mode,
            status == LabSourceVersionStatus.Stored ? text : null, status == LabSourceVersionStatus.Stored ? System.Text.Encoding.UTF8.GetByteCount(text) : 0,
            At.AddMinutes(sequence), 1, "CC BY-NC-ND 4.0", true, status, status == LabSourceVersionStatus.Quarantined ? "Truncated by the extractor." : null);

    internal static LabIngestionRequestRecord Request(Guid id, LabIngestionState state = LabIngestionState.Started) =>
        new(Owner, id, Book, "https://sre.google/sre-book/postmortem-culture/", state, LabStoredMode.Full, 1, 0, At);

    internal static async Task Scenario(ICoreTransaction store, Guid requestId)
    {
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabSourceAsync(LabSourceStorageTests.Source() with { NextVersionSequence = 4 });
            await w.AddLabSourceVersionAsync(Version(1));
            await w.AddLabSourceVersionAsync(Version(2, text: "café"));                                  // 5 UTF-8 bytes, 4 chars
            await w.AddLabSourceVersionAsync(Version(3, urlHash: "u2", status: LabSourceVersionStatus.Quarantined));
            await w.SaveLabIngestionRequestAsync(Request(requestId));
            // Staged values are seen inside the transaction; the newest read never carries text.
            var newest = (await w.ReadNewestLabSourceVersionAsync(Owner, Book, "u1"))!;
            Assert.Equal((2, null, 5L), (newest.Sequence, newest.Text, newest.TextBytes));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            Assert.Equal(4, (await w.ListLabSourcesAsync(Owner)).Single().NextVersionSequence);
            var newest = (await w.ReadNewestLabSourceVersionAsync(Owner, Book, "u1"))!;
            Assert.Equal((2, LabSourceVersionStatus.Stored, LabStoredMode.Full, null), (newest.Sequence, newest.Status, newest.StoredMode, newest.Text));
            Assert.Equal(LabSourceVersionStatus.Quarantined, (await w.ReadNewestLabSourceVersionAsync(Owner, Book, "u2"))!.Status);
            Assert.Null(await w.ReadNewestLabSourceVersionAsync(Owner, Book, "never"));
            Assert.Null(await w.ReadNewestLabSourceVersionAsync("someone-else", Book, "u1"));
            Assert.Equal(3, await w.CountLabSourceVersionsAsync(Owner, Book));
            // The list is newest first, bounded, per source and owner, and never carries text.
            var listed = await w.ListLabSourceVersionsAsync(Owner, Book, 50);
            Assert.Equal([3, 2, 1], listed.Select(x => x.Sequence));
            Assert.All(listed, x => Assert.Null(x.Text));
            Assert.Equal((5L, "Postmortem Culture", LabSourceVersionStatus.Stored), (listed[1].TextBytes, listed[1].Title, listed[1].Status));
            Assert.Equal([3, 2], (await w.ListLabSourceVersionsAsync(Owner, Book, 2)).Select(x => x.Sequence));
            Assert.Empty(await w.ListLabSourceVersionsAsync(Owner, Book, 0));
            Assert.Empty(await w.ListLabSourceVersionsAsync(Owner, "another-source", 50));
            Assert.Empty(await w.ListLabSourceVersionsAsync("someone-else", Book, 50));
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("Blameless postmortems.") + 5L, await w.SumLabSourceTextBytesAsync(Owner));
            Assert.Equal(LabIngestionState.Started, (await w.ReadLabIngestionRequestAsync(Owner, requestId))!.State);
            Assert.Equal(1, await w.CountLabIngestionRequestsAsync(Owner));
            // A request is updated in place (one row), and a new version added in this transaction counts at once.
            await w.SaveLabIngestionRequestAsync(Request(requestId, LabIngestionState.Stored) with { CompletedAt = At.AddMinutes(9) });
            await w.AddLabSourceVersionAsync(Version(4, text: "new"));
            Assert.Equal(4, await w.CountLabSourceVersionsAsync(Owner, Book));
            Assert.Equal([4, 3, 2, 1], (await w.ListLabSourceVersionsAsync(Owner, Book, 50)).Select(x => x.Sequence));   // a version added in this transaction is listed
            Assert.Equal(4, (await w.ReadNewestLabSourceVersionAsync(Owner, Book, "u1"))!.Sequence);
            return 0;
        });
        // A version sequence is written once.
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await w.AddLabSourceVersionAsync(Version(2)); return 0; }));
        // Purging removes the text of Stored versions only (committed and added in the same transaction); quarantined rows stay.
        await store.ExecuteAsync(async w =>
        {
            await w.AddLabSourceVersionAsync(Version(5, text: "added then purged"));
            Assert.Equal(4, await w.PurgeLabSourceTextAsync(Owner, Book, At.AddHours(1)));
            Assert.Equal(0L, await w.SumLabSourceTextBytesAsync(Owner));
            var purged = (await w.ReadNewestLabSourceVersionAsync(Owner, Book, "u1"))!;
            Assert.Equal((5, LabSourceVersionStatus.Purged, 0L, At.AddHours(1)), (purged.Sequence, purged.Status, purged.TextBytes, purged.TextPurgedAt!.Value));
            Assert.Equal(0, await w.PurgeLabSourceTextAsync(Owner, Book, At.AddHours(2)));                // nothing left to purge
            // The list shows the purge made in this transaction, with the quarantined row unchanged.
            Assert.Equal([(5, LabSourceVersionStatus.Purged), (4, LabSourceVersionStatus.Purged), (3, LabSourceVersionStatus.Quarantined), (2, LabSourceVersionStatus.Purged),
                (1, LabSourceVersionStatus.Purged)], (await w.ListLabSourceVersionsAsync(Owner, Book, 50)).Select(x => (x.Sequence, x.Status)));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            Assert.Equal(5, await w.CountLabSourceVersionsAsync(Owner, Book));                             // rows are kept as tombstones
            Assert.Equal(0L, await w.SumLabSourceTextBytesAsync(Owner));
            Assert.Equal(LabSourceVersionStatus.Quarantined, (await w.ReadNewestLabSourceVersionAsync(Owner, Book, "u2"))!.Status);
            var request = (await w.ReadLabIngestionRequestAsync(Owner, requestId))!;
            Assert.Equal((LabIngestionState.Stored, At.AddMinutes(9)), (request.State, request.CompletedAt!.Value));
            Assert.Equal(1, await w.CountLabIngestionRequestsAsync(Owner));
            return 0;
        });
    }

    // After the scenario: versions 1, 2, 4 and 5 purged, version 3 quarantined, one request stored. Counted from committed rows.
    internal static async Task AssertTally(ICoreTransaction store)
    {
        var tally = Assert.Single(await store.ExecuteAsync(w => w.TallyLabIngestionAsync(Owner)));
        Assert.Equal((Book, 0, 1, 4, 0L, At.AddMinutes(5)), (tally.SourceKey, tally.Stored, tally.Quarantined, tally.Purged, tally.StoredBytes, tally.LastRetrievedAt));
        Assert.Equal((1, 0, 0, 0, At), (tally.Requests, tally.Refused, tally.Discarded, tally.Unfinished, tally.LastRequestAt));
        Assert.Empty(await store.ExecuteAsync(w => w.TallyLabIngestionAsync("someone-else")));
        // More requests for the same and another source: refused, discarded and unfinished are counted apart.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabIngestionRequestAsync(Request(Guid.NewGuid(), LabIngestionState.Refused) with { StartedAt = At.AddMinutes(20) });
            await w.SaveLabIngestionRequestAsync(Request(Guid.NewGuid(), LabIngestionState.Discarded) with { StartedAt = At.AddMinutes(10) });
            await w.SaveLabIngestionRequestAsync(Request(Guid.NewGuid()) with { SourceKey = "aws-builders-library", StartedAt = At.AddMinutes(30) });
            await w.AddLabSourceVersionAsync(Version(6, text: "kept"));
            return 0;
        });
        var after = await store.ExecuteAsync(w => w.TallyLabIngestionAsync(Owner));
        Assert.Equal(["aws-builders-library", Book], after.Select(x => x.SourceKey));
        Assert.Equal((0, 0, 0, 1, 0, 0, 1, At.AddMinutes(30)), (after[0].Stored, after[0].Quarantined, after[0].Purged, after[0].Requests, after[0].Refused, after[0].Discarded,
            after[0].Unfinished, after[0].LastRequestAt));
        Assert.Null(after[0].LastRetrievedAt);
        Assert.Equal((1, 1, 4, 4L, At.AddMinutes(6), 3, 1, 1, 0, At.AddMinutes(20)), (after[1].Stored, after[1].Quarantined, after[1].Purged, after[1].StoredBytes,
            after[1].LastRetrievedAt, after[1].Requests, after[1].Refused, after[1].Discarded, after[1].Unfinished, after[1].LastRequestAt));
    }

    internal static void AssertExport(CoreDataExport export, Guid requestId)
    {
        Assert.Equal([1, 2, 3, 4, 5], export.LabSourceVersions!.Select(x => x.Sequence));
        Assert.All(export.LabSourceVersions!, x => Assert.Null(x.Text));                                   // manifests: never any text
        Assert.Equal([LabSourceVersionStatus.Purged, LabSourceVersionStatus.Purged, LabSourceVersionStatus.Quarantined, LabSourceVersionStatus.Purged,
            LabSourceVersionStatus.Purged], export.LabSourceVersions!.Select(x => x.Status));
        Assert.Equal(requestId, Assert.Single(export.LabIngestionRequests!).RequestId);
    }

    [Fact]
    public async Task Versions_and_requests_are_stored_summed_and_purged()
    {
        using var host = new JarvisApiFactory();
        await Scenario(host.Services.GetRequiredService<ICoreTransaction>(), Guid.NewGuid());
        await AssertTally(host.Services.GetRequiredService<ICoreTransaction>());
    }

    [Fact]
    public async Task Stored_text_is_never_exported_and_erasure_removes_everything()
    {
        using var host = new JarvisApiFactory(); var id = Guid.NewGuid();
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        // Before any purge, the export still carries no text.
        await store.ExecuteAsync(async w => { await w.AddLabSourceVersionAsync(Version(1, key: "other")); return 0; });
        var early = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(Assert.Single(early.LabSourceVersions!).Text);
        Assert.True(early.LabSourceVersions![0].TextBytes > 0);
        await store.ExecuteAsync(async w => { await w.PurgeLabSourceTextAsync(Owner, "other", At); return 0; });

        await Scenario(store, id);
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        AssertExport(export with { LabSourceVersions = export.LabSourceVersions!.Where(x => x.SourceKey == Book).ToArray() }, id);
        await LabSourceStorageTests.Erase(host.CreateAuthorisedClient());
        var after = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(after.LabSourceVersions); Assert.Null(after.LabIngestionRequests);
        Assert.Equal(6, Assert.Single(after.PrivacyJobs!, j => j.Kind == "erasure").Removed.LabSourceVersions);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_source_versions_are_stored_relationally_survive_restart_and_are_erased()
    {
        await using var database = await TestDatabase.CreateAsync(); var id = Guid.NewGuid();
        using (var first = new PostgresApiFactory(database.ConnectionString))
            await LabSourceVersionStorageTests.Scenario(first.Services.GetRequiredService<ICoreTransaction>(), id);
        using var restarted = new PostgresApiFactory(database.ConnectionString);
        LabSourceVersionStorageTests.AssertExport(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow), id);
        using (var counted = new PostgresApiFactory(database.ConnectionString))
            await LabSourceVersionStorageTests.AssertTally(counted.Services.GetRequiredService<ICoreTransaction>());
        using var owner = restarted.AuthorisedClient();
        await LabSourceStorageTests.Erase(owner);
        var after = await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(after.LabSourceVersions); Assert.Null(after.LabIngestionRequests);
    }
}
