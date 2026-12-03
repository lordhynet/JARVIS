using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0049 storage: the three new item statuses, the publishing fields, one published card per normalised prompt and per publish
// request, withdrawal clearing the prompt hash, the published-item queries, the per-source practice topic and the card's provenance
// record. The same scenario runs on the in-memory store and on PostgreSQL.
public sealed class LabPracticeStorageTests
{
    private const string Owner = "owner";
    private const string Book = "google-sre-book";
    private static readonly DateTimeOffset At = new(2026, 12, 3, 20, 0, 0, TimeSpan.Zero);
    private static readonly string HashA = new('a', 64), HashB = new('b', 64);

    internal sealed record Ids(Guid First, Guid Second, Guid Third, Guid PublishA, Guid PublishB, Guid CardA, Guid CardB);

    private static LabDerivedItemRecord Published(LabDerivedItemRecord item, Guid request, Guid card, string hash) => item with
    {
        Status = LabDerivedItemStatus.Published, Revision = item.Revision + 1, CardId = card, PublishRequestId = request,
        PublishedDomain = LearningDomain.ProductionDevOps, PromptHash = hash, PublishedAt = At,
    };

    internal static async Task<Ids> Scenario(ICoreTransaction store)
    {
        var ids = new Ids(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // The source carries its practice topic; three accepted items from two versions.
        await store.ExecuteAsync(async w =>
        {
            await w.SaveLabSourceAsync(LabSourceStorageTests.Source() with { PracticeDomain = LearningDomain.ProductionDevOps });
            await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(ids.First, Guid.NewGuid(), version: 2) with { Status = LabDerivedItemStatus.Accepted });
            await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(ids.Second, Guid.NewGuid(), version: 2, minute: 1) with { Status = LabDerivedItemStatus.Accepted });
            await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(ids.Third, Guid.NewGuid(), version: 3, minute: 2) with { Status = LabDerivedItemStatus.Accepted });
            return 0;
        });
        // Publishing two of them; the queries see what this transaction staged.
        await store.ExecuteAsync(async w =>
        {
            Assert.Equal(LearningDomain.ProductionDevOps, (await w.ListLabSourcesAsync(Owner)).Single().PracticeDomain);
            await w.SaveLabDerivedItemAsync(Published((await w.ReadLabDerivedItemAsync(Owner, ids.First))!, ids.PublishA, ids.CardA, HashA));
            await w.SaveLabDerivedItemAsync(Published((await w.ReadLabDerivedItemAsync(Owner, ids.Third))!, ids.PublishB, ids.CardB, HashB));
            Assert.Equal(2, await w.CountPublishedLabItemsAsync(Owner));
            Assert.True(await w.PublishedLabPromptExistsAsync(Owner, HashA));
            Assert.Equal(ids.First, (await w.FindLabItemByPublishRequestAsync(Owner, ids.PublishA))!.Id);
            return 0;
        });
        // Committed: every field round-trips, and the queries filter by owner, source, version and status.
        await store.ExecuteAsync(async w =>
        {
            var first = (await w.ReadLabDerivedItemAsync(Owner, ids.First))!;
            Assert.Equal((LabDerivedItemStatus.Published, 2, ids.CardA, ids.PublishA, LearningDomain.ProductionDevOps, HashA, At, (string?)null),
                (first.Status, first.Revision, first.CardId!.Value, first.PublishRequestId!.Value, first.PublishedDomain!.Value, first.PromptHash, first.PublishedAt!.Value, first.RemovedReason));
            Assert.Equal(2, await w.CountPublishedLabItemsAsync(Owner));
            Assert.Equal(0, await w.CountPublishedLabItemsAsync("someone-else"));
            Assert.Equal(new[] { ids.First, ids.Third }.Order(), (await w.ListPublishedLabItemsAsync(Owner, Book)).Select(x => x.Id).Order());
            Assert.Equal([ids.Third], (await w.ListPublishedLabItemsAsync(Owner, Book, 3)).Select(x => x.Id));
            Assert.Empty(await w.ListPublishedLabItemsAsync(Owner, "aws-builders-library"));
            Assert.False(await w.PublishedLabPromptExistsAsync("someone-else", HashA));
            Assert.Null(await w.FindLabItemByPublishRequestAsync(Owner, Guid.NewGuid()));
            return 0;
        });
        // One published card per normalised prompt, and a publish request is used once.
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivedItemAsync(Published((await w.ReadLabDerivedItemAsync(Owner, ids.Second))!, Guid.NewGuid(), Guid.NewGuid(), HashA));
            return 0;
        }));
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivedItemAsync(Published((await w.ReadLabDerivedItemAsync(Owner, ids.Second))!, ids.PublishA, Guid.NewGuid(), new string('d', 64)));
            return 0;
        }));
        // Retiring keeps the card and publish ids and the reason, and frees the prompt.
        await store.ExecuteAsync(async w =>
        {
            var third = (await w.ReadLabDerivedItemAsync(Owner, ids.Third))!;
            await w.SaveLabDerivedItemAsync(third with { Status = LabDerivedItemStatus.Retired, Revision = third.Revision + 1, PromptHash = null, RemovedReason = "owner-retired" });
            return 0;
        });
        await store.ExecuteAsync(async w =>
        {
            var third = (await w.ReadLabDerivedItemAsync(Owner, ids.Third))!;
            Assert.Equal((LabDerivedItemStatus.Retired, ids.CardB, ids.PublishB, (string?)null, "owner-retired"),
                (third.Status, third.CardId!.Value, third.PublishRequestId!.Value, third.PromptHash, third.RemovedReason));
            Assert.Equal(ids.Third, (await w.FindLabItemByPublishRequestAsync(Owner, ids.PublishB))!.Id);   // a replay finds it, to refuse it
            Assert.False(await w.PublishedLabPromptExistsAsync(Owner, HashB));
            Assert.Equal(1, await w.CountPublishedLabItemsAsync(Owner));
            return 0;
        });
        // Withdrawal (the source excluded) removes the content and the prompt hash and keeps the ids.
        await store.ExecuteAsync(async w => { Assert.Equal(3, await w.WithdrawLabDerivedItemsAsync(Owner, Book, At.AddHours(1))); return 0; });
        await store.ExecuteAsync(async w =>
        {
            var first = (await w.ReadLabDerivedItemAsync(Owner, ids.First))!;
            Assert.Equal((LabDerivedItemStatus.Withdrawn, (string?)null, (string?)null, ids.CardA), (first.Status, first.Content, first.PromptHash, first.CardId!.Value));
            Assert.False(await w.PublishedLabPromptExistsAsync(Owner, HashA));
            Assert.Equal(0, await w.CountPublishedLabItemsAsync(Owner));
            return 0;
        });
        return ids;
    }

    internal static void AssertExport(CoreDataExport export, Ids ids)
    {
        var first = export.LabDerivedItems!.Single(x => x.Id == ids.First);
        Assert.Equal((LabDerivedItemStatus.Withdrawn, ids.CardA, (string?)null), (first.Status, first.CardId!.Value, first.PromptHash));
        Assert.Equal(LearningDomain.ProductionDevOps, export.LabSources!.Single().PracticeDomain);
    }

    [Fact]
    public async Task Publishing_fields_statuses_uniqueness_and_queries_on_the_in_memory_store()
    {
        using var host = new JarvisApiFactory();
        var ids = await Scenario(host.Services.GetRequiredService<ICoreTransaction>());
        AssertExport(await host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow), ids);
    }

    // LPST1: an owner action on a source rebuilds its record; the practice topic must survive it, as the version sequence does.
    [Fact]
    public async Task Owner_source_actions_keep_the_practice_topic()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        var service = new Jarvis.Orchestrator.Lab.LabSourceService(store, host.Services.GetRequiredService<IPrivacyStore>(), TimeProvider.System);
        var owner = new Jarvis.Orchestrator.Lab.LabActor(true, null, null);
        await service.ListAsync(owner);                                                                   // seeds the registry
        await store.ExecuteAsync(async w =>
        {
            var source = (await w.ListLabSourcesAsync(Owner)).Single(x => x.Key == Book);
            await w.SaveLabSourceAsync(source with { PracticeDomain = LearningDomain.ProductionDevOps });
            return 0;
        });
        await service.ApplyAsync(owner, Book, new(Jarvis.Orchestrator.Lab.LabSourceAction.Approve, 1));
        await service.ApplyAsync(owner, Book, new(Jarvis.Orchestrator.Lab.LabSourceAction.Pause, 2));
        Assert.Equal(LearningDomain.ProductionDevOps, (await store.ExecuteAsync(async w => (await w.ListLabSourcesAsync(Owner)).Single(x => x.Key == Book))).PracticeDomain);
    }

    // LPST-L1: the in-memory store refuses a duplicate prompt hash or publish request on insert too, as the database does.
    [Fact]
    public async Task An_insert_with_a_taken_prompt_hash_or_publish_request_is_refused()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        var request = Guid.NewGuid();
        await store.ExecuteAsync(async w =>
        {
            await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(Guid.NewGuid(), Guid.NewGuid()) with { PromptHash = HashA, PublishRequestId = request });
            return 0;
        });
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w =>
            { await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(Guid.NewGuid(), Guid.NewGuid()) with { PromptHash = HashA }); return 0; }));
        await Assert.ThrowsAnyAsync<Exception>(() => store.ExecuteAsync(async w =>
            { await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(Guid.NewGuid(), Guid.NewGuid()) with { PublishRequestId = request }); return 0; }));
    }

    [Fact]
    public void New_statuses_are_appended_and_the_limit_is_the_owners()
    {
        Assert.Equal((0, 1, 2, 3, 4, 5, 6), ((int)LabDerivedItemStatus.Draft, (int)LabDerivedItemStatus.Accepted, (int)LabDerivedItemStatus.Rejected,
            (int)LabDerivedItemStatus.Withdrawn, (int)LabDerivedItemStatus.Published, (int)LabDerivedItemStatus.Retired, (int)LabDerivedItemStatus.Quarantined));
        Assert.Equal(500, LabPracticeLimits.PublishedPerOwner);
    }

    [Fact]
    public void A_card_without_provenance_serialises_exactly_as_before_and_a_Lab_card_carries_it()
    {
        var at = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        var card = new LearningItem(Guid.Parse("11111111-1111-1111-1111-111111111111"), LearningDomain.ProductionDevOps, "Q", "A", 1, 5, at, at);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var plain = JsonSerializer.Serialize(card, options);
        Assert.DoesNotContain("labProvenance", plain);
        Assert.Equal(card, JsonSerializer.Deserialize<LearningItem>(plain, options));
        // A stored card from before this change (no property at all) reads back with no provenance.
        Assert.Null(JsonSerializer.Deserialize<LearningItem>(plain, options)!.LabProvenance);

        var lab = card with { LabProvenance = new LabProvenance(Guid.Parse("22222222-2222-2222-2222-222222222222"), "Site Reliability Engineering",
            "Site Reliability Engineering, Google (CC BY-NC-ND 4.0)", "CC BY-NC-ND 4.0", true) };
        var json = JsonSerializer.Serialize(lab, options);
        Assert.Contains("\"labProvenance\":{\"itemId\":\"22222222-2222-2222-2222-222222222222\",\"sourceName\":\"Site Reliability Engineering\"", json);
        Assert.Equal(lab, JsonSerializer.Deserialize<LearningItem>(json, options));
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_publishing_fields_are_stored_relationally_unique_and_survive_restart()
    {
        await using var database = await TestDatabase.CreateAsync();
        LabPracticeStorageTests.Ids ids;
        using (var first = new PostgresApiFactory(database.ConnectionString))
            ids = await LabPracticeStorageTests.Scenario(first.Services.GetRequiredService<ICoreTransaction>());
        using var restarted = new PostgresApiFactory(database.ConnectionString);
        LabPracticeStorageTests.AssertExport(await restarted.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow), ids);
    }
}
