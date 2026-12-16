using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using System.Text.Json;

namespace Jarvis.Tests;

// ADR 0081 ("no wasted days"): one short drill offered from the offer time on an active programme day with no recorded practice.
// The offer reuses the J4 counts, so private interview material and Lab work never count as practice or make the offer a recall.
public sealed class ForgeShortDrillOfferTests
{
    private static readonly DateTimeOffset Evening = DateTimeOffset.Parse("2026-12-02T18:00:00Z");   // 18:00 in London (GMT)

    private static ForgeWeek Day(int reviews = 0, int training = 0, int coaching = 0, int unclassifiedReviews = 0, int unclassifiedTraining = 0,
        int unclassifiedCoaching = 0) => new(new(2026, 12, 2), new(2026, 12, 2), reviews, training, coaching, 0, 0, null, null, null, [],
        unclassifiedReviews, unclassifiedTraining, unclassifiedCoaching);

    private static ForgeShortDrillOffer? Offer(ForgeWeek day, int due = 0, TimeOnly? at = null, ForgeProgramme? programme = null, DateTimeOffset? when = null)
    {
        programme ??= ForgeTodayReviewTests.Programme();
        return ForgeShortDrillOffers.For(programme, ForgeProgrammePolicy.View(programme, when ?? Evening).Calendar, at ?? new(18, 0), day, due);
    }

    [Fact]
    public void A_day_without_practice_gets_a_rapid_question_or_a_recall_when_cards_are_due()
    {
        Assert.Equal(new ForgeShortDrillOffer("rapid", "one rapid technical question", 5), Offer(Day()));
        Assert.Equal(new ForgeShortDrillOffer("recall", "recall of due cards", 5), Offer(Day(), due: 3));
    }

    [Fact]
    public void Nothing_is_offered_before_the_offer_time()
    {
        Assert.Null(Offer(Day(), at: new(17, 59, 59)));
        Assert.NotNull(Offer(Day(), at: new(23, 59)));
    }

    [Theory]
    [InlineData(1, 0, 0, 0, 0, 0)] [InlineData(0, 1, 0, 0, 0, 0)] [InlineData(0, 0, 1, 0, 0, 0)]
    [InlineData(0, 0, 0, 1, 0, 0)] [InlineData(0, 0, 0, 0, 1, 0)] [InlineData(0, 0, 0, 0, 0, 1)]
    public void Any_recorded_practice_removes_the_offer(int reviews, int training, int coaching, int ur, int ut, int uc) =>
        Assert.Null(Offer(Day(reviews, training, coaching, ur, ut, uc), due: 3));

    [Theory]
    [InlineData("2026-11-28T18:00:00Z", false)]   // before Day 1
    [InlineData("2026-12-02T18:00:00Z", true)]    // paused
    [InlineData("2027-08-19T18:00:00Z", false)]   // the day after graduation (18 August is the last programme day)
    public void Only_an_active_programme_day_gets_an_offer(string at, bool paused) =>
        Assert.Null(Offer(Day(), due: 3, programme: ForgeTodayReviewTests.Programme() with { Paused = paused }, when: DateTimeOffset.Parse(at)));

    [Fact]
    public async Task The_evening_view_offers_a_rapid_question_on_an_empty_day_and_omits_the_field_otherwise()
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var evening = await Service(store).BuildEveningAsync(Evening);
        Assert.Equal("rapid", evening!.Offer!.Kind);
        var before = await Service(store).BuildEveningAsync(Evening.AddSeconds(-1));
        Assert.Null(before!.Offer);
        Assert.DoesNotContain("offer", JsonSerializer.Serialize(before), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_general_card_due_now_makes_it_a_recall_but_private_and_lab_cards_do_not()
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var recording = Card(Evening.AddHours(-1)) with { Domain = LearningDomain.InterviewStory, SourceRecordingId = Guid.NewGuid() };
        var lab = Card(Evening.AddHours(-1)) with { LabProvenance = new(Guid.NewGuid(), "Fixture", "Fixture", "CC BY", false) };
        await store.UpdateAsync(s => { foreach (var c in new[] { recording, lab }) s.Learning[c.Id] = c; return true; });
        Assert.Equal("rapid", (await Service(store).BuildEveningAsync(Evening))!.Offer!.Kind);

        // A due non-technical general card makes it a recall: core_recall covers every general domain.
        var french = Card(Evening.AddHours(-1)) with { Domain = LearningDomain.French };
        await store.UpdateAsync(s => { s.Learning[french.Id] = french; return true; });
        Assert.Equal("recall", (await Service(store).BuildEveningAsync(Evening))!.Offer!.Kind);
    }

