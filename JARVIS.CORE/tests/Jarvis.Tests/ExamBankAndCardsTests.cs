using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0052 slice 1b: the question bank, the card lists and a card review withhold a question that is open in an exam, through the real
// routes; closing the exam step shows them again; with no exam the responses are unchanged. No model.
public sealed class ExamBankAndCardsTests
{
    private static readonly TrainingQuestion Q = QuestionBank.All.First(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q));

    private sealed record Lab(JarvisApiFactory Host, HttpClient Owner, Guid Session) : IDisposable
    {
        public void Dispose() { Owner.Dispose(); Host.Dispose(); }
        public T Service<T>() where T : notnull => Host.Services.GetRequiredService<T>();
        public Task<string> Get(string path) => Owner.GetStringAsync(path);
        public Task<TrainingDrillView> StartExam() => Service<TrainingDrillService>().StartAsync(new(Guid.NewGuid(), Session, TrainingMode.RapidDrill, Q.Id, Exam: true), default);
    }

    private static async Task<Lab> Build()
    {
        var host = new JarvisApiFactory(); var owner = host.CreateAuthorisedClient(); var session = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(session, ActivityType.General, "Exam", SessionStatus.Active, null, null, now, now, []));
        // A card for Q, as an earlier ordinary attempt would have made it, holding the reference as its answer.
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.Learning[Q.Id] = new(Q.Id, Q.Domain, Q.Prompt, Q.Reference, 1, 5, now, now); return true; });
        return new(host, owner, session);
    }

    [Fact]
    public async Task With_no_exam_the_bank_and_the_cards_show_the_answer()
    {
        using var lab = await Build();
        Assert.Contains(Q.Reference, await lab.Get("/api/training/questions"));
        Assert.Contains(Q.Reference, await lab.Get("/api/training/learning"));
        Assert.Contains(Q.Reference, await lab.Get("/api/learning"));
        Assert.DoesNotContain("\"withheld\"", (await lab.Get("/api/training/questions")).ToLowerInvariant());
    }

    [Fact]
    public async Task An_open_exam_withholds_the_answer_from_the_bank_the_card_lists_and_a_review()
    {
        using var lab = await Build();
        await lab.StartExam();
        foreach (var path in new[] { "/api/training/questions", "/api/training/learning", "/api/learning", "/api/learning?due=true" })
            Assert.DoesNotContain(Q.Reference, await lab.Get(path));
        foreach (var follow in Q.FollowUps) Assert.DoesNotContain(follow, await lab.Get("/api/training/questions"));
        var bank = (await lab.Owner.GetFromJsonAsync<TrainingQuestion[]>("/api/training/questions", LifeScenarioTests.Json))!;
        Assert.True(bank.Single(x => x.Id == Q.Id).Withheld);
        Assert.Null(bank.First(x => x.Id != Q.Id).Withheld);                         // other questions untouched
        // A review of the card answers with its prompt but not its answer while the exam is open.
        using var reviewed = await lab.Owner.PostAsJsonAsync($"/api/learning/{Q.Id}/reviews",
            new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Good, 4));
        reviewed.EnsureSuccessStatusCode();
        Assert.DoesNotContain(Q.Reference, await reviewed.Content.ReadAsStringAsync());
        // Stored state keeps the answer.
        Assert.Equal(Q.Reference, await lab.Service<IRuntimeStore>().ReadAsync(s => s.Learning[Q.Id].Answer));
    }

    [Fact]
    public async Task Closing_the_exam_step_shows_the_answer_again_everywhere()
    {
        using var lab = await Build();
        var exam = await lab.StartExam();
        await lab.Service<TrainingDrillService>().CancelAsync(exam.Drill.Id, exam.Drill.Revision, default);
        foreach (var path in new[] { "/api/training/questions", "/api/training/learning", "/api/learning" })
            Assert.Contains(Q.Reference, await lab.Get(path));
    }
}
