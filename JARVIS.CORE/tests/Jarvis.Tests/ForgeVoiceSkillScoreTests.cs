using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

/// <summary>
/// ADR 0079 slice 2: the coaching-attempts (VOICE) score read model. Corrections and deletions go through the existing
/// CoachingService.Correct and Purge; a spoken correction is the state VoiceCoachingService.CorrectAsync leaves (the same Correct
/// call, plus the replaced ScenarioAnswers entry for a scenario; a standalone record keeps its AnswerUtteranceId).
/// </summary>
public sealed class ForgeVoiceSkillScoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly ForgeSkill Structure = ForgeSkills.All.Single(s => s.Key == "voice.structure");   // point-first: presentation guide 110–140 wpm
    private static readonly ForgeSkill Presenting = ForgeSkills.All.Single(s => s.Key == "voice.presenting");
    private static readonly ForgeSkill Pace = ForgeSkills.All.Single(s => s.Key == "voice.pace");             // no pace guide
    private static string Words(int n, string word = "word") => string.Join(' ', Enumerable.Repeat(word, n)) + ".";

    private readonly RuntimeState state = new();
    private int minute;

    private CoachingAttempt Answer(string exercise, string text, Guid? session = null, int? score = null, int version = 1)
    {
        var at = Now.AddMinutes(++minute);
        var attempt = new CoachingAttempt(Guid.NewGuid(), session ?? Guid.NewGuid(), exercise, version, null, null, null, 1, at, [new(1, text, null, at)]);
        state.CoachingAttempts[attempt.Id] = attempt;
        return score is null ? attempt : Assess(attempt, score.Value);
    }

    private CoachingAttempt Assess(CoachingAttempt attempt, params int?[] values)
    {
        var assessment = new AiCoachAssessment(Guid.NewGuid(), attempt.Id, attempt.Answers[^1].Version,
            values.Select((v, i) => new DimensionScore((AssessmentDimension)i, v, v is null ? null : "q", "r")).ToArray(), "s", [], "m", Now);
        state.AiCoachAssessments[assessment.Id] = assessment;
        var updated = attempt with { Revision = attempt.Revision + 1, AiAssessmentId = assessment.Id };
        state.CoachingAttempts[attempt.Id] = updated; return updated;
    }

    private VoiceTurn Turn(Guid session, string text, double? seconds, bool restricted = false, string role = ChatRoles.User)
    {
        var turn = new VoiceTurn(Guid.NewGuid(), session, role, text, seconds, Now.AddMinutes(++minute), restricted);
        state.VoiceTurns[turn.Id] = turn; return turn;
    }

    // A spoken standalone answer: the record pairs AttemptId with AnswerUtteranceId.
    private (CoachingAttempt Attempt, VoiceTurn Turn, VoiceCoaching Record) Spoken(string exercise, int words, double seconds, int? score = null)
    {
        var attempt = Answer(exercise, Words(words), score: score);
        var turn = Turn(attempt.SessionId, attempt.Answers[0].Text, seconds);
        var record = new VoiceCoaching(Guid.NewGuid(), attempt.SessionId, exercise, null, null, null, Guid.NewGuid(), Now.AddMinutes(++minute),
            "Completed", turn.Id, attempt.Id);
        state.VoiceCoachings[record.Id] = record;
        return (attempt, turn, record);
    }

    // A spoken scenario: ScenarioAttempts[i] pairs with ScenarioAnswers[i]; AnswerUtteranceId names the first turn and is ignored.
    private (CoachingAttempt[] Attempts, VoiceTurn[] Turns, VoiceCoaching Record) Scenario(string key, int words, double seconds)
    {
        var session = Guid.NewGuid();
        var attempts = Enumerable.Range(0, CoachingScenarios.Get(key).Turns.Count)
            .Select(i => Answer(CoachingScenarios.ExerciseId(key, i), Words(words, "w" + i), session)).ToArray();
        var turns = attempts.Select(a => Turn(session, a.Answers[0].Text, seconds)).ToArray();
        var record = new VoiceCoaching(Guid.NewGuid(), session, CoachingScenarios.ExerciseId(key, attempts.Length - 1), null, null, null,
            Guid.NewGuid(), Now.AddMinutes(++minute), "Completed", turns[0].Id, attempts[^1].Id, ScenarioKey: key,
            ScenarioAttempts: attempts.Select(a => a.Id).ToArray(), ScenarioAnswers: turns.Select(t => t.Id).ToArray());
        state.VoiceCoachings[record.Id] = record;
        return (attempts, turns, record);
    }

    private void Correct(CoachingAttempt attempt, string text, double? duration = null) =>
        CoachingService.Correct(state, attempt.Id, new(Guid.NewGuid(), state.CoachingAttempts[attempt.Id].Revision, text, duration), Now.AddMinutes(++minute));

    private ForgeSkillScore Score(ForgeSkill skill) => ForgeSkillScores.ScoreCoaching(skill, state);

    [Fact]
    public void No_evidence_is_not_started_with_every_score_null_and_coaching_evidence_type()
    {
        var s = Score(Structure);
        Assert.Equal(ForgeSkillScores.NotStarted, s.Confidence);
        Assert.Equal(ForgeSkills.CoachingAttempts, s.EvidenceType);
        Assert.Equal(3, s.QuestionCount);
        Assert.Null(s.Accuracy); Assert.Null(s.AccuracyProvenance); Assert.Null(s.Independence); Assert.Null(s.Retention);
        Assert.Null(s.MeanStrongStreak); Assert.Null(s.Fluency); Assert.Equal(0, s.FluencyTurns); Assert.Null(s.FluencyGuideVersion);
    }

    [Fact]
    public void Accuracy_is_the_mean_of_non_null_dimensions_of_the_latest_assessed_answer_per_exercise()
    {
        Assess(Answer("point-first", "first"), 0, 0);                 // older point-first answer: superseded by the latest
        Assess(Answer("point-first", "second"), 4, 2, null);          // latest point-first: mean 3 (null ignored)
        Assess(Answer("recovery", "third"), 1);                       // recovery: 1
        Assess(Answer("workplace-update", "fourth"), null, null);     // every dimension null: not assessed
        var s = Score(Structure);
        Assert.Equal(2, s.Accuracy);                                  // (3 + 1) / 2
        Assert.Equal(ForgeSkillScores.AiAssessed, s.AccuracyProvenance);
        Assert.Equal(4, s.EligibleAttempts); Assert.Equal(3, s.AssessedAttempts);
        Assert.Equal(ForgeSkillScores.Medium, s.Confidence);
        Assert.Null(s.Independence); Assert.Null(s.Retention);
    }

    [Fact]
    public void Confidence_bands_follow_assessed_attempts()
    {
        Answer("point-first", "unassessed");
        Assert.Equal(ForgeSkillScores.None, Score(Structure).Confidence);
        Answer("point-first", "a", score: 3);
        Assert.Equal(ForgeSkillScores.Low, Score(Structure).Confidence);
        Answer("point-first", "b", score: 3); Answer("point-first", "c", score: 3);
        Assert.Equal(ForgeSkillScores.Medium, Score(Structure).Confidence);
        for (var i = 0; i < 7; i++) Answer("recovery", "d" + i, score: 3);
        Assert.Equal(ForgeSkillScores.High, Score(Structure).Confidence);
    }

    [Fact]
    public void A_corrected_answer_is_eligible_but_unassessed_until_assessed_again()
    {
        var attempt = Answer("point-first", "first", score: 4);
        Correct(attempt, "corrected");
        var s = Score(Structure);
        Assert.Equal(1, s.EligibleAttempts); Assert.Equal(0, s.AssessedAttempts); Assert.Null(s.Accuracy);
        // An assessment of the earlier answer version is not current, even if it is re-pointed at.
        var stale = state.AiCoachAssessments.Values.Single();
        state.CoachingAttempts[attempt.Id] = state.CoachingAttempts[attempt.Id] with { AiAssessmentId = stale.Id };
        Assert.Null(Score(Structure).Accuracy);
        Assess(state.CoachingAttempts[attempt.Id], 2);
        Assert.Equal(2, Score(Structure).Accuracy);
    }

    [Fact]
    public void Deleted_private_retired_remembered_interview_other_version_and_changed_story_attempts_count_nowhere()
    {
        var deleted = Spoken("point-first", 80, 40, score: 4).Attempt;
        CoachingService.Purge(state, state.CoachingAttempts[deleted.Id], Now);
        var retired = Spoken("point-first", 80, 40, score: 4).Attempt; state.RetiredSessions.Add(retired.SessionId);
        var hidden = Spoken("point-first", 80, 40, score: 4).Attempt;
        var debrief = new VoiceCoaching(Guid.NewGuid(), hidden.SessionId, "interview-debrief", null, null, null, Guid.Empty, Now, InterviewRecordId: Guid.NewGuid());
        state.VoiceCoachings[debrief.Id] = debrief;                                                       // makes the session private
        var remembered = Answer("point-first", "x", score: 4);
        state.CoachingAttempts[remembered.Id] = state.CoachingAttempts[remembered.Id] with { InterviewQuestionId = Guid.NewGuid() };
        var other = Answer("point-first", "y", score: 4, version: 2);
        var story = Spoken("point-first", 80, 40, score: 4).Attempt;                                      // its story was deleted
        state.CoachingAttempts[story.Id] = state.CoachingAttempts[story.Id] with { StoryId = Guid.NewGuid(), StoryVersion = 1 };
        var s = Score(Structure);
        Assert.Equal(0, s.EligibleAttempts); Assert.Null(s.Accuracy); Assert.Null(s.Fluency); Assert.Equal(0, s.FluencyTurns);
        Assert.Equal(ForgeSkillScores.NotStarted, s.Confidence);
    }

    [Fact]
    public void Fluency_is_the_share_within_the_guide_of_admitted_timed_guided_turns_with_its_denominator_and_guide()
    {
        Spoken("point-first", 80, 40);        // 120 wpm: within 110–140
        Spoken("workplace-update", 80, 60);   // 80 wpm: slower
        Spoken("point-first", 80, 30);        // 160 wpm: faster
        Spoken("point-first", 80, 45);        // 106.7 wpm: slower
        var s = Score(Structure);
        Assert.Equal(0.25, s.Fluency); Assert.Equal(4, s.FluencyTurns); Assert.Equal(PaceTargets.Version, s.FluencyGuideVersion);
        Assert.Equal(ForgeSkillScores.None, s.Confidence);   // spoken but unassessed answers: evidence, no confidence
    }

    [Fact]
    public void Untimed_turns_and_exercises_without_a_guide_leave_fluency_not_measured()
    {
        Spoken("slow-warmup", 80, 40);         // no guide
        Spoken("slower-repeat", 80, 40);
        var pace = Score(Pace);
        Assert.Null(pace.Fluency); Assert.Equal(0, pace.FluencyTurns); Assert.Null(pace.FluencyGuideVersion);
        var untimed = Spoken("point-first", 80, 40);
        state.VoiceTurns[untimed.Turn.Id] = untimed.Turn with { SpeechSeconds = null };
        Assert.Null(Score(Structure).Fluency);
    }

    [Fact]
    public void Only_the_latest_twenty_turns_count_newest_first()
    {
        for (var i = 0; i < 5; i++) Spoken("point-first", 80, 60);    // oldest five: slower
        for (var i = 0; i < 20; i++) Spoken("point-first", 80, 40);   // newest twenty: within
        var s = Score(Structure);
        Assert.Equal(1, s.Fluency); Assert.Equal(ForgeSkillScores.FluencyWindow, s.FluencyTurns);
    }

    [Fact]
    public void Scenario_turns_pair_by_position_and_ignore_the_answer_utterance_field()
    {
        var (_, turns, record) = Scenario("scenario-presentation", 60, 30);   // 120 wpm: within the presentation guide
        var s = Score(Presenting);
        Assert.Equal(3, s.FluencyTurns); Assert.Equal(1, s.Fluency); Assert.Equal(3, s.EligibleAttempts);
        // A scenario's AnswerUtteranceId alone admits nothing.
        state.VoiceCoachings[record.Id] = record with { ScenarioAnswers = [turns[0].Id] };
        Assert.Equal(1, Score(Presenting).FluencyTurns);
        state.VoiceCoachings[record.Id] = record with { ScenarioAnswers = [] };
        Assert.Null(Score(Presenting).Fluency);
    }

    [Fact]
    public void Text_corrections_with_different_or_identical_words_remove_the_answer_from_fluency()
    {
        var changed = Spoken("point-first", 80, 40);
        var same = Spoken("point-first", 80, 40);
        var sameLonger = Spoken("point-first", 80, 40);
        var kept = Spoken("point-first", 80, 40);
        Correct(changed.Attempt, "Different words now.");
        Correct(same.Attempt, same.Attempt.Answers[0].Text);                              // identical text
        Correct(sameLonger.Attempt, sameLonger.Attempt.Answers[0].Text, duration: 90);   // identical text, changed duration
        var s = Score(Structure);
        Assert.Equal(1, s.FluencyTurns); Assert.Equal(1, s.Fluency);
        Assert.Equal(4, s.EligibleAttempts);

        var (attempts, _, _) = Scenario("scenario-presentation", 60, 30);
        Correct(attempts[0], attempts[0].Answers[0].Text);                                // identical text in a scenario
        Correct(attempts[1], "Changed scenario answer.");
        Assert.Equal(1, Score(Presenting).FluencyTurns);
    }

    [Fact]
    public void Spoken_corrections_with_the_same_or_different_words_count_neither_capture()
    {
        // The review counterexample: 80 words at 120 wpm (within), then the same words at 80 wpm (slower). A spoken standalone
        // correction keeps AnswerUtteranceId on the original capture; neither turn counts, so fluency is unknown, not "within".
        var (attempt, original, record) = Spoken("point-first", 80, 40);
        var replacement = Turn(attempt.SessionId, original.Text, 60);
        Correct(attempt, replacement.Text);
        state.VoiceCoachings[record.Id] = record with { Status = "Completed" };
        var s = Score(Structure);
        Assert.Null(s.Fluency); Assert.Equal(0, s.FluencyTurns); Assert.Null(s.FluencyGuideVersion);

        var other = Spoken("point-first", 80, 40);
        var different = Turn(other.Attempt.SessionId, Words(70, "new"), 40);
        Correct(other.Attempt, different.Text);
        Assert.Null(Score(Structure).Fluency);

        // In a scenario the replaced entry names the new capture; it still does not count, and neither does the original.
        var (attempts, turns, scenario) = Scenario("scenario-presentation", 60, 30);
        var again = Turn(scenario.SessionId, turns[2].Text, 45);
        Correct(attempts[2], again.Text);
        state.VoiceCoachings[scenario.Id] = scenario with { ScenarioAnswers = [turns[0].Id, turns[1].Id, again.Id] };
        var p = Score(Presenting);
        Assert.Equal(2, p.FluencyTurns); Assert.Equal(1, p.Fluency);
    }

    [Fact]
    public void A_turn_named_twice_counts_once_and_inconsistent_links_are_excluded()
    {
        var (attempt, turn, record) = Spoken("point-first", 80, 40);
        var copy = record with { Id = Guid.NewGuid() };
        state.VoiceCoachings[copy.Id] = copy;
        Assert.Equal(1, Score(Structure).FluencyTurns);

        void Expect(int turns) => Assert.Equal(turns, Score(Structure).FluencyTurns);
        state.VoiceTurns[turn.Id] = turn with { Restricted = true }; Expect(0);
        state.VoiceTurns[turn.Id] = turn with { Role = ChatRoles.Assistant }; Expect(0);
        state.VoiceTurns[turn.Id] = turn with { SessionId = Guid.NewGuid() }; Expect(0);
        state.VoiceTurns[turn.Id] = turn with { Text = "Not the answer." }; Expect(0);
        state.VoiceTurns.Remove(turn.Id); Expect(0);
        state.VoiceTurns[turn.Id] = turn; Expect(1);
        state.VoiceCoachings.Remove(copy.Id);
        state.VoiceCoachings[record.Id] = record with { SessionId = Guid.NewGuid() }; Expect(0);
        state.VoiceCoachings[record.Id] = record with { SourceRecordingId = Guid.NewGuid() }; Expect(0);
        state.VoiceCoachings[record.Id] = record with { AnswerUtteranceId = null }; Expect(0);
        state.VoiceCoachings[record.Id] = record with { AttemptId = Guid.NewGuid() }; Expect(0);
        state.VoiceCoachings[record.Id] = record; Expect(1);
        CoachingService.Purge(state, state.CoachingAttempts[attempt.Id], Now); Expect(0);
    }

    [Fact]
    public void Readiness_uses_the_existing_rule_over_voice_prerequisites()
    {
        for (var i = 0; i < 3; i++) Answer("point-first", "a" + i, score: 3);
        var voice = ForgeSkills.All.Where(s => s.EvidenceType == ForgeSkills.CoachingAttempts).ToArray();
        var map = ForgeSkillScores.Build(voice, [], new Dictionary<Guid, LearningItem>(), Now,
            voice.ToDictionary(v => v.Key, v => ForgeSkillScores.ScoreCoaching(v, state)));
        Assert.Equal(ForgeSkillScores.Ready, map.Skills.Single(s => s.Key == "voice.plain-words").Readiness);   // structure: medium, 3
        Assert.Equal(ForgeSkillScores.Ahead, map.Skills.Single(s => s.Key == "voice.rapid").Readiness);         // prerequisites not started
        Assert.Throws<InvalidOperationException>(() => ForgeSkillScores.Build(voice, [], new Dictionary<Guid, LearningItem>(), Now));
    }
}