    // E361-1: the offer names recall only when core_recall start would take a card now. Each case is cross-checked against a fresh
    // start through the real VoiceRecallService at the same instant.
    [Theory]
    [InlineData(4 * 60 * 60 * 1000L, "rapid")]   // only a card due at 22:00: due later today is not due now
    [InlineData(1L, "rapid")]                    // one millisecond after the read instant
    [InlineData(0L, "recall")]                   // due exactly now
    [InlineData(-60 * 1000L, "recall")]          // due a minute ago
    public async Task Recall_is_offered_only_when_core_recall_start_would_take_a_card_now(long dueOffsetMs, string kind)
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var card = Card(Evening.AddMilliseconds(dueOffsetMs));
        await store.UpdateAsync(s => { s.Learning[card.Id] = card; return true; });
        Assert.Equal(kind, (await Service(store).BuildEveningAsync(Evening))!.Offer!.Kind);
        Assert.Equal(kind == "recall", await RecallStarts(store, Evening));
    }

    [Fact]
    public async Task A_card_one_tick_after_now_is_not_due_now()
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var card = Card(Evening.AddTicks(1));
        await store.UpdateAsync(s => { s.Learning[card.Id] = card; return true; });
        Assert.Equal("rapid", (await Service(store).BuildEveningAsync(Evening))!.Offer!.Kind);
        Assert.False(await RecallStarts(store, Evening));
    }

    internal static async Task<bool> RecallStarts(IRuntimeStore store, DateTimeOffset at)
    {
        var sessions = new Jarvis.Orchestrator.Sessions.InMemorySessionStore(); var session = Guid.NewGuid(); var utterance = Guid.NewGuid();
        await sessions.AddAsync(new(session, ActivityType.General, "Recall fixture", SessionStatus.Active, null, null, at, at, []));
        await sessions.UpdateAsync(session, s => s with { Messages = [new(utterance, "user", "Review my due cards", at)] });
        var view = await new VoiceRecallService(store, sessions, new FixedClock(at)).RunAsync(session, "start", utterance, "None", default);
        return view is not null;
    }
    private sealed class FixedClock(DateTimeOffset at) : TimeProvider { public override DateTimeOffset GetUtcNow() => at; }

    [Fact]
    public async Task General_practice_today_removes_the_offer_but_a_private_interview_answer_does_not()
    {
        IRuntimeStore store = new InMemoryRuntimeStore(); var privateSession = Guid.NewGuid();
        var privateAnswer = Answer(Evening.AddHours(-1)) with { SessionId = privateSession };
        await store.UpdateAsync(s =>
        {
            var debrief = new VoiceCoaching(Guid.NewGuid(), privateSession, "interview-debrief", null, null, null, Guid.Empty, Evening, InterviewRecordId: Guid.NewGuid());
            s.VoiceCoachings[debrief.Id] = debrief; s.CoachingAttempts[privateAnswer.Id] = privateAnswer; return true;
        });
        Assert.NotNull((await Service(store).BuildEveningAsync(Evening))!.Offer);

        var yesterday = Answer(DateTimeOffset.Parse("2026-12-01T23:59:00Z"));
        await store.UpdateAsync(s => { s.CoachingAttempts[yesterday.Id] = yesterday; return true; });
        Assert.NotNull((await Service(store).BuildEveningAsync(Evening))!.Offer);

        var general = Answer(Evening.AddHours(-1));
        await store.UpdateAsync(s => { s.CoachingAttempts[general.Id] = general; return true; });
        Assert.Null((await Service(store).BuildEveningAsync(Evening))!.Offer);
    }

    [Theory]
    [InlineData("2027-03-28T16:59:59Z", false)]   // 17:59:59 BST
    [InlineData("2027-03-28T17:00:00Z", true)]    // 18:00 BST
    [InlineData("2027-03-27T17:59:59Z", false)]   // 17:59:59 GMT, the day before the clocks go forward
    [InlineData("2027-03-27T18:00:00Z", true)]
    public async Task The_offer_time_is_programme_local_across_daylight_saving(string at, bool offered)
    {
        var evening = await Service(new InMemoryRuntimeStore()).BuildEveningAsync(DateTimeOffset.Parse(at));
        Assert.Equal(offered, evening!.Offer is not null);
    }

    private static ForgeTodayService Service(IRuntimeReader runtime) => new(new ForgeTodayReviewTests.AvailabilityFixture(true),
        new ForgeTodayReviewTests.Programmes(ForgeTodayReviewTests.Programme()), runtime);
    private static LearningItem Card(DateTimeOffset due) => new(Guid.NewGuid(), LearningDomain.Databases, "Fixture prompt", "Fixture answer", 1, 5, due, Evening.AddDays(-3));
    private static CoachingAttempt Answer(DateTimeOffset at) => new(Guid.NewGuid(), Guid.NewGuid(), "point-first", 1,
        null, null, null, 1, at, [new(1, "Synthetic answer", null, at)]);
}
