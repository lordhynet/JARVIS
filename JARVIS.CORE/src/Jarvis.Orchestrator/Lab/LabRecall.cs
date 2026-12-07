using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>Self-rated recall evidence for one Lab topic, as counts only (ADR 0053 §2). There is deliberately no percentage.</summary>
public sealed record LabTopicEvidence(LearningDomain Topic, int Cards, int RecentReviews, int RecentRecalled, int DelayedReviews,
    int DelayedRecalled, int Struggling, DateTimeOffset? LastReviewedAt, bool TooFewToSay);

/// <summary>
/// ADR 0053 §1–§3, read models only: the Lab recall queue sized to a session, per-topic evidence, and the topic order derived from it.
/// Lab cards are the LearningItems with LabProvenance; reviews and due dates come from the existing schedule. Nothing is written,
/// generated or paid.
/// </summary>
public static class LabRecall
{
    public static readonly IReadOnlyList<int> SessionMinutes = [15, 30, 60, 90, 120];
    public const int MaxCards = 60, FewReviews = 5;
    public static readonly TimeSpan Recent = TimeSpan.FromDays(30), Delayed = TimeSpan.FromDays(7);

    private static bool Recalled(ReviewRating r) => r is ReviewRating.Good or ReviewRating.Easy;

    /// <summary>The Lab cards and their reviews as the state holds them; the same shape ADR 0063's narrow Lab read returns.</summary>
    public static LabLearningRead Read(RuntimeState state)
    {
        var cards = state.Learning.Values.Where(c => c.LabProvenance is not null).OrderBy(c => c.Id).ToArray();
        var ids = cards.Select(c => c.Id).ToHashSet();
        return new(cards, state.Reviews.Values.Where(r => ids.Contains(r.Event.LearningItemId)).OrderBy(r => r.RequestId).ToArray());
    }

    public static IReadOnlyList<LabTopicEvidence> Evidence(RuntimeState state, DateTimeOffset now) => Evidence(Read(state), now);

    // ADR 0063 §5: evidence from the narrow Lab read only (every Lab card and its reviews), never the whole learning store.
    public static IReadOnlyList<LabTopicEvidence> Evidence(LabLearningRead lab, DateTimeOffset now)
    {
        var cards = lab.Cards.Where(c => c.LabProvenance is not null).ToArray();
        var reviewsByCard = lab.Reviews.Where(r => r.Event.ReviewedAt <= now).GroupBy(r => r.Event.LearningItemId)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Event.ReviewedAt).ThenBy(r => r.Event.Id).ToArray());
        return cards.GroupBy(c => c.Domain).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal).Select(topic =>
        {
            int recent = 0, recentRecalled = 0, delayed = 0, delayedRecalled = 0, struggling = 0; DateTimeOffset? last = null;
            foreach (var card in topic)
            {
                var reviews = reviewsByCard.GetValueOrDefault(card.Id) ?? [];
                DateTimeOffset? previous = null;   // ADR 0053: a first review has no previous review, so it is not delayed-eligible
                foreach (var review in reviews)
                {
                    var at = review.Event.ReviewedAt;
                    if (now - at <= Recent) { recent++; if (Recalled(review.Event.Rating)) recentRecalled++; }
                    if (previous is { } before && at - before >= Delayed) { delayed++; if (Recalled(review.Event.Rating)) delayedRecalled++; }
                    previous = at;
                    if (last is null || at > last) last = at;
                }
                if (reviews.Length >= 2 && reviews[^2..].All(r => !Recalled(r.Event.Rating))) struggling++;
            }
            return new LabTopicEvidence(topic.Key, topic.Count(), recent, recentRecalled, delayed, delayedRecalled, struggling, last, recent < FewReviews);
        }).ToArray();
    }

    /// <summary>
    /// The plan's topic order: topics with struggling cards first, then the lowest delayed retention (fewest recalled per delayed
    /// review, compared without division), then the fewest recent reviews, then by name. Skipped topics are dropped; pinned ones lead.
    /// </summary>
    public static IReadOnlyList<LearningDomain> Order(IReadOnlyList<LabTopicEvidence> evidence, IReadOnlyList<LearningDomain>? pins = null,
        IReadOnlyCollection<LearningDomain>? skips = null)
    {
        var skipped = skips?.ToHashSet() ?? [];
        var ranked = evidence.Where(e => !skipped.Contains(e.Topic)).ToList();
        ranked.Sort((a, b) =>
        {
            var c = (b.Struggling > 0).CompareTo(a.Struggling > 0);
            if (c != 0) return c;
            // a.recalled / a.delayed < b.recalled / b.delayed, cross-multiplied; a topic with no delayed reviews sorts as unknown (first).
            c = (b.DelayedReviews == 0).CompareTo(a.DelayedReviews == 0);
            if (c != 0) return c;
            c = ((long)a.DelayedRecalled * b.DelayedReviews).CompareTo((long)b.DelayedRecalled * a.DelayedReviews);
            if (c != 0) return c;
            c = a.RecentReviews.CompareTo(b.RecentReviews);
            return c != 0 ? c : string.CompareOrdinal(a.Topic.ToString(), b.Topic.ToString());
        });
        var order = ranked.Select(e => e.Topic).ToList();
        var leading = (pins ?? []).Where(p => order.Contains(p)).Distinct().ToList();
        return [.. leading, .. order.Where(t => !leading.Contains(t))];
    }

    /// <summary>Due Lab cards for a session of <paramref name="minutes"/>: minutes ÷ 2 cards (at most 60), by topic order, then due date and difficulty.</summary>
    public static IReadOnlyList<LearningItem> Queue(RuntimeState state, DateTimeOffset now, int minutes, IReadOnlyList<LearningDomain> order) =>
        Queue(Read(state), now, minutes, order);

    public static IReadOnlyList<LearningItem> Queue(LabLearningRead lab, DateTimeOffset now, int minutes, IReadOnlyList<LearningDomain> order)
    {
        Guard.Require(SessionMinutes.Contains(minutes), 400, "Choose a session of 15, 30, 60, 90 or 120 minutes.");
        var rank = order.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        return lab.Cards.Where(c => c.LabProvenance is not null && c.DueAt <= now && rank.ContainsKey(c.Domain))
            .OrderBy(c => rank[c.Domain]).ThenBy(c => c.DueAt).ThenByDescending(c => c.Difficulty).ThenBy(c => c.Id)
            .Take(Math.Min(MaxCards, minutes / 2)).ToArray();
    }
}
