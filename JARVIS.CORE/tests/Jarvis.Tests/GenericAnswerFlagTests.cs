using Jarvis.Orchestrator.Coaching;

namespace Jarvis.Tests;

/// <summary>ADR 0069: the free, deterministic process-only flag and its push questions.</summary>
public sealed class GenericAnswerFlagTests
{
    private static Jarvis.Contracts.TextObservation? Flag(Jarvis.Contracts.CoachingAnalysis a) => a.Observations.SingleOrDefault(o => o.Code == "process-only");

    [Fact]
    public void The_requirement_example_is_flagged_with_its_five_steps_and_three_questions()
    {
        var a = TextCoach.Analyse("I gathered requirements, coded it, tested it, worked with QA and deployed it.", null);
        var flag = Assert.IsType<Jarvis.Contracts.TextObservation>(Flag(a));
        Assert.Equal(["gathered requirements", "coded", "tested", "worked with QA", "deployed"], flag.Evidence);
        Assert.Equal([TextCoach.FeatureQuestion, TextCoach.DecisionQuestion, TextCoach.ChangeQuestion], a.NextDrills.Take(3));
        Assert.Equal(TextCoach.RuleVersion, a.RuleVersion); Assert.Equal("text-coach-v2", a.RuleVersion);
    }

    [Theory]
    [InlineData("I gathered requirements and tested it.")]                                                     // two steps
    [InlineData("I gathered requirements, coded it, tested it and deployed it in 3 weeks.")]                    // a number
    [InlineData("I gathered requirements, coded it, tested it and deployed it because the old job timed out.")] // a decision word
    [InlineData("I gathered requirements, coded it, tested it and deployed it, which reduced errors.")]         // an outcome word
    [InlineData("I gathered requirements, coded it, tested it and deployed it for our users.")]                 // a problem word
    [InlineData("It was untested and redesigned, then rebuilt and redeployed.")]                                // word-bounded: no steps
    public void Specific_or_short_answers_are_not_flagged(string text) => Assert.Null(Flag(TextCoach.Analyse(text, null)));

    [Theory]
    [InlineData("We gathered requirements over two weeks, coded it, tested it and handed it over to QA, then deployed it.")]
    [InlineData("Basically we designed it, built it, reviewed it and shipped it, and sort of documented it.")]
    public void Generic_answers_with_over_or_option_like_words_are_still_flagged(string text) => Assert.NotNull(Flag(TextCoach.Analyse(text, null)));

    [Fact]
    public void With_ownership_and_filler_observations_every_push_question_leads_and_none_is_dropped()
    {
        var a = TextCoach.Analyse("Basically we gathered requirements, we designed it, we built it, we tested it and we deployed it.", null);
        Assert.NotNull(Flag(a));
        Assert.Contains(a.Observations, o => o.Code == "ownership-language");
        Assert.Contains(a.Observations, o => o.Code == "filler-candidates");
        Assert.Equal([TextCoach.FeatureQuestion, TextCoach.DecisionQuestion, TextCoach.ChangeQuestion, TextCoach.OwnedQuestion], a.NextDrills.Take(4));
        Assert.True(a.NextDrills.Count <= 5);
    }

    [Fact]
    public void Answers_without_the_flag_keep_their_previous_next_list()
    {
        var a = TextCoach.Analyse("We chose a queue because retries were failing for users.", null);
        Assert.Null(Flag(a));
        Assert.True(a.NextDrills.Count <= 4);
        Assert.DoesNotContain(TextCoach.FeatureQuestion, a.NextDrills);
    }
}
