using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Stories;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0057 §1a: CV claim identity and marks. A reorder keeps a mark, an edit retires that claim's mark only, deleting the story retires
// all of them, a mark against a stale story or a removed claim is refused, and replays are idempotent. Memory and PostgreSQL.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Cv_claim_marks_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await CvClaimStatusTests.Exercise(host.Services);
    }
}

public sealed class CvClaimStatusTests
{
    private const string Kafka = "Moved payment events to Kafka, cutting lag by 40%", Pg = "Owned the PostgreSQL migration for ledgers";

    [Fact]
    public async Task Cv_claim_marks_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    [Fact]
    public void A_claim_hash_ignores_spacing_and_changes_with_the_words()
    {
        Assert.Equal(CvClaims.Hash(Kafka), CvClaims.Hash("  Moved payment events   to Kafka,\ncutting lag by 40%  "));
        Assert.NotEqual(CvClaims.Hash(Kafka), CvClaims.Hash(Kafka + "."));
        Assert.Equal(64, CvClaims.Hash(Kafka).Length);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var store = services.GetRequiredService<IRuntimeStore>();
        var create = services.GetRequiredService<ICommandHandler<CreateStory, Story>>();
        var update = services.GetRequiredService<ICommandHandler<UpdateStory, Story>>();
        var delete = services.GetRequiredService<ICommandHandler<DeleteStory, CommandCompleted>>();
        StoryContent Content(params string[] claims) => new("Payments", "Acme", "Ledger") { CvClaims = claims };
        Task<CvClaimStatus> Mark(Guid story, string claim, int version, string mark, Guid? request = null) =>
            store.UpdateAsync(s => CvClaims.Mark(s, story, CvClaims.Hash(claim), new(request ?? Guid.NewGuid(), version, mark), DateTimeOffset.UtcNow));
        async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;
        Task<IReadOnlyCollection<CvClaimStatus>> Marks() => store.ReadAsync<IReadOnlyCollection<CvClaimStatus>>(s => s.CvClaimStatuses.Values.ToArray());

        var story = await create.HandleAsync(new(new(Guid.NewGuid(), Content(Kafka, Pg))));
        var request = Guid.NewGuid();
        var marked = await Mark(story.Id, Kafka, 1, CvClaims.NeedsWork, request);
        Assert.Equal(marked, await Mark(story.Id, Kafka, 1, CvClaims.NeedsWork, request));                       // replay
        Assert.Equal(409, await Status(() => Mark(story.Id, Kafka, 1, CvClaims.Defended, request)));               // same request, other mark
        await Mark(story.Id, Pg, 1, CvClaims.Defended);
        Assert.Equal(400, await Status(() => Mark(story.Id, Pg, 1, "great")));
        Assert.Equal(404, await Status(() => Mark(Guid.NewGuid(), Pg, 1, CvClaims.Defended)));

        story = await update.HandleAsync(new(story.Id, new(1, Content(Pg, Kafka))));                              // a reorder keeps both marks
        Assert.Equal(2, (await Marks()).Count);
        Assert.Equal(409, await Status(() => Mark(story.Id, Kafka, 1, CvClaims.Defended)));                        // stale story version

        story = await update.HandleAsync(new(story.Id, new(2, Content(Pg, Kafka + " (approximately)"))));         // edit one claim
        var left = Assert.Single(await Marks());
        Assert.Equal((CvClaims.Hash(Pg), CvClaims.Defended), (left.ClaimHash, left.Mark));
        Assert.Equal(409, await Status(() => Mark(story.Id, Kafka, 3, CvClaims.Defended)));                        // the old claim is gone
        await Mark(story.Id, Kafka + " (approximately)", 3, CvClaims.NeedsWork);                                    // the edited claim is new

        var other = await create.HandleAsync(new(new(Guid.NewGuid(), Content(Kafka))));
        await Mark(other.Id, Kafka, 1, CvClaims.Defended);
        await delete.HandleAsync(new(story.Id, 3));
        var remaining = Assert.Single(await Marks());                                                              // unrelated story keeps its mark
        Assert.Equal(other.Id, remaining.StoryId);

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).CvClaimStatuses!;
        Assert.Equal(other.Id, Assert.Single(exported).StoryId);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).CvClaimStatuses);
    }
}

