using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0048 storage: derivation requests (updated in place), validation records (written once per check, numbers only), derived
// items (added once per request, revision-guarded changes, withdrawal that removes content), export and erasure. The same scenario
// runs on the in-memory store and on PostgreSQL.
public sealed class LabDerivationStorageTests
{
    private const string Owner = "owner";
    private const string Book = "google-sre-book";
    private static readonly DateTimeOffset At = new(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);

    internal static LabDerivationRequestRecord Request(Guid id, LabDerivationState state = LabDerivationState.Preparing, int version = 2, string key = Book) =>
        new(Owner, id, key, version, state, 0, At);

    internal static LabDerivedItemRecord Item(Guid id, Guid request, int version = 2, string key = Book, int minute = 0) =>
        new(Owner, id, request, key, version, new string('c', 64), 1, "CC BY-NC-ND 4.0", "Site Reliability Engineering, Google (CC BY-NC-ND 4.0)", true,
            "fixture-route", LabDerivedItemStatus.Draft, "{\"lesson\":\"Error budgets\"}", 26, At.AddMinutes(minute), 1);

    internal static IReadOnlyList<LabValidationRecord> Checks(Guid request, Guid? item = null, bool citationPasses = true) =>
    [
        new(Owner, request, "SchemaAndBounds", true, 12, null, null, item),
        new(Owner, request, "Citation", citationPasses, citationPasses ? 0 : 1, citationPasses ? null : 2, citationPasses ? null : 7, item),
        new(Owner, request, "Originality", true, 0, null, null, item),
        new(Owner, request, "FrameIntegrity", true, 0, null, null, item),
    ];

    internal sealed record Ids(Guid Rejected, Guid Stored, Guid Item, Guid Other, Guid OtherItem);

