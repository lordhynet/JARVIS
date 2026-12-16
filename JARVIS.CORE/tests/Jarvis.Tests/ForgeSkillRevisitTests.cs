using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

/// <summary>
/// ADR 0082: questions to revisit on a TECH skill are the per-question latest eligible, unassisted, assessed answers below 3 of 4,
/// the same values that make up the skill's accuracy. Authored titles only, at most three, lowest score then oldest first.
/// </summary>
public sealed class ForgeSkillRevisitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string AnswerText = "SECRET_OWNER_ANSWER_TEXT";
    private static Guid Question(int n) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}");
    private static readonly ForgeSkill Skill = new("tech.a", "forge.tech", 1, "A", [], ForgeSkills.RubricVersion,
        ForgeSkills.TrainingAttempts, [new(Question(1), 1), new(Question(17), 1), new(Question(50), 1), new(Question(2), 1)]);

    private static long sequence;
    private static TrainingAttempt Attempt(int question, double? score, string source = "self", bool assisted = false, bool skipped = false,
        bool deleted = false, bool practice = false, bool lab = false, bool corrected = false, int minutes = 0)
    {
        var id = Guid.NewGuid(); var assessmentId = Guid.NewGuid();
        var answers = new List<TrainingAnswerVersion> { new(1, AnswerText, "owner", Now.AddMinutes(minutes)) };
        if (corrected) answers.Add(new(2, AnswerText + " corrected", "owner", Now.AddMinutes(minutes + 1)));
        var assessments = score is null ? Array.Empty<TrainingAssessment>()
            : [new TrainingAssessment(assessmentId, 1, 1, source, "self-rubric-v1", [], score, "UTC", Now.AddMinutes(minutes))];
        return new(id, Guid.NewGuid(), Question(question), 1, TrainingMode.RapidDrill, Interlocked.Increment(ref sequence), answers.Count,
            skipped, Now.AddMinutes(minutes), answers, assessments, score is null ? null : assessmentId, deleted ? Now : null,
            Practice: practice ? new PracticeTurnRecord("language", "fr-FR", "k", 1, "c", "p", "ok", Guid.NewGuid()) : null,
            Assisted: assisted ? true : null,
            Lab: lab ? new LabAttemptPayload("capacity", "v1", "r1", "p", []) : null);
    }

    private static IReadOnlyList<ForgeSkillRevisit> Revisit(params TrainingAttempt[] attempts) =>
        ForgeSkillScores.Build([Skill], attempts, new Dictionary<Guid, LearningItem>(), Now).Skills.Single().Revisit;

    [Theory]
    [InlineData(0, true)] [InlineData(1, true)] [InlineData(2, true)] [InlineData(2.5, true)] [InlineData(3, false)] [InlineData(4, false)]
    public void A_question_is_listed_only_below_the_strong_score(double score, bool listed)
    {
        var revisit = Revisit(Attempt(1, score, minutes: 1));
        Assert.Equal(listed, revisit.Count == 1);
        if (listed)
        {
            var r = Assert.Single(revisit);
            Assert.Equal((Question(1), 1, QuestionBank.All[0].Title, score, ForgeSkillScores.SelfRated, Now.AddMinutes(1)),
                (r.QuestionId, r.QuestionVersion, r.Title, r.Score, r.Provenance, r.AnsweredAt));
        }
    }

    [Fact]
    public void The_latest_unassisted_assessed_answer_decides()
    {
        Assert.Empty(Revisit(Attempt(1, 1), Attempt(1, 4, minutes: 5)));                  // a newer strong answer clears it
        Assert.Single(Revisit(Attempt(1, 4), Attempt(1, 1, minutes: 5)));                 // a newer weak answer lists it
        Assert.Empty(Revisit(Attempt(1, 4), Attempt(1, 0, assisted: true, minutes: 5)));  // an assisted answer never adds one
        Assert.Single(Revisit(Attempt(1, 1), Attempt(1, 4, assisted: true, minutes: 5))); // ...or removes one
        // Correcting the latest assessed answer leaves it unassessed: the previous assessed attempt decides, or nothing.
        Assert.Equal(1, Assert.Single(Revisit(Attempt(1, 1), Attempt(1, 4, corrected: true, minutes: 5))).Score);
        Assert.Empty(Revisit(Attempt(1, 1, corrected: true)));
    }

    [Fact]
    public void Excluded_attempts_and_other_versions_never_produce_an_entry() =>
        Assert.Empty(Revisit(Attempt(1, 0, skipped: true), Attempt(1, 0, deleted: true), Attempt(1, 0, practice: true),
            Attempt(1, 0, lab: true), Attempt(1, 0) with { QuestionVersion = 2 }, Attempt(99, 0), Attempt(1, 0) with { QuestionId = Guid.NewGuid() }));

    [Fact]
    public void Lowest_score_first_then_older_then_skill_position_and_at_most_three()
    {
        var revisit = Revisit(Attempt(1, 2, minutes: 1), Attempt(17, 1, minutes: 9), Attempt(50, 1, minutes: 3), Attempt(2, 2, minutes: 1));
        // 50 and 17 tie on 1: older first. 1 and 2 tie on 2 and time: skill position (1 before 2), and the bound drops question 2.
        Assert.Equal(new[] { Question(50), Question(17), Question(1) }, revisit.Select(r => r.QuestionId));
    }

    [Fact]
    public void Provenance_is_per_assessment_and_never_guessed()
    {
        var legacy = Attempt(50, 1, minutes: 2);
        legacy = legacy with { Assessments = [legacy.Assessments[0] with { Source = null! }] };
        var revisit = Revisit(Attempt(1, 1, source: "ai:openai"), Attempt(17, 1, minutes: 1), legacy);
        Assert.Equal(new[] { ForgeSkillScores.AiAssessed, ForgeSkillScores.SelfRated, "other" }, revisit.Select(r => r.Provenance));
    }

    [Fact]
    public async Task The_route_model_carries_titles_but_no_answer_text_and_skips_private_sessions_and_coaching_skills()
    {
        var state = new Jarvis.Orchestrator.Runtime.RuntimeState();
        var open = Attempt(1, 1); var hidden = Attempt(17, 0);
        var debrief = new VoiceCoaching(Guid.NewGuid(), hidden.SessionId, "interview-debrief", null, null, null, Guid.Empty, Now, InterviewRecordId: Guid.NewGuid());
        state.VoiceCoachings[debrief.Id] = debrief; state.TrainingAttempts[open.Id] = open; state.TrainingAttempts[hidden.Id] = hidden;
        var map = await new ForgeSkillService(new ForgeTodayReviewTests.AvailabilityFixture(true), new StateReader(state)).BuildAsync(Now);
        var async = map!.Skills.Single(x => x.Key == "tech.async");
        Assert.Equal(Question(1), Assert.Single(async.Revisit).QuestionId);              // the private-session 0 is never listed
        Assert.All(map.Skills.Where(s => s.EvidenceType == ForgeSkills.CoachingAttempts), s => Assert.Empty(s.Revisit));
        var json = JsonSerializer.Serialize(map, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"revisit\":[{\"questionId\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain(AnswerText, json, StringComparison.Ordinal);
        Assert.DoesNotContain(QuestionBank.All[0].Reference, json, StringComparison.Ordinal);
    }

    private sealed class StateReader(Jarvis.Orchestrator.Runtime.RuntimeState state) : Jarvis.Orchestrator.Runtime.IRuntimeReader
    {
        public Task<T> ReadAsync<T>(Func<Jarvis.Orchestrator.Runtime.RuntimeState, T> read, CancellationToken ct = default) => Task.FromResult(read(state));
    }
}
