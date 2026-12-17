using System.Net;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0088 slice 1: the concept graph's links, evidence, privacy and route boundary.</summary>
public sealed class ForgeConceptTests
{
    private const string Route = "/api/forge/concepts", Transactions = "tech.transactions", Sql = "tech.sql-performance",
        DataOperations = "tech.data-operations", Algorithms = "tech.algorithms", Structures = "tech.data-structures";
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly LabExercise Sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three");
    private static readonly LabExercise Order = LabExercises.All.Single(x => x.Key == "order-lines-model");
    private readonly RuntimeState state = new();
    private long sequence;

    private static Guid Question(int n) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}");
    private TrainingAttempt Save(TrainingAttempt attempt) { state.TrainingAttempts[attempt.Id] = attempt; return attempt; }
    private TrainingAttempt Answer(int question, double score)
    {
        var assessment = Guid.NewGuid(); var at = Now.AddMinutes(++sequence);
        return Save(new(Guid.NewGuid(), Guid.NewGuid(), Question(question), 1, TrainingMode.RapidDrill, sequence, 1, false, at,
            [new(1, "PRIVATE_ANSWER_TEXT", "owner", at)], [new(assessment, 1, 1, "self", "self-rubric-v1", [], score, "UTC", at)], assessment));
    }
    private TrainingAttempt Lab(LabExercise exercise, LabPrediction prediction) => Save(new(Guid.NewGuid(), Guid.NewGuid(), exercise.Id, exercise.Version,
        TrainingMode.RapidDrill, ++sequence, 1, false, Now.AddMinutes(sequence), [], [], Lab: LabExercises.Grade(exercise, prediction)));
    private ForgeConceptGraph Graph() => ForgeConcepts.Build(state, Now.AddDays(1));
    private ForgeConceptSkill Skill(string key) => Graph().Skills.Single(s => s.Key == key);

    [Fact]
    public void Every_link_resolves_and_the_prerequisites_have_no_cycle()
    {
        var graph = Graph(); var skills = graph.Skills.ToDictionary(s => s.Key);
        Assert.Equal(ForgeSkills.All.Where(s => s.Key.StartsWith("tech.")).Select(s => (s.Key, s.Version)), graph.Skills.Select(s => (s.Key, s.Version)));
        Assert.Equal(LabExplanationCatalog.Build().Select(x => (x.Id, x.Version)), graph.Explanations.Select(x => (x.Id, x.Version)));
        foreach (var s in graph.Skills)
        {
            Assert.All(s.Needs, n => Assert.Contains(n, skills.Keys));
            Assert.Equal(graph.Explanations.Where(x => x.HelpsWith.Contains(s.Key)).Select(x => x.Id), s.Explanations);
            Assert.Equal(graph.Exercises.Where(e => e.Practises == s.Key).Select(e => e.Key), s.Exercises);
        }
        Assert.All(graph.Explanations.SelectMany(x => x.HelpsWith), k => Assert.Contains(k, skills.Keys));
        // Removing skills whose needs are all removed must empty the list; a cycle would leave some behind.
        var left = graph.Skills.ToList();
        while (left.RemoveAll(s => !s.Needs.Any(n => left.Any(l => l.Key == n))) > 0) { }
        Assert.Empty(left);
    }

    [Fact]
    public void Every_explanation_helps_with_a_skill_through_an_exact_question_version()
    {
        var graph = Graph();
        Assert.All(graph.Explanations, x => Assert.NotEmpty(x.HelpsWith));
        Assert.Contains("deadlock", graph.Skills.Single(s => s.Key == Transactions).Explanations);
        foreach (var lesson in LabExplanationCatalog.Build())
            foreach (var skill in ForgeSkills.All.Where(s => s.Key.StartsWith("tech.")))
                Assert.Equal(lesson.Practice!.Select(p => (p.QuestionId, p.QuestionVersion)).Intersect(skill.Questions.Select(q => (q.QuestionId, q.QuestionVersion))).Any(),
                    graph.Explanations.Single(x => x.Id == lesson.Id).HelpsWith.Contains(skill.Key));
    }

    [Fact]
    public void Every_current_lab_exercise_version_has_a_decision()
    {
        Assert.Equal(LabExercises.All.Where(e => LabExercises.Current(e.Id) == e).Select(e => (e.Key, e.Version)).Order(), ForgeConcepts.Practises.Keys.Order());
        Assert.All(ForgeConcepts.Practises.Values.OfType<string>(), k => Assert.Contains(ForgeConcepts.Skills, s => s.Key == k));
        Assert.Equal(["order-lines-model"], Graph().Exercises.Where(e => e.Practises is null).Select(e => e.Key));
    }

    [Fact]
    public void A_missed_question_appears_on_its_skill_and_leaves_when_answered_well_or_deleted()
    {
        var miss = Answer(5, 1);
        Assert.Equal((Question(5), 1, 1d), Assert.Single(Skill(Transactions).Revisit.Select(r => (r.QuestionId, r.QuestionVersion, r.Score))));
        Assert.Single(Graph().Skills, s => s.Revisit.Count > 0);
        var good = Answer(5, 4); Assert.Empty(Skill(Transactions).Revisit);
        Save(good with { DeletedAt = Now }); Assert.Single(Skill(Transactions).Revisit);
        Save(miss with { DeletedAt = Now }); Assert.Empty(Skill(Transactions).Revisit);
    }

    [Fact]
    public void A_missed_lab_criterion_appears_on_the_skill_it_practises_and_leaves_when_met_or_deleted()
    {
        var miss = Lab(Sort, new(Result: [1, 2, 3], Comparisons: 3, Swaps: 1));
        Assert.Equal("Swaps", Assert.Single(Assert.Single(Skill(Algorithms).LabMistakes).Open).Criterion);
        Assert.Single(Graph().Skills, s => s.LabMistakes.Count > 0);
        var met = Lab(Sort, LabExercises.Solution(Sort)); Assert.Empty(Skill(Algorithms).LabMistakes);
        Save(met with { DeletedAt = Now }); Assert.Single(Skill(Algorithms).LabMistakes);
        Save(miss with { DeletedAt = Now }); Assert.Empty(Skill(Algorithms).LabMistakes);
    }

    [Fact]
    public void An_exercise_without_a_skill_stays_in_the_graph_and_its_mistakes_reach_no_skill()
    {
        var wrong = Lab(Order, LabExercises.Solution(Order));
        Save(wrong with { Lab = wrong.Lab! with { Criteria = wrong.Lab.Criteria.Select(c => c with { Met = false }).ToArray() } });
        Assert.NotEmpty(LabMistakes.List(state));
        Assert.Contains(Graph().Exercises, e => e.Key == Order.Key);
        Assert.All(Graph().Skills, s => { Assert.Empty(s.LabMistakes); Assert.Empty(s.StartHere); });
    }

    [Fact]
    public void Start_here_names_only_direct_prerequisites_that_also_need_work()
    {
        Answer(22, 1);   // data-operations needs transactions, which needs sql-performance
        Assert.Empty(Skill(DataOperations).StartHere);
        Answer(6, 1);    // two steps back is never named
        Assert.Empty(Skill(DataOperations).StartHere);
        Assert.Empty(Skill(Transactions).StartHere);   // it has nothing to put right itself
        Answer(5, 1);
        Assert.Equal([Transactions], Skill(DataOperations).StartHere);
        Assert.Equal([Sql], Skill(Transactions).StartHere);
        Answer(5, 4);
        Assert.Empty(Skill(DataOperations).StartHere);
    }

    [Fact]
    public void Start_here_counts_a_lab_mistake()
    {
        Answer(15, 1); Assert.Empty(Skill(Algorithms).StartHere);
        Lab(Sort, new(Result: [1, 2, 3], Comparisons: 3, Swaps: 1));
        Assert.Equal([Structures], Skill(Algorithms).StartHere);
    }

    [Fact]
    public void Private_skipped_assisted_and_other_version_answers_add_nothing()
    {
        Answer(22, 1); var start = Answer(5, 1); var sql = Answer(6, 1);
        Assert.Equal([Transactions], Skill(DataOperations).StartHere);
        foreach (var other in new[] { start with { Skipped = true }, start with { Assisted = true }, start with { QuestionVersion = 2 } })
        {
            Save(other); Assert.Empty(Skill(Transactions).Revisit); Assert.Empty(Skill(DataOperations).StartHere);
        }
        Save(start); Assert.Equal([Sql], Skill(Transactions).StartHere);
        // The session becomes a private interview's: its answer leaves the skill, and the suggestion on the skill that needs it.
        var debrief = new VoiceCoaching(Guid.NewGuid(), sql.SessionId, "interview-debrief", null, null, null, Guid.Empty, Now, InterviewRecordId: Guid.NewGuid());
        state.VoiceCoachings[debrief.Id] = debrief;
        Assert.Empty(Skill(Sql).Revisit); Assert.Empty(Skill(Transactions).StartHere); Assert.Single(Skill(Transactions).Revisit);
    }

    // E389-1: a lab attempt in a private interview's session is left out before the mistakes are worked out, for both kinds of interview.
    [Theory, InlineData(true), InlineData(false)]
    public async Task Private_lab_attempts_change_neither_the_mistakes_nor_where_to_start(bool recording)
    {
        LabPrediction wrong = new(Result: [1, 2, 3], Comparisons: 3, Swaps: 1);
        void MakePrivate(TrainingAttempt attempt)
        {
            var practice = new VoiceCoaching(Guid.NewGuid(), attempt.SessionId, "interview-debrief", null, null, null, Guid.Empty, Now,
                SourceRecordingId: recording ? Guid.NewGuid() : null, InterviewRecordId: recording ? null : Guid.NewGuid());
            state.VoiceCoachings[practice.Id] = practice;
        }
        Answer(15, 1); var miss = Lab(Sort, wrong); Assert.Equal([Structures], Skill(Algorithms).StartHere);
        MakePrivate(miss); Assert.Empty(Skill(Algorithms).LabMistakes); Assert.Empty(Skill(Algorithms).StartHere);
        // An ordinary miss with a private miss and a private pass after it: only the ordinary one counts, and it stays open.
        var ordinary = Lab(Sort, wrong); var later = Lab(Sort, wrong); var pass = Lab(Sort, LabExercises.Solution(Sort)); Assert.Empty(Skill(Algorithms).LabMistakes);
        MakePrivate(later); MakePrivate(pass);
        Assert.Equal(new LabOpenMistake("Swaps", 1, ordinary.SubmittedAt, ordinary.Id), Assert.Single(Assert.Single(Skill(Algorithms).LabMistakes).Open));
        Assert.Equal([Structures], Skill(Algorithms).StartHere);

        using var host = new ForgeApiFactory(); using var owner = host.Owner();
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            foreach (var a in state.TrainingAttempts.Values) s.TrainingAttempts[a.Id] = a;
            foreach (var p in state.VoiceCoachings.Values) s.VoiceCoachings[p.Id] = p;
            return true;
        });
        var body = await owner.GetStringAsync(Route); Assert.Contains(ordinary.Id.ToString(), body);
        foreach (var hidden in new[] { miss, later, pass }) Assert.DoesNotContain(hidden.Id.ToString(), body);
    }

    [Fact]
    public async Task The_route_needs_the_owner_refuses_a_lab_phone_hides_an_open_exam_and_returns_no_answer_text()
    {
        using var host = new ForgeApiFactory(); using var owner = host.Owner(); using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        using (var phone = await LabNotesHandoffTests.Granted(host, owner, "concepts-phone"))
        {
            Assert.Equal(HttpStatusCode.OK, (await phone.Client.GetAsync("/api/lab/v1/labs/mistakes")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await phone.Client.GetAsync(Route)).StatusCode);
        }
        var answer = Answer(5, 1); var lab = Lab(Sort, new(Result: [1, 2, 3], Comparisons: 3, Swaps: 1));
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.TrainingAttempts[answer.Id] = answer; s.TrainingAttempts[lab.Id] = lab; return true; });
        var body = await owner.GetStringAsync(Route);
        Assert.Contains("Swaps", body); Assert.Contains(QuestionBank.Get(Question(5)).Title, body);
        Assert.DoesNotContain("PRIVATE_ANSWER_TEXT", body); Assert.DoesNotContain(Sort.Task, body);
        foreach (var field in new[] { "prediction", "solution", "reference", "answer\"", "narration" }) Assert.DoesNotContain(field, body, StringComparison.OrdinalIgnoreCase);

        var session = (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab", "test-device"))).Id;
        await LifeScenarioTests.Post<TrainingDrillView>(owner, "/api/training/drills", new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, Sort.Id, Exam: true));
        Assert.DoesNotContain("Swaps", await owner.GetStringAsync(Route));
    }

    [Fact]
    public async Task The_route_is_404_when_Forge_is_off()
    {
        using var host = new ForgeApiFactory(enabled: false); using var anonymous = host.CreateClient(); using var owner = host.Owner();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(Route)).StatusCode);
    }
}
