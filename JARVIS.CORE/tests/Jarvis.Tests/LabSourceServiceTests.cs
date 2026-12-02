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
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, changed.Revision, Terms: same with { Evidence = "" }))));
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

    // SVC1: values longer than their stored columns are refused (400) before any write.
    [Fact]
    public async Task Oversized_values_are_refused_before_storage()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var book = (await service.ListAsync(Owner)).Single(x => x.Key == Book);
        var docs = new SourceEntry("example-docs", "Example docs", new Uri("https://docs.example.org/"), SourceState.Proposed, SourceOperation.Link, null);
        Assert.Equal(400, await Status(() => service.AddAsync(Owner, docs with { Name = new string('n', LabSourceService.MaximumName + 1) })));
        Assert.Equal(400, await Status(() => service.AddAsync(Owner, docs with { Root = new Uri("https://docs.example.org/" + new string('p', LabSourceService.MaximumAddress)) })));
        Assert.Equal(400, await Status(() => service.AddAsync(Owner, docs with { Terms = book.Terms! with { Evidence = new string('e', LabSourceService.MaximumEvidence + 1) } })));
        foreach (var terms in new[]
                 {
                     book.Terms! with { Evidence = new string('e', LabSourceService.MaximumEvidence + 1) },
                     book.Terms! with { Reviewer = new string('r', LabSourceService.MaximumReviewer + 1) },
                     book.Terms! with { Licence = new string('l', LabSourceService.MaximumLicence + 1) },
                     book.Terms! with { TermsUrl = new Uri("https://sre.google/" + new string('t', LabSourceService.MaximumAddress)) },
                 })
            Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, book.Revision, Terms: terms))));
        Assert.Equal(400, await Status(() => service.AddAsync(Owner, docs with { Name = new string('n', LabSourceService.MaximumName) + "x" })));
        Assert.Equal(1L, (await service.ListAsync(Owner)).Single(x => x.Key == Book).Revision);            // nothing was written
        Assert.DoesNotContain(await service.ListAsync(Owner), x => x.Key == "example-docs");
    }

    // SVC2: a seed entry whose root the owner already added under another key is skipped, so the registry keeps working.
    [Fact]
    public async Task A_seed_root_already_added_by_the_owner_never_breaks_the_registry()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var transaction = host.Services.GetRequiredService<ICoreTransaction>();
        await transaction.ExecuteAsync(async w =>
        {
            await w.SaveLabSourceAsync(LabSourceStorageTests.Source("my-sre-book", "https://SRE.google/sre-book/") with { Name = "Mine" });
            return 0;
        });
        var listed = await service.ListAsync(Owner);
        Assert.Contains(listed, x => x.Key == "my-sre-book");
        Assert.DoesNotContain(listed, x => x.Key == Book);                                          // the colliding seed was skipped
        Assert.Equal(SourceRegistrySeed.Entries.Count, listed.Count);                               // every other seed is present
        var paused = await service.ApplyAsync(Owner, "leetcode", new(LabSourceAction.Pause, 1));
        Assert.Equal(SourceState.Paused, paused.State);
    }

    // SVC3: malformed commands are bad requests, not conflicts; a request from before an erasure is told to reconnect.
    [Fact]
    public async Task Malformed_commands_are_bad_requests_and_stale_requests_after_erasure_must_reconnect()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        await service.ListAsync(Owner);
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, 1))));
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, 1))));
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, 1, Requested: (SourceOperation)16))));
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new((LabSourceAction)99, 1))));
        Assert.Equal(409, await Status(() => service.ApplyAsync(Owner, "google-sre-workbook", new(LabSourceAction.Approve, 1))));   // a state refusal stays 409

        var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var before = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), before.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        using (PrivacyContext.Enter(before.Epoch))
        {
            Assert.Equal(409, await Status(() => service.ListAsync(Owner)));
            Assert.Equal(409, await Status(() => service.SnapshotAsync()));
        }
        Assert.Empty(await service.ListAsync(Owner));                                               // no epoch given: just empty
    }

    // VERSTORE1: an owner action never resets the source's stored-version sequence.
    [Fact]
    public async Task Owner_actions_keep_the_version_sequence()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        var transaction = host.Services.GetRequiredService<ICoreTransaction>();
        var book = (await service.ListAsync(Owner)).Single(x => x.Key == Book);
        await transaction.ExecuteAsync(async w =>
        {
            var record = (await w.ListLabSourcesAsync(LabSourceService.OwnerScope)).Single(x => x.Key == Book);
            Assert.Equal(1, record.NextVersionSequence);                                             // seeded at 1
            await w.SaveLabSourceAsync(record with { NextVersionSequence = 5 });
            return 0;
        });
        var approved = await service.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
        var paused = await service.ApplyAsync(Owner, Book, new(LabSourceAction.Pause, approved.Revision));
        await service.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, paused.Revision, Terms: book.Terms! with { Reviewer = "again" }));
        var after = await transaction.ExecuteAsync(async w => (await w.ListLabSourcesAsync(LabSourceService.OwnerScope)).Single(x => x.Key == Book));
        Assert.Equal((5, 4L), (after.NextVersionSequence, after.Revision));
        // A source the owner adds starts its version sequence at 1.
        await service.AddAsync(Owner, new SourceEntry("example-docs", "Example docs", new Uri("https://docs.example.org/"), SourceState.Proposed, SourceOperation.Link, null));
        var added = await transaction.ExecuteAsync(async w => (await w.ListLabSourcesAsync(LabSourceService.OwnerScope)).Single(x => x.Key == "example-docs"));
        Assert.Equal(1, added.NextVersionSequence);
    }
}