// ADR 0057 §1a: a needs-work claim becomes one practice card carrying the claim's identity. Editing that claim, or deleting the story,
// removes the card with its reviews; the other claim's card and unrelated cards stay. Memory and PostgreSQL.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Cv_claim_cards_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await CvClaimCardTests.Exercise(host.Services);
    }
}

public sealed class CvClaimCardTests
{
    private const string Kafka = "Moved payment events to Kafka, cutting lag by 40%", Pg = "Owned the PostgreSQL migration for ledgers";

    [Fact]
    public async Task Cv_claim_cards_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var store = services.GetRequiredService<IRuntimeStore>(); var learning = services.GetRequiredService<LearningService>();
        var create = services.GetRequiredService<ICommandHandler<CreateStory, Story>>();
        var update = services.GetRequiredService<ICommandHandler<UpdateStory, Story>>();
        var delete = services.GetRequiredService<ICommandHandler<DeleteStory, CommandCompleted>>();
        StoryContent Content(params string[] claims) => new("Payments", "Acme", "Ledger") { CvClaims = claims };
        Task Mark(Guid story, string claim, int version, string mark) =>
            store.UpdateAsync(s => CvClaims.Mark(s, story, CvClaims.Hash(claim), new(Guid.NewGuid(), version, mark), DateTimeOffset.UtcNow));
        Task<LearningItem> Card(Guid story, string claim, int version, Guid request) =>
            store.UpdateAsync(s => CvClaims.NeedsWorkCard(s, story, CvClaims.Hash(claim), new(request, version), DateTimeOffset.UtcNow));
        async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

        var story = await create.HandleAsync(new(new(Guid.NewGuid(), Content(Kafka, Pg))));
        await Mark(story.Id, Kafka, 1, CvClaims.NeedsWork); await Mark(story.Id, Pg, 1, CvClaims.NeedsWork);
        Assert.Equal(400, await Status(() => Card(story.Id, Kafka, 1, Guid.Empty)));
        Assert.Equal(409, await Status(() => Card(story.Id, "Not in the story", 1, Guid.NewGuid())));
        var request = Guid.NewGuid();
        var kafkaCard = await Card(story.Id, Kafka, 1, request);
        Assert.Equal((LearningDomain.InterviewStory, story.Id, CvClaims.Hash(Kafka)), (kafkaCard.Domain, kafkaCard.CvClaimStoryId, kafkaCard.CvClaimHash));
        Assert.Contains(Kafka, kafkaCard.Prompt); Assert.Contains("How was 40% measured, and over what period?", kafkaCard.Prompt);
        Assert.Equal(kafkaCard.Id, (await Card(story.Id, Kafka, 1, request)).Id);                                   // replay
        Assert.Equal(409, await Status(() => Card(story.Id, Kafka, 1, Guid.NewGuid())));                          // one card per claim
        var pgCard = await Card(story.Id, Pg, 1, Guid.NewGuid());
        await learning.ReviewAsync(kafkaCard.Id, new(Guid.NewGuid(), ReviewRating.Hard, 4), default);
        Assert.Equal(1, await store.ReadAsync(s => s.Reviews.Values.Count(r => r.Event.LearningItemId == kafkaCard.Id)));

        await Mark(story.Id, Pg, 1, CvClaims.Defended);                                                             // a mark change keeps cards
        story = await update.HandleAsync(new(story.Id, new(1, Content(Kafka + " (about)", Pg))));                  // edit the Kafka claim
        await store.ReadAsync(s =>
        {
            Assert.False(s.Learning.ContainsKey(kafkaCard.Id));
            Assert.DoesNotContain(s.Reviews.Values, r => r.Event.LearningItemId == kafkaCard.Id);                    // its reviews go with it
            Assert.True(s.Learning.ContainsKey(pgCard.Id));
            return 0;
        });
        Assert.Equal(409, await Status(() => Card(story.Id, Kafka, 2, Guid.NewGuid())));                           // the old claim is gone

        await delete.HandleAsync(new(story.Id, 2));
        Assert.False(await store.ReadAsync(s => s.Learning.ContainsKey(pgCard.Id)));
        Assert.DoesNotContain(Kafka, System.Text.Json.JsonSerializer.Serialize(await services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)));
    }
}
