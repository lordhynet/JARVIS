using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Cqrs.Stories;

public sealed record ListStories : IQuery<IReadOnlyList<Story>>;
public sealed record GetStory(Guid Id) : IQuery<Story>;
public sealed record GetStoryReadiness(Guid Id) : IQuery<StoryReadiness>;
public sealed record ListStoryReadiness : IQuery<IReadOnlyList<StoryReadiness>>;

public sealed class StoryQueryHandlers(IRuntimeReader reader) :
    IQueryHandler<ListStories, IReadOnlyList<Story>>, IQueryHandler<GetStory, Story>,
    IQueryHandler<GetStoryReadiness, StoryReadiness>, IQueryHandler<ListStoryReadiness, IReadOnlyList<StoryReadiness>>
{
    // Attachment counts only, not independent verification. Shared by story and prep-pack views of the same state.
    public static IReadOnlyDictionary<Guid, int> QuoteCounts(RuntimeState state) =>
        state.SourceClaims.Values.GroupBy(x => x.StoryId).ToDictionary(g => g.Key, g => g.Count());
    /// <summary>Every story's checklist, least ready first. Shared with the interview preparation view (ADR 0090), so the order can't differ.</summary>
    public static IReadOnlyList<StoryReadiness> Readiness(RuntimeState state)
    {
        var quotes = QuoteCounts(state);
        return state.Stories.Values.Select(story => Jarvis.Orchestrator.Coaching.StoryReadinessChecker.Check(story, quotes.GetValueOrDefault(story.Id)))
            .OrderBy(x => x.Score).ThenBy(x => x.Title, StringComparer.Ordinal).ThenBy(x => x.StoryId).ToList();
    }
    // Read-only, deterministic checklist; least-ready stories first so the owner knows what to work on.
    public Task<StoryReadiness> HandleAsync(GetStoryReadiness query, CancellationToken ct = default) =>
        reader.ReadAsync(s => s.Stories.TryGetValue(query.Id, out var story)
            ? Jarvis.Orchestrator.Coaching.StoryReadinessChecker.Check(story, QuoteCounts(s).GetValueOrDefault(story.Id))
            : throw new DomainException(404, "Story not found."), ct);

    public Task<IReadOnlyList<StoryReadiness>> HandleAsync(ListStoryReadiness query, CancellationToken ct = default) =>
        reader.ReadAsync(Readiness, ct);

    public Task<IReadOnlyList<Story>> HandleAsync(ListStories query, CancellationToken ct = default) =>
        reader.ReadAsync<IReadOnlyList<Story>>(s => s.Stories.Values.OrderByDescending(x => x.UpdatedAt)
            .ThenBy(x => x.Id).ToList(), ct);

    public Task<Story> HandleAsync(GetStory query, CancellationToken ct = default) =>
        reader.ReadAsync(s => s.Stories.TryGetValue(query.Id, out var story) ? story :
            throw new DomainException(404, "Story not found."), ct);
}
