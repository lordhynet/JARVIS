using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Cqrs.Learning;

public sealed record ListLearningItems(bool DueOnly = false) : IQuery<IReadOnlyList<LearningItem>>;
public sealed record GetReviewHistory(Guid ItemId) : IQuery<IReadOnlyList<ReviewEvent>>;
public sealed record GetLearningOverview : IQuery<LearningOverview>;

public sealed class LearningQueryHandlers(IRuntimeReader reader, TimeProvider clock) :
    IQueryHandler<ListLearningItems, IReadOnlyList<LearningItem>>, IQueryHandler<GetReviewHistory, IReadOnlyList<ReviewEvent>>,
    IQueryHandler<GetLearningOverview, LearningOverview>
{
    // ADR 0052: the cards come from the learning reader, so the withheld set is read after them. An exam open when the cards were read
    // and still open is caught; one that started after is caught too; the only possible error is withholding slightly more.
    public async Task<IReadOnlyList<LearningItem>> HandleAsync(ListLearningItems query, CancellationToken ct = default)
    {
        var items = await reader.ReadLearningItemsAsync(query.DueOnly, clock.GetUtcNow(), ct);
        var withheld = await reader.ReadExamWithheldAsync(ct);
        return withheld.Count == 0 ? items : items.Select(x => Jarvis.Orchestrator.Training.ExamPolicy.Project(x, withheld)).ToList();
    }

    public Task<IReadOnlyList<ReviewEvent>> HandleAsync(GetReviewHistory query, CancellationToken ct = default) =>
        reader.ReadLearningHistoryAsync(query.ItemId, ct);

    public Task<LearningOverview> HandleAsync(GetLearningOverview query, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        return reader.ReadLearningOverviewAsync(now, ct);
    }
}
