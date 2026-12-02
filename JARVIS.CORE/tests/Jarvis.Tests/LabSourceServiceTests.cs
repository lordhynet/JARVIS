using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0045: the registry's owner actions applied to storage, with the seed, revision fence, sequence order, audit rows,
// privacy erasure and reopen.
public sealed class LabSourceServiceTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private static readonly LabActor Device = new(false, "lab-phone", "hash", "unlocked");
    private const string Book = "google-sre-book";

    private static LabSourceService Service(JarvisApiFactory host) => new(host.Services.GetRequiredService<ICoreTransaction>(),
        host.Services.GetRequiredService<IPrivacyStore>(), TimeProvider.System);

    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Only_the_owner_can_read_or_change_the_registry()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        Assert.Equal(403, await Status(() => service.ListAsync(Device)));
        Assert.Equal(403, await Status(() => service.ApplyAsync(Device, Book, new(LabSourceAction.Approve, 1))));
        Assert.Equal(403, await Status(() => service.AddAsync(Device, SourceRegistrySeed.Entries[0] with { Key = "x", Root = new Uri("https://x.example.org/") })));
        Assert.Null((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabSources);   // nothing seeded
    }

    [Fact]
    public async Task The_seed_appears_on_first_use_as_proposed_and_is_never_duplicated()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var first = await service.ListAsync(Owner);
        Assert.Equal(SourceRegistrySeed.Entries.Select(e => e.Key).Order(StringComparer.Ordinal), first.Select(x => x.Key));
        Assert.All(first, x => Assert.Equal((SourceState.Proposed, 1L, false), (x.State, x.Revision, x.MayFetch)));
        Assert.Equal("CC BY-NC-ND 4.0", first.Single(x => x.Key == Book).Terms!.Licence);
        Assert.Equal(first.Select(x => x.Key), (await service.ListAsync(Owner)).Select(x => x.Key));
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal(SourceRegistrySeed.Entries.Count, export.LabSources!.Count);
        Assert.Single(export.LabSourceTerms!);                                                     // only the book has a seeded terms check
    }

    [Fact]
    public async Task Approval_is_fenced_by_revision_recorded_in_order_and_survives_reseeding()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        await service.ListAsync(Owner);
        var approved = await service.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, 1));
        Assert.Equal((SourceState.Approved, 2L, true), (approved.State, approved.Revision, approved.MayFetch));
        Assert.Equal(409, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.Pause, 1))));      // stale base
        Assert.Equal(404, await Status(() => service.ApplyAsync(Owner, "missing", new(LabSourceAction.Pause, 1))));
        // The workbook has no terms check: approval is refused with the reason, and nothing changes.
        var refused = await Assert.ThrowsAsync<DomainException>(() => service.ApplyAsync(Owner, "google-sre-workbook", new(LabSourceAction.Approve, 1)));
        Assert.Equal((409, "Record a terms check before approving."), (refused.StatusCode, refused.Message));
        // Listing again (which re-runs the seed) keeps the approval.
        Assert.Equal(SourceState.Approved, (await service.ListAsync(Owner)).Single(x => x.Key == Book).State);
        var snapshot = await service.SnapshotAsync();
        Assert.True(SourceRegistryPolicy.MayFetch(snapshot.Single(x => x.Key == Book)));
        // History: seeded terms (1), seed change (2), approval (3), in one order per source.
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        var changes = export.LabSourceChanges!.Where(x => x.Key == Book).ToList();
        Assert.Equal([(2, "Seed"), (3, "Approve")], changes.Select(x => (x.Sequence, x.Action)));
        Assert.Equal((int)SourceState.Approved, changes[1].ToState);
        Assert.Equal(1, Assert.Single(export.LabSourceTerms!, x => x.Key == Book).Sequence);
        Assert.Single(export.LabSourceChanges!, x => x.Key == "google-sre-workbook");                // the refusal wrote nothing
    }

    [Fact]
    public async Task Only_a_material_terms_change_needs_approval_again()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var book = (await service.ListAsync(Owner)).Single(x => x.Key == Book);
        var approved = await service.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
        var same = book.Terms! with { Reviewer = "owner, rechecked", CheckedOn = new DateOnly(2027, 1, 5) };
        var rechecked = await service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, approved.Revision, Terms: same));
        Assert.Equal(SourceState.Approved, rechecked.State);
        Assert.Equal("owner, rechecked", rechecked.Terms!.Reviewer);
        var changed = await service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, rechecked.Revision, Terms: same with { Licence = "CC BY 4.0" }));
        Assert.Equal(SourceState.Proposed, changed.State);
        Assert.Equal("CC BY 4.0", (await service.ListAsync(Owner)).Single(x => x.Key == Book).Terms!.Licence);   // the newest sequence is current
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal([1, 4, 6], export.LabSourceTerms!.Where(x => x.Key == Book).Select(x => x.Sequence));
        Assert.Equal([2, 3, 5, 7], export.LabSourceChanges!.Where(x => x.Key == Book).Select(x => x.Sequence));
        // An incomplete terms check writes nothing.
        Assert.Equal(409, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, changed.Revision, Terms: same with { Evidence = "" }))));
    }

    [Fact]
    public async Task Owner_added_sources_start_proposed_and_duplicates_are_refused()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var docs = new SourceEntry("example-docs", "Example docs", new Uri("https://docs.example.org/"), SourceState.Approved,
            SourceOperation.Link | SourceOperation.Excerpt, null);
        var added = await service.AddAsync(Owner, docs);
        Assert.Equal((SourceState.Proposed, 1L), (added.State, added.Revision));
        Assert.Equal(400, await Status(() => service.AddAsync(Owner, docs with { Key = "other", Root = new Uri("https://DOCS.example.org/") })));
        Assert.Equal(400, await Status(() => service.AddAsync(Owner, docs)));
        Assert.Contains((await service.ListAsync(Owner)), x => x.Key == "example-docs");
    }

    [Fact]
    public async Task Erasure_empties_the_registry_and_reopening_brings_back_the_seed_as_proposed()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        await service.ListAsync(Owner);
        await service.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, 1));
        var status = await privacy.StatusAsync();
        var erased = await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Empty(await service.ListAsync(Owner));                                              // erased: nothing listed, nothing seeded
        Assert.Empty(await service.SnapshotAsync());
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabSources);
        await privacy.ReopenAsync(new(erased.Revision, PrivacyData.ReopenPhrase), new string('b', 64));
        var after = await service.ListAsync(Owner);
        Assert.Equal(SourceRegistrySeed.Entries.Count, after.Count);
        Assert.All(after, x => Assert.Equal(SourceState.Proposed, x.State));                       // the earlier approval is gone
    }
}
