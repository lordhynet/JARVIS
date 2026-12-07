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

// ADR 0063 slice 1: the batched card read, the Lab-scoped read and the attempted-questions read run asynchronously against the
// learning and training rows only (never the runtime document), under the privacy gate, and return exactly what the everyday
// paths need. The in-memory defaults give the same answers.
public sealed partial class PostgresSessionTests
{
    private static readonly DateTimeOffset PortAt = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    private static LearningItem PortCard(LabProvenance? lab = null) =>
        new(Guid.NewGuid(), LearningDomain.SystemDesign, "Synthetic port prompt", "Synthetic answer", 0, 5, PortAt.AddDays(2), PortAt.AddDays(-1)) { LabProvenance = lab };

    private static LearningReview PortReview(LearningItem card) =>
        new(Guid.NewGuid(), new ReviewEvent(Guid.NewGuid(), card.Id, ReviewRating.Good, TimeSpan.FromSeconds(4), PortAt), card);

    private static TrainingAttempt PortAttempt(Guid question, bool skipped = false, DateTimeOffset? deleted = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), question, 1, TrainingMode.RapidDrill, 1, 1, skipped, PortAt, [], [], DeletedAt: deleted);

    private static async Task SeedPorts(SessionDbContext db, IEnumerable<LearningItem> cards, IEnumerable<LearningReview> reviews, IEnumerable<TrainingAttempt> attempts)
    {
        foreach (var card in cards)
            db.RuntimeLearningRows.Add(new() { Kind = "Learning", Id = card.Id, Json = JsonSerializer.Serialize(card), DueAt = card.DueAt.ToUniversalTime() });
        foreach (var review in reviews)
            db.RuntimeLearningRows.Add(new() { Kind = "Reviews", Id = review.RequestId, Json = JsonSerializer.Serialize(review) });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        foreach (var attempt in attempts)
        {
            var json = JsonSerializer.Serialize(attempt);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"RuntimeTrainingRows\" (\"Kind\",\"Id\",\"Json\") VALUES ('TrainingAttempts',{attempt.Id},CAST({json} AS jsonb))");
        }
    }

    [PostgresFact]
    public async Task Learning_ports_read_only_the_rows_they_need()
    {
        await using var database = await TestDatabase.CreateAsync(); var capture = new QueryReadCapture();
        using var original = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => {
            s.RemoveAll<IHostedService>(); s.RemoveAll<IDbContextFactory<SessionDbContext>>();
            s.AddSingleton<IDbContextFactory<SessionDbContext>>(new QueryContextFactory(database.ConnectionString, capture));
        }));
        using var client = host.CreateClient(); var reader = host.Services.GetRequiredService<IRuntimeReader>();

        var general = PortCard(); var other = PortCard();
        var lab = PortCard(new LabProvenance(Guid.NewGuid(), "Synthetic source", "Synthetic attribution", "CC BY 4.0", false));
        var labReview = PortReview(lab); var generalReview = PortReview(general);
        Guid attempted = Guid.NewGuid(), onlySkipped = Guid.NewGuid(), onlyDeleted = Guid.NewGuid(), never = Guid.NewGuid();
        await using (var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(database.ConnectionString).Options))
            await SeedPorts(db, [general, other, lab], [labReview, generalReview],
                [PortAttempt(attempted), PortAttempt(attempted, skipped: true), PortAttempt(onlySkipped, skipped: true), PortAttempt(onlyDeleted, deleted: PortAt)]);

        capture.Begin();
        var byIds = await reader.ReadLearningItemsByIdsAsync([general.Id, lab.Id, general.Id, Guid.NewGuid()]);
        capture.AssertNarrow();
        Assert.Equal(new[] { general.Id, lab.Id }.Order(), byIds.Select(c => c.Id).Order());
        Assert.Empty(await reader.ReadLearningItemsByIdsAsync([]));

        capture.Begin();
        var labRead = await reader.ReadLabLearningAsync();
        capture.AssertNarrow();
        Assert.Equal([lab.Id], labRead.Cards.Select(c => c.Id));
        Assert.Equal([labReview.RequestId], labRead.Reviews.Select(r => r.RequestId));

        capture.Begin();
        var found = await reader.ReadAttemptedQuestionIdsAsync([attempted, onlySkipped, onlyDeleted, never]);
        Assert.DoesNotContain(capture.Commands, x => x.Contains("RuntimeDocuments", StringComparison.Ordinal));
        Assert.Contains(capture.Commands, x => x.Contains("RuntimeTrainingRows", StringComparison.Ordinal));
        Assert.Equal([attempted], found);

        await Assert.ThrowsAsync<DomainException>(() => reader.ReadLearningItemsByIdsAsync(Enumerable.Range(0, LearningReadProjection.MaximumBatch + 1).Select(_ => Guid.NewGuid()).ToArray()));
    }

    // LRP-M2 and LRP-L1: a review row whose identity differs from its projection fails closed; a legacy attempt without "Skipped"
    // counts as attempted, matching !Skipped in C#.
    [PostgresFact]
    public async Task Lab_reads_fail_closed_on_a_mismatched_review_and_legacy_attempts_count()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var original = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
        using var client = host.CreateClient(); var reader = host.Services.GetRequiredService<IRuntimeReader>();
        var lab = PortCard(new LabProvenance(Guid.NewGuid(), "Synthetic source", "Synthetic attribution", "CC BY 4.0", false));
        var review = PortReview(lab); var legacyQuestion = Guid.NewGuid(); var legacyAttempt = Guid.NewGuid();
        await using (var db = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(database.ConnectionString).Options)) {
            await SeedPorts(db, [lab], [], []);
            // The row id differs from the review record's RequestId.
            db.RuntimeLearningRows.Add(new() { Kind = "Reviews", Id = Guid.NewGuid(), Json = JsonSerializer.Serialize(review) });
            await db.SaveChangesAsync();
            var json = JsonSerializer.Serialize(new { Id = legacyAttempt, QuestionId = legacyQuestion });   // no Skipped field
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"RuntimeTrainingRows\" (\"Kind\",\"Id\",\"Json\") VALUES ('TrainingAttempts',{legacyAttempt},CAST({json} AS jsonb))");
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadLabLearningAsync());
        Assert.Equal([legacyQuestion], await reader.ReadAttemptedQuestionIdsAsync([legacyQuestion]));
        Assert.Empty(await reader.ReadLearningItemsByIdsAsync([]));
    }

    [Fact]
    public async Task The_in_memory_learning_ports_give_the_same_answers()
    {
        var store = new InMemoryRuntimeStore(); IRuntimeReader reader = store;
        var general = PortCard();
        var lab = PortCard(new LabProvenance(Guid.NewGuid(), "Synthetic source", "Synthetic attribution", "CC BY 4.0", false));
        var labReview = PortReview(lab); var generalReview = PortReview(general);
        Guid attempted = Guid.NewGuid(), onlySkipped = Guid.NewGuid();
        await store.UpdateAsync(s => {
            s.Learning[general.Id] = general; s.Learning[lab.Id] = lab;
            s.Reviews[labReview.RequestId] = labReview; s.Reviews[generalReview.RequestId] = generalReview;
            foreach (var a in new[] { PortAttempt(attempted), PortAttempt(onlySkipped, skipped: true) }) s.TrainingAttempts[a.Id] = a;
            return true;
        });
        Assert.Equal(new[] { general.Id, lab.Id }.Order(), (await reader.ReadLearningItemsByIdsAsync([general.Id, lab.Id, general.Id])).Select(c => c.Id).Order());
        var labRead = await reader.ReadLabLearningAsync();
        Assert.Equal([lab.Id], labRead.Cards.Select(c => c.Id));
        Assert.Equal([labReview.RequestId], labRead.Reviews.Select(r => r.RequestId));
        Assert.Equal([attempted], await reader.ReadAttemptedQuestionIdsAsync([attempted, onlySkipped]));
    }
}