    internal static async Task<Ids> Scenario(ICoreTransaction store)
    {
        var ids = new Ids(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // A request is recorded, dispatched and then rejected by a check, in place; its check rows hold numbers only.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivationRequestAsync(Request(ids.Rejected));
            Assert.Equal(LabDerivationState.Preparing, (await w.ReadLabDerivationRequestAsync(Owner, ids.Rejected))!.State);
            Assert.Equal(1, await w.CountLabDerivationRequestsAsync(Owner));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivationRequestAsync(Request(ids.Rejected, LabDerivationState.Dispatched) with { ReservationId = Guid.NewGuid(), ModelRoute = "fixture-route" });
            await w.SaveLabDerivationRequestAsync(Request(ids.Rejected, LabDerivationState.Rejected) with
                { ModelRoute = "fixture-route", Paid = true, RejectedCheck = "Citation", CompletedAt = At.AddMinutes(1) });
            await w.AddLabValidationRecordsAsync(Checks(ids.Rejected, citationPasses: false));
            Assert.Equal(4, (await w.ListLabValidationRecordsAsync(Owner, ids.Rejected)).Count);   // staged rows are listed
            return 0;
        });
        // A check is written once.
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await w.AddLabValidationRecordsAsync([Checks(ids.Rejected)[1]]); return 0; }));

        // A request that passed stores one item, linked from its check rows.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivationRequestAsync(Request(ids.Stored, LabDerivationState.Stored) with { Paid = true, CompletedAt = At.AddMinutes(2) });
            await w.AddLabDerivedItemAsync(Item(ids.Item, ids.Stored, minute: 2));
            await w.AddLabValidationRecordsAsync(Checks(ids.Stored, ids.Item));
            await w.SaveLabDerivationRequestAsync(Request(ids.Other, LabDerivationState.Stored, version: 1, key: "aws-builders-library"));
            await w.AddLabDerivedItemAsync(Item(ids.OtherItem, ids.Other, version: 1, key: "aws-builders-library", minute: 3));
            // Counts include items added in this transaction.
            Assert.Equal((2, 1, 1, 0), (await w.CountLabDerivedItemsAsync(Owner), await w.CountLabDerivedItemsAsync(Owner, Book),
                await w.CountLabDerivedItemsAsync(Owner, Book, 2), await w.CountLabDerivedItemsAsync(Owner, Book, 1)));
            return 0;
        });
        // One item per request, and an id is used once.
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await w.AddLabDerivedItemAsync(Item(Guid.NewGuid(), ids.Stored)); return 0; }));
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w => { await w.AddLabDerivedItemAsync(Item(ids.Item, Guid.NewGuid())); return 0; }));

        await store.ExecuteAsync(async w =>
        {
            var rejected = (await w.ReadLabDerivationRequestAsync(Owner, ids.Rejected))!;
            Assert.Equal((LabDerivationState.Rejected, true, "Citation", At.AddMinutes(1)), (rejected.State, rejected.Paid, rejected.RejectedCheck, rejected.CompletedAt!.Value));
            Assert.Equal(3, await w.CountLabDerivationRequestsAsync(Owner));
            Assert.Equal(0, await w.CountLabDerivationRequestsAsync("someone-else"));
            var checks = await w.ListLabValidationRecordsAsync(Owner, ids.Rejected);
            Assert.Equal(["Citation", "FrameIntegrity", "Originality", "SchemaAndBounds"], checks.Select(x => x.Check));
            Assert.Equal((false, 1, 2, 7), (checks[0].Passed, checks[0].Count, checks[0].Position, checks[0].Length));
            Assert.All(checks, c => Assert.Null(c.DerivedItemId));
            Assert.All(await w.ListLabValidationRecordsAsync(Owner, ids.Stored), c => Assert.Equal(ids.Item, c.DerivedItemId));
            Assert.Empty(await w.ListLabValidationRecordsAsync("someone-else", ids.Rejected));

            var item = (await w.ReadLabDerivedItemAsync(Owner, ids.Item))!;
            Assert.Equal(Item(ids.Item, ids.Stored, minute: 2), item);
            Assert.Null(await w.ReadLabDerivedItemAsync("someone-else", ids.Item));
            // A change must advance the revision by exactly one.
            await w.SaveLabDerivedItemAsync(item with { Status = LabDerivedItemStatus.Accepted, Revision = 2 });
            Assert.Equal(LabDerivedItemStatus.Accepted, (await w.ReadLabDerivedItemAsync(Owner, ids.Item))!.Status);
            Assert.Equal([ids.Item], (await w.ListLabDerivedItemsAsync(Owner, Book, 10)).Select(x => x.Id));
            Assert.Empty(await w.ListLabDerivedItemsAsync(Owner, Book, 0));
            return 0;
        });
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivedItemAsync(Item(ids.Item, ids.Stored) with { Status = LabDerivedItemStatus.Rejected, Revision = 2 });   // stale: it is at 2
            return 0;
        }));

        // Withdrawal removes the content of one source's items and keeps the rows; a second withdrawal finds nothing.
        await store.ExecuteAsync(async w =>
        {
            Assert.Equal(1, await w.WithdrawLabDerivedItemsAsync(Owner, Book, At.AddHours(1)));
            Assert.Equal(0, await w.WithdrawLabDerivedItemsAsync(Owner, Book, At.AddHours(2)));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            var withdrawn = (await w.ReadLabDerivedItemAsync(Owner, ids.Item))!;
            Assert.Equal((LabDerivedItemStatus.Withdrawn, null, 0L, At.AddHours(1), 3), (withdrawn.Status, withdrawn.Content, withdrawn.ContentBytes, withdrawn.WithdrawnAt!.Value, withdrawn.Revision));
            Assert.Equal(2, await w.CountLabDerivedItemsAsync(Owner));                               // rows are kept, and still count
            var other = (await w.ReadLabDerivedItemAsync(Owner, ids.OtherItem))!;
            Assert.Equal((LabDerivedItemStatus.Draft, 1), (other.Status, other.Revision));          // another source is untouched
            Assert.NotNull(other.Content);
            return 0;
        });
        return ids;
    }

    internal static void AssertExport(CoreDataExport export, Ids ids)
    {
        Assert.Equal(new[] { ids.Rejected, ids.Stored, ids.Other }.Order(), export.LabDerivationRequests!.Select(x => x.RequestId).Order());
        Assert.Equal(8, export.LabValidationRecords!.Count);
        var items = export.LabDerivedItems!;
        Assert.Equal([(ids.Item, LabDerivedItemStatus.Withdrawn, (string?)null), (ids.OtherItem, LabDerivedItemStatus.Draft, "{\"lesson\":\"Error budgets\"}")],
            items.Select(x => (x.Id, x.Status, x.Content)));
    }

    internal static void AssertErased(CoreDataExport after)
    {
        Assert.Null(after.LabDerivationRequests); Assert.Null(after.LabValidationRecords); Assert.Null(after.LabDerivedItems);
    }

    [Fact]
    public async Task Requests_checks_and_items_are_stored_guarded_withdrawn_exported_and_erased()
    {
        using var host = new JarvisApiFactory();
        var ids = await Scenario(host.Services.GetRequiredService<ICoreTransaction>());
        AssertExport(await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow), ids);
        await LabSourceStorageTests.Erase(host.CreateAuthorisedClient());
        AssertErased(await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow));
    }

    // A version's text is read only one version at a time; withdrawal can be limited to one version (LDS-L1).
    internal static async Task TextAndVersionWithdrawal(ICoreTransaction store)
    {
        await store.ExecuteAsync(async w =>
        {
            await w.AddLabSourceVersionAsync(LabSourceVersionStorageTests.Version(1, text: "Version one text."));
            await w.AddLabSourceVersionAsync(LabSourceVersionStorageTests.Version(2, text: "Version two text."));
            Assert.Equal("Version two text.", (await w.ReadLabSourceVersionTextAsync(Owner, Book, 2))!.Text);   // staged rows are read too
            foreach (var (version, minute) in new[] { (1, 1), (2, 2), (2, 3) })
                await w.AddLabDerivedItemAsync(Item(Guid.NewGuid(), Guid.NewGuid(), version: version, minute: minute));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            Assert.Equal(("Version one text.", LabSourceVersionStatus.Stored), ((await w.ReadLabSourceVersionTextAsync(Owner, Book, 1))!.Text, (await w.ReadLabSourceVersionTextAsync(Owner, Book, 1))!.Status));
            Assert.Null(await w.ReadLabSourceVersionTextAsync(Owner, Book, 9));
            Assert.Null(await w.ReadLabSourceVersionTextAsync("someone-else", Book, 1));
            Assert.Equal(2, await w.WithdrawLabDerivedItemsAsync(Owner, Book, At, versionSequence: 2));
            Assert.Equal(0, await w.WithdrawLabDerivedItemsAsync(Owner, Book, At, versionSequence: 2));
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            var items = await w.ListLabDerivedItemsAsync(Owner, Book, 10);
            Assert.Equal([(2, LabDerivedItemStatus.Withdrawn), (2, LabDerivedItemStatus.Withdrawn), (1, LabDerivedItemStatus.Draft)], items.Select(x => (x.VersionSequence, x.Status)));
            Assert.Equal(1, await w.WithdrawLabDerivedItemsAsync(Owner, Book, At));   // the whole source: only version 1 is left
            return 0;
        });
    }

    [Fact]
    public async Task A_version_text_read_and_a_version_scoped_withdrawal()
    {
        using var host = new JarvisApiFactory();
        await TextAndVersionWithdrawal(host.Services.GetRequiredService<ICoreTransaction>());
    }

    [Fact]
    public void The_bounds_are_the_ones_the_design_sets()
    {
        Assert.Equal((5, 2_000, 10_000), (LabDerivationLimits.ItemsPerVersion, LabDerivationLimits.ItemsPerOwner, LabDerivationLimits.RequestsPerOwner));
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_version_text_and_version_scoped_withdrawal_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await LabDerivationStorageTests.TextAndVersionWithdrawal(host.Services.GetRequiredService<ICoreTransaction>());
    }

    [PostgresFact]
    public async Task Lab_derivations_are_stored_relationally_survive_restart_and_are_erased()
    {
        await using var database = await TestDatabase.CreateAsync();
        LabDerivationStorageTests.Ids ids;
        using (var first = new PostgresApiFactory(database.ConnectionString))
            ids = await LabDerivationStorageTests.Scenario(first.Services.GetRequiredService<ICoreTransaction>());
        using var restarted = new PostgresApiFactory(database.ConnectionString);
        LabDerivationStorageTests.AssertExport(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow), ids);
        using var owner = restarted.AuthorisedClient();
        await LabSourceStorageTests.Erase(owner);
        LabDerivationStorageTests.AssertErased(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow));
    }
}
