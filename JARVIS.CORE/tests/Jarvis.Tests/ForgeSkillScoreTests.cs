using System.Net;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

/// <summary>ADR 0064 slice 2: the skill score read model's pinned definitions and the route boundary.</summary>
public sealed class ForgeSkillScoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static Guid Question(int n) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}");
    private static readonly ForgeSkill Skill = new("tech.a", "forge.tech", 1, "A", [], ForgeSkills.RubricVersion,
        ForgeSkills.TrainingAttempts, [new(Question(1), 1), new(Question(17), 1)]);
    private static readonly ForgeSkill Next = new("tech.b", "forge.tech", 1, "B", ["tech.a"], ForgeSkills.RubricVersion,
        ForgeSkills.TrainingAttempts, [new(Question(50), 1)]);

    private static long sequence;
    private static TrainingAttempt Attempt(int question, double? score = null, string source = "self", bool assisted = false,
        bool skipped = false, bool deleted = false, bool practice = false, bool lab = false, bool corrected = false, int minutes = 0)
    {
        var id = Guid.NewGuid(); var assessmentId = Guid.NewGuid();
        var answers = new List<TrainingAnswerVersion> { new(1, "answer", "owner", Now.AddMinutes(minutes)) };
        if (corrected) answers.Add(new(2, "corrected", "owner", Now.AddMinutes(minutes + 1)));
        var assessments = score is null ? Array.Empty<TrainingAssessment>()
            : [new TrainingAssessment(assessmentId, 1, 1, source, "self-rubric-v1", [], score, "UTC", Now.AddMinutes(minutes))];
        return new(id, Guid.NewGuid(), Question(question), 1, TrainingMode.RapidDrill, Interlocked.Increment(ref sequence), answers.Count,
            skipped, Now.AddMinutes(minutes), answers, assessments, score is null ? null : assessmentId, deleted ? Now : null,
            Practice: practice ? new PracticeTurnRecord("language", "fr-FR", "k", 1, "c", "p", "ok", Guid.NewGuid()) : null,
            Assisted: assisted ? true : null,
            Lab: lab ? new LabAttemptPayload("capacity", "v1", "r1", "p", []) : null);
    }

    private static ForgeSkillScore Score(IEnumerable<TrainingAttempt> attempts, params LearningItem[] cards) =>
        ForgeSkillScores.Build([Skill], attempts.ToArray(), cards.ToDictionary(c => c.Id), Now).Skills.Single();

    [Fact]
    public void No_evidence_is_not_started_with_null_scores()
    {
        var s = Score([]);
        Assert.Equal(ForgeSkillScores.NotStarted, s.Confidence);
        Assert.Null(s.Accuracy); Assert.Null(s.AccuracyProvenance); Assert.Null(s.Independence);
        Assert.Null(s.Retention); Assert.Null(s.MeanStrongStreak); Assert.Null(s.Fluency);
        Assert.Equal(0, s.EligibleAttempts);
    }

    [Fact]
    public void Excluded_attempts_never_count()
    {
        var s = Score([Attempt(1, 4, skipped: true), Attempt(1, 4, deleted: true), Attempt(1, 4, practice: true), Attempt(1, 4, lab: true),
            Attempt(99, 4)]);   // 99 is in another skill
        Assert.Equal(ForgeSkillScores.NotStarted, s.Confidence);
        Assert.Equal(0, s.EligibleAttempts); Assert.Null(s.Accuracy);
    }

    [Fact]
    public void Assisted_attempts_count_only_against_independence()
    {
        var s = Score([Attempt(1, 2), Attempt(1, 4, assisted: true, minutes: 5)]);
        Assert.Equal(2, s.EligibleAttempts); Assert.Equal(1, s.AssessedAttempts);
        Assert.Equal(2, s.Accuracy);   // the later assisted 4 is ignored
        Assert.Equal(0.5, s.Independence);
        Assert.Equal(ForgeSkillScores.Low, s.Confidence);
    }

    [Fact]
    public void A_corrected_unassessed_answer_counts_for_independence_only()
    {
        var s = Score([Attempt(1, 4, corrected: true)]);
        Assert.Equal(1, s.EligibleAttempts); Assert.Equal(0, s.AssessedAttempts);
        Assert.Null(s.Accuracy); Assert.Equal(1, s.Independence);
        Assert.Equal(ForgeSkillScores.None, s.Confidence);
    }

    [Fact]
    public void Accuracy_uses_the_latest_assessed_attempt_per_question_and_its_provenance()
    {
        var s = Score([Attempt(1, 1, minutes: 0), Attempt(1, 3, minutes: 10), Attempt(17, 4, source: "self")]);
        Assert.Equal(3.5, s.Accuracy); Assert.Equal(ForgeSkillScores.SelfRated, s.AccuracyProvenance);
        Assert.Equal(ForgeSkillScores.AiAssessed, Score([Attempt(1, 3, source: "ai:openai")]).AccuracyProvenance);
        Assert.Equal(ForgeSkillScores.Mixed, Score([Attempt(1, 3, source: "ai:openai"), Attempt(17, 3)]).AccuracyProvenance);
    }

    [Theory]
    [InlineData(0, "none")] [InlineData(1, "low")] [InlineData(2, "low")] [InlineData(3, "medium")]
    [InlineData(9, "medium")] [InlineData(10, "high")]
    public void Confidence_bands(int assessed, string band) => Assert.Equal(band, ForgeSkillScores.ConfidenceBand(assessed));

    [Fact]
    public void Retention_reads_general_cards_only()
    {
        LearningItem Card(int q, DateTimeOffset due, int streak, bool privateCard = false) => new(Question(q), LearningDomain.CSharpDotNet,
            "p", "a", 1, 5, due, Now, StrongStreak: streak, InterviewRecordId: privateCard ? Guid.NewGuid() : null);
        var s = Score([], Card(1, Now.AddDays(1), 2), Card(17, Now.AddDays(-1), 0));
        Assert.Equal(0.5, s.Retention); Assert.Equal(1, s.MeanStrongStreak);
        Assert.Null(Score([], Card(1, Now.AddDays(1), 2, privateCard: true)).Retention);
    }

    [Fact]
    public void Readiness_needs_medium_confidence_and_strong_accuracy_on_every_prerequisite()
    {
        ForgeSkillScore NextFor(IEnumerable<TrainingAttempt> attempts) =>
            ForgeSkillScores.Build([Skill, Next], attempts.ToArray(), new Dictionary<Guid, LearningItem>(), Now).Skills.Single(x => x.Key == "tech.b");
        Assert.Equal(ForgeSkillScores.Ready, ForgeSkillScores.Build([Skill], [], new Dictionary<Guid, LearningItem>(), Now).Skills[0].Readiness);
        Assert.Equal(ForgeSkillScores.Ahead, NextFor([Attempt(1, 4), Attempt(1, 4, minutes: 1)]).Readiness);       // low confidence
        Assert.Equal(ForgeSkillScores.Ready, NextFor([Attempt(1, 3), Attempt(1, 3, minutes: 1), Attempt(17, 3)]).Readiness);
        Assert.Equal(ForgeSkillScores.Ahead, NextFor([Attempt(1, 3), Attempt(1, 3, minutes: 1), Attempt(17, 2)]).Readiness);   // 2.5 < 3
    }

    [Fact]
    public async Task The_service_excludes_attempts_from_a_private_interview_session()
    {
        var state = new Jarvis.Orchestrator.Runtime.RuntimeState();
        var open = Attempt(1, 4); var hidden = Attempt(17, 0);
        var debrief = new VoiceCoaching(Guid.NewGuid(), hidden.SessionId, "interview-debrief", null, null, null, Guid.Empty, Now, InterviewRecordId: Guid.NewGuid());
        state.VoiceCoachings[debrief.Id] = debrief; state.TrainingAttempts[open.Id] = open; state.TrainingAttempts[hidden.Id] = hidden;
        var map = await new ForgeSkillService(new ForgeTodayReviewTests.AvailabilityFixture(true), new StateReader(state)).BuildAsync(Now);
        var async = map!.Skills.Single(x => x.Key == "tech.async");
        Assert.Equal(1, async.EligibleAttempts); Assert.Equal(4, async.Accuracy);
        // ADR 0079: one map holds every catalogued skill; VOICE skills are scored from coaching records (none here).
        Assert.Equal(ForgeSkills.All.Select(s => s.Key), map.Skills.Select(s => s.Key));
        Assert.All(map.Skills.Where(s => s.DivisionKey == "forge.voice"), s =>
        { Assert.Equal(ForgeSkills.CoachingAttempts, s.EvidenceType); Assert.Equal(ForgeSkillScores.NotStarted, s.Confidence); });
        Assert.Equal(ForgeSkills.TrainingAttempts, async.EvidenceType);
        Assert.Null(async.Fluency); Assert.Equal(0, async.FluencyTurns); Assert.Null(async.FluencyGuideVersion);
        Assert.Null(await new ForgeSkillService(new ForgeTodayReviewTests.AvailabilityFixture(false), new StateReader(state)).BuildAsync(Now));
    }

    // FSS-M1: cards come from the id port; touching the learning store inside the snapshot read fails.
    [Fact]
    public async Task The_service_reads_cards_through_the_id_port_without_hydrating_learning()
    {
        var state = new Jarvis.Orchestrator.Runtime.RuntimeState();
        var card = new LearningItem(Question(1), LearningDomain.CSharpDotNet, "p", "a", 1, 5, Now.AddDays(1), Now, StrongStreak: 2);
        state.DeferLearningProperties(() => throw new InvalidOperationException("learning hydrated"));
        var reader = new PortReader(state, [card]);
        var map = await new ForgeSkillService(new ForgeTodayReviewTests.AvailabilityFixture(true), reader).BuildAsync(Now);
        Assert.Equal(1, map!.Skills.Single(x => x.Key == "tech.async").Retention);
        Assert.Equal(QuestionBank.All.Count, reader.RequestedIds);
        Assert.False(state.AreLearningPropertiesLoaded);
    }

    [Fact]
    public void Version_boundary_and_legacy_source_rules()
    {
        Assert.Equal(0, Score([Attempt(1, 4) with { QuestionVersion = 2 }]).EligibleAttempts);   // another version of the question
        LearningItem DueNow() => new(Question(1), LearningDomain.CSharpDotNet, "p", "a", 1, 5, Now, Now);
        Assert.Equal(0, Score([], DueNow()).Retention);                                          // due exactly now counts as due
        var legacy = Attempt(1, 3); legacy = legacy with { Assessments = [legacy.Assessments[0] with { Source = null! }] };
        Assert.Equal(ForgeSkillScores.Mixed, Score([legacy]).AccuracyProvenance);
    }

    private sealed class PortReader(Jarvis.Orchestrator.Runtime.RuntimeState state, LearningItem[] cards) : Jarvis.Orchestrator.Runtime.IRuntimeReader
    {
        public int RequestedIds { get; private set; }
        public Task<T> ReadAsync<T>(Func<Jarvis.Orchestrator.Runtime.RuntimeState, T> read, CancellationToken ct = default) => Task.FromResult(read(state));
        public Task<IReadOnlyList<LearningItem>> ReadLearningItemsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
        { RequestedIds = ids.Count; return Task.FromResult<IReadOnlyList<LearningItem>>(cards.Where(c => ids.Contains(c.Id)).ToArray()); }
    }

    private sealed class StateReader(Jarvis.Orchestrator.Runtime.RuntimeState state) : Jarvis.Orchestrator.Runtime.IRuntimeReader
    {
        public Task<T> ReadAsync<T>(Func<Jarvis.Orchestrator.Runtime.RuntimeState, T> read, CancellationToken ct = default) => Task.FromResult(read(state));
    }

    [Fact]
    public void Generated_questions_are_never_eligible() =>
        Assert.False(ForgeSkillScores.Eligible(Attempt(1, 4) with { QuestionId = Guid.NewGuid() }));

    [Fact]
    public async Task Skills_route_requires_the_owner_then_returns_the_catalogue()
    {
        using var host = new ForgeApiFactory(); using var anonymous = host.CreateClient(); using var owner = host.Owner();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/forge/skills")).StatusCode);
        var response = await owner.GetAsync("/api/forge/skills");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains("tech.system-design-scale", json);
        // ADR 0079 §5: VOICE skills in the same map, and the three additive fields on every skill.
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var skills = document.RootElement.GetProperty("skills").EnumerateArray().ToArray();
        var tech = skills.Single(s => s.GetProperty("key").GetString() == "tech.async");
        Assert.Equal("training-attempts", tech.GetProperty("evidenceType").GetString());
        Assert.Equal(0, tech.GetProperty("fluencyTurns").GetInt32());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, tech.GetProperty("fluencyGuideVersion").ValueKind);
        var voice = skills.Single(s => s.GetProperty("key").GetString() == "voice.structure");
        Assert.Equal("coaching-attempts", voice.GetProperty("evidenceType").GetString());
        Assert.Equal("forge.voice", voice.GetProperty("divisionKey").GetString());
        // ADR 0080: CAREER skills in the same map, scored as coaching-attempts skills.
        var career = skills.Single(s => s.GetProperty("key").GetString() == "career.pressure");
        Assert.Equal("coaching-attempts", career.GetProperty("evidenceType").GetString());
        Assert.Equal("forge.career", career.GetProperty("divisionKey").GetString());
    }

    [Fact]
    public async Task Skills_route_is_404_when_Forge_is_off()
    {
        using var host = new ForgeApiFactory(enabled: false); using var anonymous = host.CreateClient(); using var owner = host.Owner();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/forge/skills")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/api/forge/skills")).StatusCode);
    }
}
