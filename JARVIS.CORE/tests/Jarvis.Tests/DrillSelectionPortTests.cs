using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0063 slice 4: drill selection reads cards and attempted state through the ports, never hydrating learning or training.</summary>
public sealed class DrillSelectionPortTests
{
    private static Guid Question(int n) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}");
    private static readonly int[] Databases = [5, 6, 21, 22, 37, 38, 53, 54];

    private static TrainingAttempt Attempt(int question, bool skipped = false) => new(Guid.NewGuid(), Guid.NewGuid(), Question(question), 1,
        TrainingMode.RapidDrill, 1, 1, skipped, DateTimeOffset.UtcNow, [new(1, "answer", "owner", DateTimeOffset.UtcNow)], []);

    private static async Task<(ProviderFactory Host, Guid Session, IRuntimeStore Store)> Setup()
    {
        var host = new ProviderFactory(_ => throw new InvalidOperationException());
        var session = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(session, ActivityType.General, "Drill fixture", SessionStatus.Active, null, null, now, now, []));
        return (host, session, host.Services.GetRequiredService<IRuntimeStore>());
    }

    [Fact]
    public async Task Spaced_review_prefers_the_weakest_due_card_without_hydration()
    {
        var (host, session, store) = await Setup(); using var _ = host;
        var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => {
            s.Learning[Question(6)] = new(Question(6), LearningDomain.Databases, "p", "a", 1, 5, now.AddDays(-2), now.AddDays(-9), MasteryScore: 4);
            s.Learning[Question(21)] = new(Question(21), LearningDomain.Databases, "p", "a", 1, 5, now.AddDays(-1), now.AddDays(-9), MasteryScore: 1);
            s.Learning[Question(22)] = new(Question(22), LearningDomain.Databases, "p", "a", 1, 5, now.AddDays(3), now.AddDays(-9), MasteryScore: 0);   // not due
            return true; });
        var guarded = new NoHydrationStore(store);
        var drills = new TrainingDrillService(guarded, host.Services.GetRequiredService<ISessionReader>(), TimeProvider.System);
        var view = await drills.StartAsync(new(Guid.NewGuid(), session, TrainingMode.SpacedReview, Topic: LearningDomain.Databases), default);
        Assert.Equal(Question(21), Assert.Single(view.Drill.Steps).QuestionId);
        Assert.True(guarded.Callbacks > 0);
    }

    [Fact]
    public async Task A_new_drill_prefers_an_unattempted_question_and_skipped_or_deleted_attempts_do_not_count()
    {
        var (host, session, store) = await Setup(); using var _ = host;
        await store.UpdateAsync(s => {
            foreach (var n in Databases.Where(n => n != 53 && n != 54)) { var a = Attempt(n); s.TrainingAttempts[a.Id] = a; }
            var skipped = Attempt(54, skipped: true); s.TrainingAttempts[skipped.Id] = skipped;   // 54 stays unattempted
            var deleted = Attempt(53) with { DeletedAt = DateTimeOffset.UtcNow }; s.TrainingAttempts[deleted.Id] = deleted;   // so does 53
            return true; });
        var guarded = new NoHydrationStore(store);
        var drills = new TrainingDrillService(guarded, host.Services.GetRequiredService<ISessionReader>(), TimeProvider.System);
        var view = await drills.StartAsync(new(Guid.NewGuid(), session, TrainingMode.RapidDrill, Topic: LearningDomain.Databases), default);
        Assert.Contains(Assert.Single(view.Drill.Steps).QuestionId, new[] { Question(53), Question(54) });
    }

    [Fact]
    public async Task The_selection_read_matches_the_state_rules()
    {
        var (host, _, store) = await Setup(); using var __ = host;
        var card = new LearningItem(Question(5), LearningDomain.Databases, "p", "a", 1, 5, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await store.UpdateAsync(s => { s.Learning[card.Id] = card; var a = Attempt(6); s.TrainingAttempts[a.Id] = a;
            var k = Attempt(21, skipped: true); s.TrainingAttempts[k.Id] = k; return true; });
        var selection = await TrainingDrillService.ReadSelectionAsync(store);
        Assert.Equal([card.Id], selection.Cards.Keys);
        Assert.Equal([Question(6)], selection.Attempted);
    }

    // Forwards to the real store; any callback that reaches for learning or training state fails. Ports answer from the real store.
    private sealed class NoHydrationStore(IRuntimeStore inner) : IRuntimeStore
    {
        public int Callbacks { get; private set; }
        private Func<RuntimeState, T> Guard<T>(Func<RuntimeState, T> f) => s => {
            Callbacks++;
            s.DeferLearningProperties(() => throw new InvalidOperationException("learning hydration not allowed in this path"));
            s.DeferTrainingProperties(() => throw new InvalidOperationException("training hydration not allowed in this path"));
            var result = f(s);
            s.DeferLearningProperties(() => { }); s.DeferTrainingProperties(() => { });   // the in-memory store serialises afterwards
            return result; };
        public Task<T> ReadAsync<T>(Func<RuntimeState, T> read, CancellationToken ct = default) => inner.ReadAsync(Guard(read), ct);
        public Task<T> UpdateAsync<T>(Func<RuntimeState, T> update, CancellationToken ct = default) => inner.UpdateAsync(Guard(update), ct);
        public Task<IReadOnlyList<LearningItem>> ReadLearningItemsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            inner.ReadLearningItemsByIdsAsync(ids, ct);
        public Task<IReadOnlySet<Guid>> ReadAttemptedQuestionIdsAsync(IReadOnlyCollection<Guid> questionIds, CancellationToken ct = default) =>
            inner.ReadAttemptedQuestionIdsAsync(questionIds, ct);
    }
}
