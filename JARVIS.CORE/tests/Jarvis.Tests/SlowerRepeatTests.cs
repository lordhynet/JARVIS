using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0085: a slower repeat's measured pace against the practice answer just before it.</summary>
public sealed class SlowerRepeatTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private readonly RuntimeState state = new();
    private readonly Guid session = Guid.NewGuid();
    private DateTimeOffset now = Start;

    private static string Words(int count, string word = "word") => string.Join(' ', Enumerable.Repeat(word, count)) + ".";

    private CoachingAttempt Attempt(string exercise, string text, Guid? inSession = null)
    {
        now = now.AddMinutes(1);
        var attempt = new CoachingAttempt(Guid.NewGuid(), inSession ?? session, exercise, 1, null, null, null, 1, now, [new(1, text, null, now)]);
        state.CoachingAttempts[attempt.Id] = attempt; return attempt;
    }

    private VoiceTurn Turn(CoachingAttempt attempt, double? seconds, bool restricted = false)
    {
        var turn = new VoiceTurn(Guid.NewGuid(), attempt.SessionId, ChatRoles.User, attempt.Answers[0].Text, seconds, attempt.CreatedAt, restricted);
        state.VoiceTurns[turn.Id] = turn; return turn;
    }

    // A spoken standalone answer. The record is created a little before its answer is saved.
    private (VoiceCoaching Record, CoachingAttempt Attempt, VoiceTurn Turn) Spoken(string exercise, int words, double? seconds, Guid? inSession = null, bool restricted = false)
    {
        var attempt = Attempt(exercise, Words(words), inSession); var turn = Turn(attempt, seconds, restricted);
        var record = new VoiceCoaching(Guid.NewGuid(), attempt.SessionId, exercise, null, null, null, Guid.NewGuid(), now.AddSeconds(-30),
            "Completed", turn.Id, attempt.Id);
        state.VoiceCoachings[record.Id] = record; return (record, attempt, turn);
    }

    private RepeatPace Repeat(int words = 100, double? seconds = 50) => SlowerRepeat.Compare(state, Spoken(SlowerRepeat.Exercise, words, seconds).Record)!;

    private static void NotCompared(string reason, RepeatPace? result)
    {
        Assert.NotNull(result); Assert.Equal(SlowerRepeat.NotCompared, result.Label); Assert.Contains(reason, result.Summary);
        Assert.Null(result.SlowerByPercent); Assert.Null(result.OriginalTurnId); Assert.Null(result.OriginalTitle);
    }

    [Theory]
    [InlineData(-10, SlowerRepeat.NotSlower)] [InlineData(0, SlowerRepeat.NotSlower)] [InlineData(4.9, SlowerRepeat.NotSlower)]
    [InlineData(5, SlowerRepeat.ALittle)] [InlineData(14.9, SlowerRepeat.ALittle)]
    [InlineData(15, SlowerRepeat.AboutTwenty)] [InlineData(25, SlowerRepeat.AboutTwenty)] [InlineData(25.1, SlowerRepeat.MoreThanAsked)]
    public void Label_boundaries(double slower, string label) => Assert.Equal(label, SlowerRepeat.Label(slower));

    [Fact]
    public void The_repeat_is_compared_with_the_answer_before_it_and_names_it()
    {
        var original = Spoken("point-first", 100, 40);   // 150 words a minute
        var result = Repeat(100, 50);                    // 120
        Assert.Equal((SlowerRepeat.AboutTwenty, 20d, 150d, 120d), (result.Label, result.SlowerByPercent, result.OriginalWordsPerMinute, result.RepeatWordsPerMinute));
        Assert.Equal(original.Turn.Id, result.OriginalTurnId); Assert.Equal(SlowerRepeat.Version, result.Version);
        Assert.Equal($"150 words a minute in '{CoachingCatalog.Get("point-first").Title}', then 120 in the repeat: 20% slower.", result.Summary);
        Assert.DoesNotContain("word word", result.Summary);
    }

    [Fact]
    public void A_faster_or_equal_repeat_is_not_slower()
    {
        Spoken("point-first", 100, 50);
        var faster = Repeat(100, 40); Assert.Equal(SlowerRepeat.NotSlower, faster.Label); Assert.EndsWith("25% faster.", faster.Summary);
        var same = Repeat(100, 50); Assert.Equal(SlowerRepeat.NotSlower, same.Label); Assert.EndsWith("the same pace.", same.Summary);
    }

    [Fact]
    public void A_second_repeat_uses_the_same_original_and_a_warm_up_is_passed_over()
    {
        var original = Spoken("point-first", 100, 40);
        Spoken(SlowerRepeat.WarmUp, 100, 80);
        Assert.Equal(original.Turn.Id, Repeat(100, 45).OriginalTurnId);
        var second = Repeat(100, 50);
        Assert.Equal(original.Turn.Id, second.OriginalTurnId); Assert.Equal(20, second.SlowerByPercent);
    }

    [Fact]
    public void A_scenario_answer_is_paired_by_position()
    {
        var key = "scenario-recruiter";
        var attempts = Enumerable.Range(0, 2).Select(i => Attempt(CoachingScenarios.ExerciseId(key, i), Words(100, "w" + i))).ToArray();
        var turns = new[] { Turn(attempts[0], 30), Turn(attempts[1], 40) };
        var record = new VoiceCoaching(Guid.NewGuid(), session, CoachingScenarios.ExerciseId(key, 1), null, null, null, Guid.NewGuid(), Start,
            "Cancelled", turns[0].Id, attempts[1].Id, ScenarioKey: key, ScenarioAttempts: attempts.Select(a => a.Id).ToArray(),
            ScenarioAnswers: turns.Select(t => t.Id).ToArray());
        state.VoiceCoachings[record.Id] = record;
        var result = Repeat(100, 50);
        Assert.Equal(turns[1].Id, result.OriginalTurnId); Assert.Equal(20, result.SlowerByPercent);
    }

    [Fact]
    public void An_unusable_latest_answer_never_falls_back_to_an_older_one()
    {
        Spoken("point-first", 100, 40);   // would qualify
        Attempt("recovery", Words(100)); NotCompared("the answer before it is not linked to captured speech", Repeat());
        Spoken("recovery", 100, null); NotCompared("the answer before it has no measured duration", Repeat());
        Spoken("recovery", 100, 40, restricted: true); NotCompared("the answer before it is not linked to captured speech", Repeat());
        Spoken("recovery", 19, 10); NotCompared("the answer before it is too short", Repeat());
        Spoken("recovery", 100, 4.9); NotCompared("the answer before it is too short", Repeat());
        var corrected = Spoken("recovery", 100, 40).Attempt;
        CoachingService.Correct(state, corrected.Id, new(Guid.NewGuid(), 1, "Corrected."), now); NotCompared("the answer before it was corrected", Repeat());
        var deleted = Spoken("recovery", 100, 40).Attempt;
        CoachingService.Purge(state, deleted, now); NotCompared("the answer before it was deleted", Repeat());
    }

    [Fact]
    public void A_later_technical_answer_is_the_latest_one_but_a_skip_is_not_an_answer()
    {
        Spoken("point-first", 100, 40);
        TrainingAttempt Technical(bool skipped) => new(Guid.NewGuid(), session, Guid.NewGuid(), 1, TrainingMode.RapidDrill, 1, 1, skipped, now.AddSeconds(5), [], []);
        var skip = Technical(true); state.TrainingAttempts[skip.Id] = skip; Assert.Equal(20, Repeat().SlowerByPercent);
        var answer = Technical(false); state.TrainingAttempts[answer.Id] = answer; NotCompared("a technical one", Repeat());
    }

    [Fact]
    public void Technical_answer_times_are_read_without_loading_the_training_history()
    {
        Spoken("point-first", 100, 40); var first = Spoken(SlowerRepeat.Exercise, 100, 50).Record; var reads = 0; var technicalAt = now.AddSeconds(5);
        state.DeferTrainingProperties(() => throw new InvalidOperationException("The training history must not be loaded."), asked => {
            reads++; Assert.Equal([session], asked); return new[] { technicalAt }.ToLookup(_ => session);
        });
        Assert.Equal(20, SlowerRepeat.Compare(state, first)!.SlowerByPercent);   // the technical answer came after this one
        NotCompared("a technical one", Repeat());
        Assert.Equal(1, reads); Assert.False(state.AreTrainingPropertiesLoaded);
        // A state that has left its store callback can't read anything more.
        state.CloseTrainingProperties(); Assert.Throws<InvalidOperationException>(() => SlowerRepeat.Compare(state, first));
    }

    [Fact]
    public void The_overview_asks_once_for_the_sessions_with_a_repeat()
    {
        var other = Guid.NewGuid(); Spoken("point-first", 100, 40); Spoken(SlowerRepeat.Exercise, 100, 50);
        Spoken("point-first", 100, 40, other); Spoken(SlowerRepeat.Exercise, 100, 50, other); Spoken("point-first", 100, 40, Guid.NewGuid());
        var asked = new List<Guid[]>();
        state.DeferTrainingProperties(() => throw new InvalidOperationException("The training history must not be loaded."),
            ids => { asked.Add(ids.Order().ToArray()); return Array.Empty<Guid>().ToLookup(id => id, _ => Start); });
        var overview = SpeechDelivery.Sessions(state); Assert.Equal(3, overview.Count);
        Assert.Equal(2, overview.Count(x => x.Trend.Any(t => t.Repeat?.SlowerByPercent == 20)));
        Assert.Equal(new[] { session, other }.Order(), Assert.Single(asked));
        SpeechDelivery.Sessions(state, session); Assert.Single(asked);                                       // already read, though there was nothing to find
    }

    [Fact]
    public void The_word_second_and_length_limits_are_inclusive()
    {
        Spoken("point-first", 20, 5);
        Assert.NotNull(Repeat(20, 6).SlowerByPercent); Assert.NotNull(Repeat(40, 20).SlowerByPercent);
        NotCompared("too different in length", Repeat(41, 20));
        NotCompared("the repeat is too short", Repeat(19, 10)); NotCompared("the repeat is too short", Repeat(20, 4.9));
        Spoken("point-first", 100, 40);
        Assert.NotNull(Repeat(50, 25).SlowerByPercent); NotCompared("too different in length", Repeat(49, 25));
    }

    [Fact]
    public void Only_an_answer_from_the_last_thirty_minutes_of_the_same_session_counts()
    {
        Spoken("point-first", 100, 40, inSession: Guid.NewGuid());
        NotCompared("no practice answer", Repeat());
        var original = Spoken("point-first", 100, 40).Attempt; var repeat = Spoken(SlowerRepeat.Exercise, 100, 50).Record;
        Assert.Equal(20, SlowerRepeat.Compare(state, repeat with { CreatedAt = original.CreatedAt + SlowerRepeat.Window })!.SlowerByPercent);
        NotCompared("no practice answer", SlowerRepeat.Compare(state, repeat with { CreatedAt = original.CreatedAt + SlowerRepeat.Window + TimeSpan.FromTicks(1) }));
    }

    [Fact]
    public void A_corrected_repeat_is_not_compared_and_a_deleted_private_retired_or_other_one_has_nothing()
    {
        var original = Spoken("point-first", 100, 40); Assert.Null(SlowerRepeat.Compare(state, original.Record));
        var repeat = Spoken(SlowerRepeat.Exercise, 100, 50);
        Assert.Null(SlowerRepeat.Compare(state, repeat.Record with { SourceRecordingId = Guid.NewGuid() }));
        Assert.Null(SlowerRepeat.Compare(state, repeat.Record with { InterviewRecordId = Guid.NewGuid() }));
        state.RetiredSessions.Add(session); Assert.Null(SlowerRepeat.Compare(state, repeat.Record)); state.RetiredSessions.Remove(session);
        CoachingService.Correct(state, repeat.Attempt.Id, new(Guid.NewGuid(), 1, "Corrected."), now);
        NotCompared("the repeat was corrected", SlowerRepeat.Compare(state, repeat.Record));
        CoachingService.Purge(state, state.CoachingAttempts[repeat.Attempt.Id], now); Assert.Null(SlowerRepeat.Compare(state, repeat.Record));
    }

    [Fact]
    public void The_delivery_view_carries_it_on_the_repeat_turn_only()
    {
        var original = Spoken("point-first", 100, 40); var repeat = Spoken(SlowerRepeat.Exercise, 100, 50);
        var trend = Assert.Single(SpeechDelivery.Sessions(state, session)).Trend.ToDictionary(t => t.TurnId);
        Assert.Null(trend[original.Turn.Id].Repeat); Assert.Equal(20, trend[repeat.Turn.Id].Repeat!.SlowerByPercent);
        Assert.Null(trend[repeat.Turn.Id].PaceLabel);   // ADR 0071: still no absolute guide for this exercise
    }

    [Fact]
    public async Task The_voice_tool_says_it_for_the_repeat_and_for_nothing_else()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No paid calls."));
        var services = host.Services; var id = Guid.NewGuid(); var at = DateTimeOffset.UtcNow;
        await services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Slower repeat fixture", SessionStatus.Active, null, null, at, at, []));
        await VoiceToolFixture.OpenAsync(services, id);
        async Task<JsonElement> Tool(string action, string text, double? seconds, string? exercise = null)
        {
            var source = Guid.NewGuid();
            await services.GetRequiredService<VoiceTranscriptService>().RecordAsync(id, source, ChatRoles.User, text, seconds, default);
            var json = await services.GetRequiredService<CoreVoiceTools>().ExecuteAsync("core_coaching", JsonSerializer.Serialize(new { action, utterance_id = source,
                exercise_id = exercise, story_id = (Guid?)null, story_version = (int?)null, claim_index = (int?)null }), id, new HashSet<Guid> { source }, default);
            var root = JsonDocument.Parse(json).RootElement; Assert.True(root.GetProperty("ok").GetBoolean(), json); return root.GetProperty("result");
        }
        await Tool("start", "Start point first", 2, "point-first");
        var first = await Tool("answer", Words(100), 40);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("slowerRepeat").ValueKind); Assert.Equal("not_measured", first.GetProperty("timingSource").GetString());
        await Tool("start", "Say it again, slower", 2, SlowerRepeat.Exercise);
        var second = await Tool("answer", Words(100), 50);
        Assert.EndsWith("then 120 in the repeat: 20% slower.", second.GetProperty("slowerRepeat").GetString());
        Assert.Equal("captured_speech_duration", second.GetProperty("timingSource").GetString());
        Assert.Contains("not a grade", second.GetProperty("assessment").GetString());
    }
}
