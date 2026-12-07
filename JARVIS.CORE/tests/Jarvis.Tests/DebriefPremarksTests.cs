using Jarvis.Orchestrator.Coaching;

namespace Jarvis.Tests;

// ADR 0056 slice 2 (pre-marks): deterministic suggestions on a remembered answer, built on the existing text heuristics.
public sealed class DebriefPremarksTests
{
    [Fact]
    public void A_specific_owned_answer_with_a_story_is_not_suggested_weak()
    {
        var p = DebriefPremarks.For("I moved our settlement queue to RabbitMQ and cut p99 latency from 900 ms to 120 ms.", linkedStories: 1);
        Assert.False(p.SuggestWeak);
        Assert.Empty(p.Reasons);
        Assert.Equal(TextCoach.RuleVersion, p.Analysis.RuleVersion);   // ADR 0069: text-coach-v2
    }

    [Fact]
    public void Each_missing_element_is_its_own_reason()
    {
        Assert.Equal([DebriefPremarks.NoOwnership], DebriefPremarks.For("We moved the queue to RabbitMQ.", 1).Reasons);
        Assert.Equal([DebriefPremarks.NoDetail], DebriefPremarks.For("I improved the system a lot and made it better.", 1).Reasons);
        Assert.Equal([DebriefPremarks.NoStory], DebriefPremarks.For("I added an API for refunds.", 0).Reasons);
        Assert.Equal([DebriefPremarks.NoOwnership, DebriefPremarks.NoDetail, DebriefPremarks.NoStory],
            DebriefPremarks.For("We worked hard on it as a team.", 0).Reasons);
    }

    [Theory]
    [InlineData("I set the timeout to 30 seconds.")]
    [InlineData("I wrote the SQS consumer.")]
    [InlineData("I tuned PostgreSQL vacuum settings.")]
    public void Numbers_acronyms_and_named_systems_count_as_specific_detail(string answer) =>
        Assert.DoesNotContain(DebriefPremarks.NoDetail, DebriefPremarks.For(answer, 1).Reasons);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void No_answer_is_suggested_weak_for_that_reason_alone(string? answer)
    {
        var p = DebriefPremarks.For(answer, 3);
        Assert.True(p.SuggestWeak);
        Assert.Equal([DebriefPremarks.NoAnswer], p.Reasons);
    }

    [Fact]
    public void An_ordinary_sentence_start_is_not_mistaken_for_a_named_system() =>
        Assert.Contains(DebriefPremarks.NoDetail, DebriefPremarks.For("I Think it went well overall.", 1).Reasons);
}
