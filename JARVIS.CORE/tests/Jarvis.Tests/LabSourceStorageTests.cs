using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0045 storage: sources, append-only terms checks and changes, case-insensitive root uniqueness, the current terms check by
// highest sequence, privacy export and erasure. The same scenario runs on the in-memory store and on PostgreSQL.
public sealed class LabSourceStorageTests
{
    private const string Owner = "owner";
    private static readonly DateTimeOffset At = new(2026, 12, 2, 13, 0, 0, TimeSpan.Zero);

    internal static LabSourceRecord Source(string key = "google-sre-book", string root = "https://sre.google/sre-book/", long revision = 1, int next = 1) =>
        new(Owner, key, "Site Reliability Engineering", root, root.ToLowerInvariant(), 0, 15, false, revision, next, At, At, 1);

    internal static LabSourceTermsRecord Terms(int sequence, string licence = "CC BY-NC-ND 4.0", string key = "google-sre-book") =>
        new(Owner, key, sequence, new DateOnly(2026, 11, 30), "https://sre.google/sre-book/", "owner", licence, "Footer notice", 15, true, At.AddMinutes(sequence));

    internal static LabSourceChangeRecord Change(int sequence, string key = "google-sre-book") =>
        new(Owner, key, sequence, "Add", 0, 0, 1, At.AddMinutes(sequence));

    internal static async Task Scenario(ICoreTransaction store)
    {
        // Write a source with two terms checks and a change in one transaction; the current terms check is the highest sequence.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabSourceAsync(Source(next: 4));
            await w.AddLabSourceTermsAsync(Terms(1, "CC BY 4.0"));
            await w.AddLabSourceTermsAsync(Terms(3));
            await w.AddLabSourceChangeAsync(Change(2));
            Assert.Equal(3, (await w.ReadCurrentLabSourceTermsAsync(Owner, "google-sre-book"))!.Sequence);   // staged values are seen
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            Assert.Equal("google-sre-book", Assert.Single(await w.ListLabSourcesAsync(Owner)).Key);
            Assert.Empty(await w.ListLabSourcesAsync("someone-else"));
            var current = (await w.ReadCurrentLabSourceTermsAsync(Owner, "google-sre-book"))!;
            Assert.Equal((3, "CC BY-NC-ND 4.0"), (current.Sequence, current.Licence));
            Assert.Equal(2, await w.CountLabSourceTermsAsync(Owner, "google-sre-book"));
            Assert.Equal(1, await w.CountLabSourceChangesAsync(Owner, "google-sre-book"));
            Assert.Null(await w.ReadCurrentLabSourceTermsAsync(Owner, "missing"));
            // An update keeps one row and applies every field.
            await w.SaveLabSourceAsync(Source(revision: 2, next: 5) with { State = 1, NeverFetch = true });
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            var source = Assert.Single(await w.ListLabSourcesAsync(Owner));
            Assert.Equal((2L, 5, 1, true), (source.Revision, source.NextSequence, source.State, source.NeverFetch));
            return 0;
        });
        // Another source with the same root in a different case is refused, and nothing from that transaction is kept.
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w =>
        {
            await w.SaveLabSourceAsync(Source("other", "https://SRE.google/SRE-Book/"));
            await w.AddLabSourceChangeAsync(Change(1, "other"));
            return 0;
        }));
        // A terms check or change sequence is written once.
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await w.AddLabSourceTermsAsync(Terms(3)); return 0; }));
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await w.AddLabSourceChangeAsync(Change(2)); return 0; }));
        await store.ExecuteAsync(async w =>
        {
            Assert.Single(await w.ListLabSourcesAsync(Owner));
            Assert.Equal(0, await w.CountLabSourceChangesAsync(Owner, "other"));
            Assert.Equal(2, await w.CountLabSourceTermsAsync(Owner, "google-sre-book"));
            return 0;
        });
    }

    [Fact]
    public async Task Sources_terms_and_changes_are_stored_in_order_and_unique_by_root()
    {
        using var host = new JarvisApiFactory();
        await Scenario(host.Services.GetRequiredService<ICoreTransaction>());
    }

    [Fact]
    public async Task The_registry_is_exported_counted_and_erased()
    {
        using var host = new JarvisApiFactory();
        await Scenario(host.Services.GetRequiredService<ICoreTransaction>());
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal("google-sre-book", Assert.Single(export.LabSources!).Key);
        Assert.Equal([1, 3], export.LabSourceTerms!.Select(x => x.Sequence));
        Assert.Equal(2, Assert.Single(export.LabSourceChanges!).Sequence);
        await Erase(host.CreateAuthorisedClient());
        var after = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(after.LabSources); Assert.Null(after.LabSourceTerms); Assert.Null(after.LabSourceChanges);
        var job = Assert.Single(after.PrivacyJobs!, j => j.Kind == "erasure");
        Assert.Equal(1, job.Removed.LabSources);
    }

    internal static async Task Erase(HttpClient owner)
    {
        var status = (await owner.GetFromJsonAsync<PrivacyStatus>("/api/privacy/status"))!;
        using var erased = await owner.PostAsJsonAsync("/api/privacy/erase", new EraseCoreRequest(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase));
        erased.EnsureSuccessStatusCode();
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_source_registry_is_stored_relationally_survives_restart_and_is_erased()
    {
        await using var database = await TestDatabase.CreateAsync();
        using (var first = new PostgresApiFactory(database.ConnectionString))
            await LabSourceStorageTests.Scenario(first.Services.GetRequiredService<ICoreTransaction>());
        using var restarted = new PostgresApiFactory(database.ConnectionString);
        var export = await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal("google-sre-book", Assert.Single(export.LabSources!).Key);
        Assert.Equal([1, 3], export.LabSourceTerms!.Select(x => x.Sequence));
        Assert.Equal(2, Assert.Single(export.LabSourceChanges!).Sequence);
        using var owner = restarted.AuthorisedClient();
        await LabSourceStorageTests.Erase(owner);
        var after = await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(after.LabSources); Assert.Null(after.LabSourceTerms); Assert.Null(after.LabSourceChanges);
    }
}
