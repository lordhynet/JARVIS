using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Jarvis.Tests;

// ADR 0063 slice 3b: the one-card operation reads only that card's rows under the lock, writes the card and review with the runtime
// change in one transaction, never loads the learning store, and replays without a second review.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task The_one_card_operation_writes_one_review_without_loading_learning()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var original = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
        using var client = host.CreateClient(); var store = host.Services.GetRequiredService<IRuntimeStore>();
        var card = PortCard() with { DueAt = PortAt.AddDays(-1) }; var other = PortCard(); var otherReview = PortReview(other);
        await using (var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(database.ConnectionString).Options))
            await SeedPorts(db, [card, other], [otherReview], []);
        var request = new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Good, 0);
        var now = PortAt.AddHours(1);

        (bool Loaded, LearningItem Result) Rate(RuntimeState s, LearningCardUnit unit)
        {
            Assert.Equal(card, unit.Card);
            var result = unit.Review(request, now, "not_measured");
            s.AgentControls = s.AgentControls with { PaidAiPaused = s.AgentControls.PaidAiPaused };   // a runtime touch in the same write
            return (s.AreLearningPropertiesLoaded, result);
        }
        var first = await store.UpdateWithLearningCardAsync(card.Id, request.RequestId, Rate);
        Assert.False(first.Loaded);
        Assert.True(first.Result.DueAt > card.DueAt);

        var replay = await store.UpdateWithLearningCardAsync(card.Id, request.RequestId, (s, unit) => {
            Assert.NotNull(unit.Replay);
            return (Loaded: s.AreLearningPropertiesLoaded, Result: unit.Review(request, now.AddHours(1), "not_measured")); });
        Assert.False(replay.Loaded); Assert.Equal(first.Result, replay.Result);

        var reviews = await store.ReadAsync(s => s.Reviews.Values.ToArray());
        Assert.Equal(2, reviews.Length);   // the other card's review, and exactly one new one
        var saved = reviews.Single(r => r.RequestId == request.RequestId);
        Assert.Equal((card.Id, ReviewRating.Good, "not_measured"), (saved.Event.LearningItemId, saved.Event.Rating, saved.Event.TimingSource));
        Assert.Equal(first.Result, (await store.ReadLearningItemsByIdsAsync([card.Id])).Single());
        Assert.Equal(other, (await store.ReadLearningItemsByIdsAsync([other.Id])).Single());   // untouched

        // A missing card: the unit has no card, and reviewing it is a 404 that writes nothing.
        var missing = Guid.NewGuid(); var missingRequest = Guid.NewGuid();
        Assert.Equal(404, (await Assert.ThrowsAsync<DomainException>(() => store.UpdateWithLearningCardAsync(missing, missingRequest,
            (s, unit) => unit.Review(new(missingRequest, ReviewRating.Good, 0), now, "not_measured")))).StatusCode);
        Assert.Equal(2, (await store.ReadAsync(s => s.Reviews.Count)));
    }

    // A card with a training baseline: the operation takes the next training sequence and advances it, exactly as the in-memory default
    // (and the scoped ReviewLearningItemAsync) do, and leaves the baseline untouched.
    [PostgresFact]
    public async Task The_one_card_operation_advances_the_training_sequence_like_the_in_memory_store()
    {
        await using var database = await TestDatabase.CreateAsync(); var fixture = LearningFixture(); var id = fixture.Learning.Keys.Single();
        var now = fixture.Learning[id].CreatedAt.AddDays(1); var request = new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Hard, 0);
        using var original = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
        var store = host.Services.GetRequiredService<IRuntimeStore>(); await SeedReviewFixture(store, fixture);
        IRuntimeStore memory = new InMemoryRuntimeStore(); await SeedReviewFixture(memory, fixture);
        LearningItem Rate(RuntimeState s, LearningCardUnit unit) { Assert.NotNull(unit.NextSequence); return unit.Review(request, now, "not_measured"); }
        var expected = await memory.UpdateWithLearningCardAsync(id, request.RequestId, Rate);
        var actual = await store.UpdateWithLearningCardAsync(id, request.RequestId, Rate);
        Assert.Equal(expected, actual);
        var state = await store.ReadAsync(s => s);
        Assert.Equal(43, state.TrainingManualSequences[request.RequestId]); Assert.Equal(44, state.NextTrainingSequence);
        Assert.Equal(fixture.TrainingBaselines[id], state.TrainingBaselines[id]);
        Assert.Equal(actual, state.Learning[id]);
        var memoryState = await memory.ReadAsync(s => s);
        Assert.Equal(memoryState.TrainingManualSequences[request.RequestId], state.TrainingManualSequences[request.RequestId]);
        Assert.Equal(memoryState.NextTrainingSequence, state.NextTrainingSequence);
    }

    // VRRS-M1: reaching for the whole learning store inside the write fails closed and changes nothing, so the store's learning diff
    // can't overwrite the sequence. VRRS-M2: a review under another request id than the one locked is refused.
    [PostgresFact]
    public async Task The_one_card_operation_fails_closed_on_learning_access_or_another_request()
    {
        await using var database = await TestDatabase.CreateAsync(); var fixture = LearningFixture(); var id = fixture.Learning.Keys.Single();
        var now = fixture.Learning[id].CreatedAt.AddDays(1); var request = new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Hard, 0);
        using var original = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
        var store = host.Services.GetRequiredService<IRuntimeStore>(); await SeedReviewFixture(store, fixture);
        IRuntimeStore memory = new InMemoryRuntimeStore(); await SeedReviewFixture(memory, fixture);
        foreach (var target in new[] { store, memory })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => target.UpdateWithLearningCardAsync(id, request.RequestId, (s, unit) => {
                unit.Review(request, now, "not_measured"); return s.Reviews.Count; }));
            Assert.Equal(LearningCardGuard.Message, error.Message);
            Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => target.UpdateWithLearningCardAsync(id, request.RequestId,
                (s, unit) => unit.Review(request with { RequestId = Guid.NewGuid() }, now, "not_measured")))).StatusCode);
            var state = await target.ReadAsync(s => s);
            Assert.Equal(43, state.NextTrainingSequence);   // nothing written by either refused write
            Assert.False(state.Reviews.ContainsKey(request.RequestId)); Assert.Equal(fixture.Learning[id], state.Learning[id]);
        }
        // The guarded write still succeeds when the callback uses only the unit, and advances the sequence once.
        await store.UpdateWithLearningCardAsync(id, request.RequestId, (s, unit) => unit.Review(request, now, "not_measured"));
        Assert.Equal(44, await store.ReadAsync(s => s.NextTrainingSequence));
    }
}
