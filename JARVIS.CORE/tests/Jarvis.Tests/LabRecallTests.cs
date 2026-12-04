using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0053 slice 1: the Lab recall queue, topic evidence and topic order, with a fixed clock. Read models only.
public sealed class LabRecallTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly LabProvenance Lab = new(Guid.NewGuid(), "Google SRE book", "Google", "CC BY-NC-ND 4.0", true);

    private static LearningItem Card(LearningDomain topic, DateTimeOffset due, double difficulty = 5, bool lab = true) =>
        new(Guid.NewGuid(), topic, "Q", "A", 1, difficulty, due, T0, LabProvenance: lab ? Lab : null);

    private static void Review(RuntimeState s, LearningItem card, ReviewRating rating, DateTimeOffset at)
    {
        var id = Guid.NewGuid();
        s.Reviews[id] = new LearningReview(id, new ReviewEvent(Guid.NewGuid(), card.Id, rating, TimeSpan.FromSeconds(5), at), card);
    }

    private static RuntimeState State(params LearningItem[] cards)
    {
        var s = new RuntimeState();
        foreach (var c in cards) s.Learning[c.Id] = c;
        return s;
    }

    [Fact]
    public void Evidence_is_counts_only_with_recent_delayed_struggling_and_too_few()
    {
        var a = Card(LearningDomain.ProductionDevOps, T0); var b = Card(LearningDomain.ProductionDevOps, T0);
        var other = Card(LearningDomain.Databases, T0); var plain = Card(LearningDomain.Databases, T0, lab: false);
        var s = State(a, b, other, plain);
        // a: day 2 Good (first: not delayed-eligible), day 10 Good (8 days after day 2: delayed, recalled), day 11 Again;
        // b: day 1 Again, day 2 Hard (struggling).
        Review(s, a, ReviewRating.Good, T0.AddDays(2)); Review(s, a, ReviewRating.Good, T0.AddDays(10)); Review(s, a, ReviewRating.Again, T0.AddDays(11));
        Review(s, b, ReviewRating.Again, T0.AddDays(1)); Review(s, b, ReviewRating.Hard, T0.AddDays(2));
        Review(s, plain, ReviewRating.Again, T0.AddDays(1));                              // not a Lab card: never counted
        var now = T0.AddDays(12);
        var e = LabRecall.Evidence(s, now).ToDictionary(x => x.Topic);
        var ops = e[LearningDomain.ProductionDevOps];
        Assert.Equal((2, 5, 2, 1, 1, 1, T0.AddDays(11), false),
            (ops.Cards, ops.RecentReviews, ops.RecentRecalled, ops.DelayedReviews, ops.DelayedRecalled, ops.Struggling, ops.LastReviewedAt, ops.TooFewToSay));
        var db = e[LearningDomain.Databases];
        Assert.Equal((1, 0, null as DateTimeOffset?, true), (db.Cards, db.RecentReviews, db.LastReviewedAt, db.TooFewToSay));
        Assert.DoesNotContain(typeof(LabTopicEvidence).GetProperties(), p => p.Name.Contains("Percent", StringComparison.OrdinalIgnoreCase) || p.PropertyType == typeof(double));
        // Reviews older than 30 days leave the recent counts; a review in the future (clock skew) is ignored.
        Assert.Equal(0, LabRecall.Evidence(s, T0.AddDays(45)).Single(x => x.Topic == LearningDomain.ProductionDevOps).RecentReviews);
        Assert.Equal(0, LabRecall.Evidence(s, T0).Single(x => x.Topic == LearningDomain.ProductionDevOps).RecentReviews);
    }

    // ADR 0053 review gate: delayed retention needs a previous review. A card first reviewed long after it was created contributes
    // no delayed evidence (unknown, not a success or a failure).
    [Fact]
    public void A_first_review_is_never_delayed_evidence_however_late()
    {
        var card = Card(LearningDomain.Databases, T0);
        var s = State(card);
        Review(s, card, ReviewRating.Again, T0.AddDays(20));
        var e = LabRecall.Evidence(s, T0.AddDays(21)).Single();
        Assert.Equal((1, 0, 0), (e.RecentReviews, e.DelayedReviews, e.DelayedRecalled));
    }

    [Fact]
    public void Weak_topics_lead_and_pins_and_skips_are_honoured()
    {
        LabTopicEvidence E(LearningDomain t, int struggling, int delayed, int delayedRecalled, int recent) =>
            new(t, 3, recent, 0, delayed, delayedRecalled, struggling, null, recent < 5);
        var evidence = new[]
        {
            E(LearningDomain.Databases, 0, 4, 4, 9),          // strong
            E(LearningDomain.ProductionDevOps, 1, 4, 3, 9),   // struggling cards
            E(LearningDomain.SystemDesign, 0, 4, 1, 9),       // weak delayed retention
            E(LearningDomain.DistributedSystems, 0, 0, 0, 2), // unknown: no delayed reviews yet
        };
        Assert.Equal([LearningDomain.ProductionDevOps, LearningDomain.DistributedSystems, LearningDomain.SystemDesign, LearningDomain.Databases],
            LabRecall.Order(evidence));
        Assert.Equal([LearningDomain.Databases, LearningDomain.ProductionDevOps, LearningDomain.DistributedSystems],
            LabRecall.Order(evidence, pins: [LearningDomain.Databases], skips: [LearningDomain.SystemDesign]));
    }

    [Fact]
    public void The_queue_is_due_lab_cards_by_topic_order_then_due_date_sized_to_the_session()
    {
        var now = T0.AddDays(5);
        var ops1 = Card(LearningDomain.ProductionDevOps, T0.AddDays(2)); var ops2 = Card(LearningDomain.ProductionDevOps, T0.AddDays(1));
        var db = Card(LearningDomain.Databases, T0.AddDays(1)); var notDue = Card(LearningDomain.Databases, T0.AddDays(6));
        var plain = Card(LearningDomain.Databases, T0, lab: false);
        var s = State(ops1, ops2, db, notDue, plain);
        var queue = LabRecall.Queue(s, now, 15, [LearningDomain.ProductionDevOps, LearningDomain.Databases]);
        Assert.Equal([ops2.Id, ops1.Id, db.Id], queue.Select(c => c.Id));
        Assert.DoesNotContain(LabRecall.Queue(s, now, 15, [LearningDomain.Databases]), c => c.Domain == LearningDomain.ProductionDevOps);   // skipped topic
        var many = State(Enumerable.Range(0, 80).Select(_ => Card(LearningDomain.Databases, T0)).ToArray());
        Assert.Equal(7, LabRecall.Queue(many, now, 15, [LearningDomain.Databases]).Count);    // 15 ÷ 2
        Assert.Equal(60, LabRecall.Queue(many, now, 120, [LearningDomain.Databases]).Count);  // capped
        Assert.Equal(400, Assert.Throws<DomainException>(() => LabRecall.Queue(s, now, 45, [])).StatusCode);
    }

    [Fact]
    public void A_reviewed_card_comes_back_exactly_when_the_existing_schedule_says()
    {
        var card = Card(LearningDomain.Databases, T0);
        var reviewed = TrainingProjection.Manual(card, ReviewRating.Good, T0);               // the existing manual-interval-v1 rule
        var s = State(reviewed);
        Assert.Empty(LabRecall.Queue(s, reviewed.DueAt.AddMinutes(-1), 15, [LearningDomain.Databases]));
        Assert.Single(LabRecall.Queue(s, reviewed.DueAt, 15, [LearningDomain.Databases]));
    }
}
