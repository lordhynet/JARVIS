using Jarvis.Contracts;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// Guided scenario breadth 1 and 2: the scenario modes offer every question that has an authored scenario, and nothing else.
public sealed class GuidedScenarioCoverageTests
{
    private static int Number(TrainingQuestion question) => int.Parse(question.Id.ToString("D")[24..], System.Globalization.CultureInfo.InvariantCulture);
    private static int[] Supported(TrainingMode mode) => QuestionBank.All.Where(q => DrillCatalog.Supports(mode, q)).Select(Number).Order().ToArray();

    [Fact]
    public void Each_scenario_mode_offers_exactly_its_authored_questions()
    {
        Assert.Equal([13, 14, 29, 30, 45, 61, 62, 78, 79, 94, 95, 113, 114], Supported(TrainingMode.ArchitectureChallenge));
        Assert.Equal([3, 4, 8, 11, 14, 19, 20, 35, 36, 43, 51, 52, 59, 69, 70, 86, 93, 99], Supported(TrainingMode.FailureInjection));
        Assert.Equal([9, 10, 18, 25, 57, 58, 71, 75, 85, 109, 110], Supported(TrainingMode.ProductionIncident));
        Assert.Equal([1, 2, 5, 7, 17, 33, 34, 37, 40, 49, 50, 66, 67, 82, 83, 89], Supported(TrainingMode.CodeReview));
    }

    [Fact]
    public void Architecture_challenges_stay_within_system_design()
    {
        Assert.All(QuestionBank.All.Where(q => DrillCatalog.Supports(TrainingMode.ArchitectureChallenge, q)), q => Assert.Equal(LearningDomain.SystemDesign, q.Domain));
    }

    public static TheoryData<TrainingMode, int> Scenarios()
    {
        var data = new TheoryData<TrainingMode, int>();
        foreach (var mode in new[] { TrainingMode.ArchitectureChallenge, TrainingMode.FailureInjection, TrainingMode.ProductionIncident, TrainingMode.CodeReview })
            foreach (var n in Supported(mode)) data.Add(mode, n);
        return data;
    }

    [Theory, MemberData(nameof(Scenarios))]
    public void Every_authored_scenario_builds_its_full_shape(TrainingMode mode, int number)
    {
        var q = QuestionBank.All.Single(x => Number(x) == number);
        var steps = DrillCatalog.Build(mode, [q]);
        Assert.Equal(mode is TrainingMode.FailureInjection or TrainingMode.CodeReview ? 2 : 3, steps.Count);
        Assert.All(steps, s => { Assert.Equal(q.Id, s.QuestionId); Assert.Equal(q.Version, s.QuestionVersion); Assert.Equal(q.Reference, s.Reference); });
        switch (mode)
        {
            case TrainingMode.FailureInjection: Assert.StartsWith("Fictional failure exercise: ", steps[1].Prompt); break;
            case TrainingMode.ProductionIncident: Assert.All(steps, s => Assert.StartsWith("Fictional incident: ", s.Prompt)); break;
            case TrainingMode.CodeReview: Assert.All(steps, s => { Assert.False(string.IsNullOrWhiteSpace(s.CodeSnippet)); Assert.Equal(steps[0].CodeSnippet, s.CodeSnippet); }); break;
        }
    }

    [Fact]
    public void Authored_scenarios_are_distinct_per_question()
    {
        string Injected(TrainingQuestion q, TrainingMode mode) => mode switch
        {
            TrainingMode.FailureInjection => DrillCatalog.Build(mode, [q])[1].Prompt.Split('\n')[0],
            TrainingMode.ProductionIncident => DrillCatalog.Build(mode, [q])[0].Prompt.Split('\n')[0],
            _ => DrillCatalog.Build(mode, [q])[0].CodeSnippet!
        };
        foreach (var mode in new[] { TrainingMode.FailureInjection, TrainingMode.ProductionIncident, TrainingMode.CodeReview })
        {
            var texts = QuestionBank.All.Where(q => DrillCatalog.Supports(mode, q)).Select(q => Injected(q, mode)).ToList();
            Assert.Equal(texts.Count, texts.Distinct().Count());
        }
    }

    [Fact]
    public void Existing_scenarios_keep_their_wording()
    {
        var q3 = QuestionBank.All.Single(x => Number(x) == 3);
        Assert.StartsWith("Fictional failure exercise: The consumer dies immediately after its database commit but before acknowledgement.", DrillCatalog.Build(TrainingMode.FailureInjection, [q3])[1].Prompt);
        var q9 = QuestionBank.All.Single(x => Number(x) == 9);
        Assert.StartsWith("Fictional incident: old application instances report a missing-column error during a mixed-version schema rollout.", DrillCatalog.Build(TrainingMode.ProductionIncident, [q9])[0].Prompt);
        var q7 = QuestionBank.All.Single(x => Number(x) == 7);
        Assert.StartsWith("[Authorize]\n[HttpGet(\"orders/{id}\")]", DrillCatalog.Build(TrainingMode.CodeReview, [q7])[0].CodeSnippet);
    }
}
