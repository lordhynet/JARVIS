using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// ADR 0081 slice 2: the no-practice offer on the spoken briefing's Forge block. Today's practice is read only when an offer is
// possible, the field is omitted when there is no offer, and under the byte bound the offer goes before any Forge item.
public sealed class ForgeBriefingOfferTests
{
    private static readonly DateTimeOffset Evening = DateTimeOffset.Parse("2026-12-02T18:00:00Z");   // 18:00 in London (GMT)
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Before_the_offer_time_no_practice_is_read_and_no_offer_is_serialised()
    {
        var reader = new CountingRuntime(new InMemoryRuntimeStore());
        var briefing = await Service(reader).BuildAsync(Evening.AddSeconds(-1));
        Assert.NotNull(briefing); Assert.Null(briefing.Offer);
        Assert.Equal(2, reader.Reads);   // the learning and goal reads only, as before ADR 0081
        Assert.DoesNotContain("offer", JsonSerializer.Serialize(briefing, Web), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_paused_programme_reads_no_practice_even_after_the_offer_time()
    {
        var reader = new CountingRuntime(new InMemoryRuntimeStore());
        var briefing = await new ForgeTodayService(new ForgeTodayReviewTests.AvailabilityFixture(true),
            new ForgeTodayReviewTests.Programmes(ForgeTodayReviewTests.Programme() with { Paused = true }), reader).BuildAsync(Evening);
        Assert.Null(briefing!.Offer); Assert.Equal(2, reader.Reads);
    }

    [Fact]
    public async Task After_the_offer_time_an_empty_day_is_offered_a_rapid_question_or_a_recall_of_due_cards()
    {
        IRuntimeStore store = new InMemoryRuntimeStore(); var reader = new CountingRuntime(store);
        var empty = await Service(reader).BuildAsync(Evening);
        Assert.Equal(new ForgeShortDrillOffer("rapid", "one rapid technical question", 5), empty!.Offer);
        Assert.Equal(3, reader.Reads);
        Assert.Contains("\"offer\":{\"kind\":\"rapid\"", JsonSerializer.Serialize(empty, Web), StringComparison.Ordinal);

        var card = new LearningItem(Guid.NewGuid(), LearningDomain.Databases, "Prompt", "Answer", 1, 5, Evening.AddHours(-1), Evening.AddDays(-3));
        await store.UpdateAsync(s => { s.Learning[card.Id] = card; return true; });
        var due = await Service(store).BuildAsync(Evening);
        Assert.Equal(1, due!.DueReviews); Assert.Equal("recall", due.Offer!.Kind);
    }

    // E361-1: a general card due at 22:00 still counts in the due-before-midnight summary, but core_recall start would not take it
    // at 18:00, so the offer is a rapid question. Each case is cross-checked against a fresh start at the same instant.
    [Theory]
    [InlineData(4 * 60 * 60 * 1000L, 1, "rapid")]
    [InlineData(1L, 1, "rapid")]
    [InlineData(0L, 1, "recall")]
    public async Task Recall_is_offered_only_for_a_card_due_now_while_the_summary_keeps_the_rest_of_today(long dueOffsetMs, int dueReviews, string kind)
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var card = new LearningItem(Guid.NewGuid(), LearningDomain.French, "Prompt", "Answer", 1, 5, Evening.AddMilliseconds(dueOffsetMs), Evening.AddDays(-3));
        await store.UpdateAsync(s => { s.Learning[card.Id] = card; return true; });
        var briefing = await Service(store).BuildAsync(Evening);
        Assert.Equal(dueReviews, briefing!.DueReviews); Assert.Equal(kind, briefing.Offer!.Kind);
        Assert.Equal(kind == "recall", await ForgeShortDrillOfferTests.RecallStarts(store, Evening));
    }

    [Fact]
    public async Task Due_private_and_lab_cards_never_make_the_briefing_offer_a_recall()
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var recording = new LearningItem(Guid.NewGuid(), LearningDomain.InterviewStory, "Prompt", "Answer", 1, 5, Evening.AddHours(-1), Evening.AddDays(-3))
            with { SourceRecordingId = Guid.NewGuid() };
        var lab = new LearningItem(Guid.NewGuid(), LearningDomain.Databases, "Prompt", "Answer", 1, 5, Evening.AddHours(-1), Evening.AddDays(-3))
            with { LabProvenance = new(Guid.NewGuid(), "Fixture", "Fixture", "CC BY", false) };
        await store.UpdateAsync(s => { s.Learning[recording.Id] = recording; s.Learning[lab.Id] = lab; return true; });
        Assert.Equal("rapid", (await Service(store).BuildAsync(Evening))!.Offer!.Kind);
        Assert.False(await ForgeShortDrillOfferTests.RecallStarts(store, Evening));
    }

    [Fact]
    public async Task Practice_recorded_today_removes_the_offer_from_the_briefing()
    {
        IRuntimeStore store = new InMemoryRuntimeStore();
        var answer = new CoachingAttempt(Guid.NewGuid(), Guid.NewGuid(), "point-first", 1, null, null, null, 1, Evening.AddHours(-2),
            [new(1, "Synthetic answer", null, Evening.AddHours(-2))]);
        await store.UpdateAsync(s => { s.CoachingAttempts[answer.Id] = answer; return true; });
        Assert.Null((await Service(store).BuildAsync(Evening))!.Offer);
    }

    [Fact]
    public void Under_the_byte_bound_the_offer_goes_first_then_items_then_the_block()
    {
        var block = new ForgeBriefing("active", 2, 261, "Foundation and reset", null, false,
            [new("French review", 5, "due recall"), new("WEALTH goal", 20, "goal review"), new("TECH: API", 30, "goal review")], 1,
            new ForgeShortDrillOffer("recall", "recall of due cards", 5));
        var steps = VoiceBriefingService.ForgeReductions(block).ToArray();
        Assert.Equal(5, steps.Length);
        Assert.Null(steps[0]!.Offer); Assert.Equal(3, steps[0]!.Top.Count);
        Assert.Equal(new[] { 2, 1, 0 }, steps[1..4].Select(s => s!.Top.Count));
        Assert.All(steps[..4], s => Assert.Null(s!.Offer));
        Assert.Null(steps[4]);
        // Without an offer the existing order is unchanged: items one at a time, then the block.
        Assert.Equal(new int?[] { 2, 1, 0, null }, VoiceBriefingService.ForgeReductions(block with { Offer = null }).Select(s => s?.Top.Count));
    }

    private static ForgeTodayService Service(IRuntimeReader runtime) => new(new ForgeTodayReviewTests.AvailabilityFixture(true),
        new ForgeTodayReviewTests.Programmes(ForgeTodayReviewTests.Programme()), runtime);

    private sealed class CountingRuntime(IRuntimeReader inner) : IRuntimeReader
    {
        public int Reads { get; private set; }
        public Task<T> ReadAsync<T>(Func<RuntimeState, T> read, CancellationToken ct = default) { Reads++; return inner.ReadAsync(read, ct); }
    }
}
