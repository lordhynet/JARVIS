using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

/// <summary>ADR 0080: the CAREER catalogue, scored by the ADR 0079 coaching-attempts read model unchanged.</summary>
public sealed class ForgeCareerSkillTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 19, 0, 0, TimeSpan.Zero);
    private static ForgeSkill Skill(string key) => ForgeSkills.All.Single(s => s.Key == key);
    private static string Words(int n) => string.Join(' ', Enumerable.Repeat("word", n)) + ".";

    [Fact]
    public void Career_lists_every_interview_exercise_and_scenario_turn_except_the_debrief_exactly_once()
    {
        var career = ForgeSkills.All.Where(s => s.DivisionKey == "forge.career").ToArray();
        Assert.Equal(8, career.Length);
        Assert.All(career, s => { Assert.Equal(ForgeSkills.CoachingAttempts, s.EvidenceType); Assert.Empty(s.Questions); Assert.StartsWith("career.", s.Key); });
        var listed = career.SelectMany(s => s.Exercises).Select(e => e.ExerciseId).ToArray();
        Assert.Equal(listed.Length, listed.Distinct().Count());
        // Every turn of every Interview-area scenario, plus every Interview-area standalone exercise but interview-debrief.
        var standalone = CoachingCatalog.Exercises.Where(e => e.Area == CoachingArea.Interview && !CoachingScenarios.Contains(e.Id) &&
            e.Id != "interview-debrief").Select(e => e.Id);
        var scenarioTurns = CoachingScenarios.Exercises.Where(e => e.Area == CoachingArea.Interview).Select(e => e.Id);
        var expected = standalone.Concat(scenarioTurns).Order().ToArray();
        Assert.Equal(51, expected.Length);
        Assert.Equal(expected, listed.Order());
        Assert.DoesNotContain("interview-debrief", listed);
        // No overlap with VOICE, and the whole catalogue (TECH, VOICE, CAREER) validates.
        var voice = ForgeSkills.All.Where(s => s.DivisionKey == "forge.voice").SelectMany(s => s.Exercises).Select(e => e.ExerciseId);
        Assert.Empty(listed.Intersect(voice));
        Assert.Empty(ForgeSkills.Validate(ForgeSkills.All));
        Assert.Equal(["career.behavioural", "career.hiring-manager"], Skill("career.pressure").Prerequisites);
    }

    private readonly RuntimeState state = new();
    private int minute;

    private CoachingAttempt Answer(string exercise, string text, int score, Guid? story = null, int? claim = null, string? claimHash = null)
    {
        var at = Now.AddMinutes(++minute);
        var attempt = new CoachingAttempt(Guid.NewGuid(), Guid.NewGuid(), exercise, 1, story, story is null ? null : 1, claim, 1, at,
            [new(1, text, null, at)], CvClaimHash: claimHash);
        var assessment = new AiCoachAssessment(Guid.NewGuid(), attempt.Id, 1, [new(AssessmentDimension.Specificity, score, "q", "r")], "s", [], "m", at);
        state.AiCoachAssessments[assessment.Id] = assessment;
        attempt = attempt with { Revision = 2, AiAssessmentId = assessment.Id };
        state.CoachingAttempts[attempt.Id] = attempt; return attempt;
    }

    [Fact]
    public void A_career_answer_is_scored_like_a_voice_answer_and_the_debrief_counts_nowhere()
    {
        Answer("recruiter", "intro", 3);
        Answer("scenario-recruiter-turn-2", "why now", 1);
        Answer("interview-debrief", "what I remember", 4);
        var screening = ForgeSkillScores.ScoreCoaching(Skill("career.screening"), state);
        Assert.Equal(2, screening.Accuracy); Assert.Equal(ForgeSkillScores.AiAssessed, screening.AccuracyProvenance);
        Assert.Equal(2, screening.EligibleAttempts); Assert.Null(screening.Independence); Assert.Null(screening.Retention);
        Assert.Equal(ForgeSkills.CoachingAttempts, screening.EvidenceType);
        var all = ForgeSkills.All.Where(s => s.EvidenceType == ForgeSkills.CoachingAttempts).Sum(s => ForgeSkillScores.ScoreCoaching(s, state).EligibleAttempts);
        Assert.Equal(2, all);   // the debrief answer is in no skill
    }

    [Fact]
    public void A_story_bound_answer_stops_counting_when_its_story_changes()
    {
        var story = new Story(Guid.NewGuid(), new("Real story", "Project", "Service"), 1, Now, Now);
        state.Stories[story.Id] = story;
        Answer("story-60", "the decision", 4, story.Id);
        Assert.Equal(4, ForgeSkillScores.ScoreCoaching(Skill("career.stories"), state).Accuracy);
        state.Stories[story.Id] = story with { Version = 2 };
        var s = ForgeSkillScores.ScoreCoaching(Skill("career.stories"), state);
        Assert.Equal(0, s.EligibleAttempts); Assert.Null(s.Accuracy); Assert.Equal(ForgeSkillScores.NotStarted, s.Confidence);
    }

    [Fact]
    public void A_cv_defence_answer_purged_by_claim_retirement_counts_nowhere()
    {
        var story = new Story(Guid.NewGuid(), new("Real story", "Project", "Service", CvClaims: ["Cut payment retries by half"]), 1, Now, Now);
        state.Stories[story.Id] = story;
        var answer = Answer("cv-defence", "my part", 3, story.Id, 0, CvClaims.Hash("Cut payment retries by half"));
        Assert.Equal(1, ForgeSkillScores.ScoreCoaching(Skill("career.cv-defence"), state).EligibleAttempts);
        state.Stories[story.Id] = story with { Content = story.Content with { CvClaims = [] } };   // the claim is removed
        CvClaims.Retire(state, story.Id, Now);
        Assert.NotNull(state.CoachingAttempts[answer.Id].DeletedAt);
        var s = ForgeSkillScores.ScoreCoaching(Skill("career.cv-defence"), state);
        Assert.Equal(0, s.EligibleAttempts); Assert.Null(s.Accuracy);
    }

    [Fact]
    public void Fluency_on_a_technical_exercise_uses_the_technical_guide()
    {
        var attempt = Answer("code-review", Words(90), 3);
        var turn = new VoiceTurn(Guid.NewGuid(), attempt.SessionId, ChatRoles.User, Words(90), 40, Now.AddMinutes(++minute));   // 135 wpm
        state.VoiceTurns[turn.Id] = turn;
        var record = new VoiceCoaching(Guid.NewGuid(), attempt.SessionId, "code-review", null, null, null, Guid.NewGuid(), Now, "Completed", turn.Id, attempt.Id);
        state.VoiceCoachings[record.Id] = record;
        var s = ForgeSkillScores.ScoreCoaching(Skill("career.technical-depth"), state);
        // Technical guide 120–150: within. (The recruiter guide, 140–170, would call it slower.)
        Assert.Equal(1, s.Fluency); Assert.Equal(1, s.FluencyTurns); Assert.Equal(PaceTargets.Version, s.FluencyGuideVersion);
        Assert.Equal(PaceTargets.Technical, PaceTargets.ForCoaching(record));
    }
}
