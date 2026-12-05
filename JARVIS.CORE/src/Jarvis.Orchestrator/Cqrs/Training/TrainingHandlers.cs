using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Cqrs.Training;

public sealed record SubmitTraining(SubmitTrainingAnswerRequest Request) : ICommand<TrainingAttempt>;
public sealed record AssessTraining(Guid Id, SelfAssessmentRequest Request) : ICommand<TrainingAttempt>;
public sealed record CorrectTraining(Guid Id, CorrectTrainingAnswerRequest Request) : ICommand<TrainingAttempt>;
public sealed record DeleteTraining(Guid Id, int Revision) : ICommand<bool>;
public sealed class TrainingCommandHandlers(TrainingService service) :
    ICommandHandler<SubmitTraining, TrainingAttempt>, ICommandHandler<AssessTraining, TrainingAttempt>,
    ICommandHandler<CorrectTraining, TrainingAttempt>, ICommandHandler<DeleteTraining, bool>
{
    public Task<TrainingAttempt> HandleAsync(SubmitTraining c, CancellationToken ct = default) => service.SubmitAsync(c.Request, ct);
    public Task<TrainingAttempt> HandleAsync(AssessTraining c, CancellationToken ct = default) => service.AssessAsync(c.Id, c.Request, ct);
    public Task<TrainingAttempt> HandleAsync(CorrectTraining c, CancellationToken ct = default) => service.CorrectAsync(c.Id, c.Request, ct);
    public Task<bool> HandleAsync(DeleteTraining c, CancellationToken ct = default) => service.DeleteAsync(c.Id, c.Revision, ct);
}

public sealed record GetTraining(Guid Id) : IQuery<TrainingAttempt>;
public sealed record ListTraining(Guid SessionId) : IQuery<IReadOnlyList<TrainingAttemptSummary>>;
public sealed record GetTrainingDashboard(string TimeZone) : IQuery<TrainingDashboard>;
public sealed record ListTrainingCards : IQuery<IReadOnlyList<LearningItem>>;
public sealed record ListCardAssistance : IQuery<IReadOnlyList<CardAssistance>>;
public sealed class TrainingQueryHandlers(IRuntimeReader reader, TimeProvider clock) :
    IQueryHandler<GetTraining, TrainingAttempt>, IQueryHandler<ListTraining, IReadOnlyList<TrainingAttemptSummary>>,
    IQueryHandler<GetTrainingDashboard, TrainingDashboard>, IQueryHandler<ListTrainingCards, IReadOnlyList<LearningItem>>,
    IQueryHandler<ListCardAssistance, IReadOnlyList<CardAssistance>>
{
    // ADR 0052 §3: per card, the live assisted attempts the card leaves out (the same rule the fold uses). Cards without any are omitted.
    public Task<IReadOnlyList<CardAssistance>> HandleAsync(ListCardAssistance q, CancellationToken ct = default) =>
        reader.ReadAsync<IReadOnlyList<CardAssistance>>(s => s.TrainingAttempts.Values
            .Where(a => a.DeletedAt is null && a.Practice is null && a.Assisted == true && TrainingProjection.InterviewEvidence(a) && s.Learning.ContainsKey(a.QuestionId))
            .GroupBy(a => a.QuestionId).Select(g => new CardAssistance(g.Key, g.Count())).OrderBy(x => x.QuestionId).ToList(), ct);
    public Task<IReadOnlyList<LearningItem>> HandleAsync(ListTrainingCards q, CancellationToken ct = default) =>
        // Owner-wide: authored cards in bank order, then retained AI-generated cards from every conversation, each carrying its
        // own GeneratedQuestionId as the origin label. Purged generated cards are already removed by generated purge.
        reader.ReadAsync<IReadOnlyList<LearningItem>>(s =>
        {
            var withheld = ExamPolicy.Withheld(s);   // ADR 0052: same state read as the cards
            return QuestionBank.All.Where(x => s.Learning.ContainsKey(x.Id)).Select(x => s.Learning[x.Id])
                .Concat(s.Learning.Values.Where(x => x.GeneratedQuestionId == x.Id).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id))
                .Select(x => ExamPolicy.Project(x, withheld)).ToList();
        }, ct);
    public Task<TrainingAttempt> HandleAsync(GetTraining q, CancellationToken ct = default) => reader.ReadAsync(s =>
    {
        Guard.Require(s.TrainingAttempts.TryGetValue(q.Id, out var attempt) && attempt.DeletedAt is null, 404, "Training attempt not found.");
        return ExamPolicy.Project(attempt, ExamPolicy.Withheld(s));   // ADR 0052: same state read
    }, ct);
    public Task<IReadOnlyList<TrainingAttemptSummary>> HandleAsync(ListTraining q, CancellationToken ct = default) =>
        reader.ReadAsync<IReadOnlyList<TrainingAttemptSummary>>(s => s.TrainingAttempts.Values
            .Where(x => x.DeletedAt is null && x.Practice is null && x.SessionId == q.SessionId && TrainingProjection.InterviewEvidence(x)).OrderByDescending(x => x.Sequence)
            .Take(50).Select(a => TrainingProjection.Summary(s, a)).ToList(), ct);
    private static TrainingProvenanceCounts? Provenance(RuntimeState state, IEnumerable<TrainingAttempt> attempts)
    {
        var kinds = attempts.Where(x => !x.Skipped).Select(x => TrainingProjection.Provenance(state, x)).ToArray();
        var counts = new TrainingProvenanceCounts(kinds.Count(k => k == TrainingProjection.ExamProvenance),
            kinds.Count(k => k == TrainingProjection.AssistedProvenance), kinds.Count(k => k == TrainingProjection.OrdinaryProvenance));
        return counts.Exam + counts.Assisted == 0 ? null : counts;
    }
    public Task<TrainingDashboard> HandleAsync(GetTrainingDashboard q, CancellationToken ct = default)
    {
        var zone = TrainingProjection.Zone(q.TimeZone);
        return reader.ReadAsync(s =>
        {
            // PF-04: language practice turns are left out of every interview statistic.
            var attempts = s.TrainingAttempts.Values.Where(x => x.DeletedAt is null && x.Practice is null && TrainingProjection.InterviewEvidence(x)).ToList();
            var ids = QuestionBank.All.Select(x => x.Id).ToHashSet();
            var cards = s.Learning.Values.Where(x => ids.Contains(x.Id) || x.GeneratedQuestionId == x.Id).ToList();
            // A domain mean that includes AI-generated questions says so in its source label.
            static string Sources(IEnumerable<LearningItem> group) => string.Join(", ", group.Select(x => x.MasterySource)
                .Concat(group.Any(x => x.GeneratedQuestionId is not null) ? [TrainingProjection.GeneratedOrigin] : []).Distinct());
            return new TrainingDashboard(attempts.Count(x => !x.Skipped), attempts.Count(x => x.Skipped),
                attempts.Where(x => !x.Skipped).Select(x => TimeZoneInfo.ConvertTime(x.SubmittedAt, zone).Date).Distinct().Count(),
                cards.Count(x => x.DueAt <= clock.GetUtcNow()),
                cards.Where(x => x.MasteryScore.HasValue).GroupBy(x => x.Domain)
                    .Select(g => new WeakDomain(g.Key, g.Average(x => x.MasteryScore!.Value), g.Count(), Sources(g))).OrderBy(x => x.MeanScore).ToList(),
                attempts.OrderByDescending(x => x.Sequence).Take(10).Select(a => TrainingProjection.Summary(s, a)).ToList(), zone.Id, Provenance(s, attempts));
        }, ct);
    }
}
