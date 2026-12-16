using Jarvis.Contracts;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// The authored practice questions (voice-practice design, content breadth): the bank's shape, and that adding questions never
// changes the identity or position of an earlier one, because attempts and review cards refer to questions by id.
public sealed class QuestionBankTests
{
    private static Guid Id(int number) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{number:000000000000}");

    [Fact]
    public void Every_question_is_complete_and_within_the_practice_bounds()
    {
        Assert.All(QuestionBank.All, q =>
        {
            Assert.Equal(1, q.Version);
            Assert.False(string.IsNullOrWhiteSpace(q.Title)); Assert.True(q.Title.Length <= 60, q.Title);
            Assert.InRange(q.Prompt.Length, 40, GeneratedQuestionUnit.MaximumPrompt);
            Assert.InRange(q.Reference.Length, 80, GeneratedQuestionUnit.MaximumReference);
            Assert.Equal(GeneratedQuestionUnit.MaximumFollowUps, q.FollowUps.Count);
            Assert.All(q.FollowUps, f => { Assert.EndsWith("?", f); Assert.True(f.Length <= GeneratedQuestionUnit.MaximumFollowUp, f); });
            Assert.True(Uri.TryCreate(q.SourceUrl, UriKind.Absolute, out var source) && source.Scheme == Uri.UriSchemeHttps, q.SourceUrl);
            Assert.EndsWith(".", q.Reference);
            // Spoken aloud by the realtime voice: plain text only.
            Assert.DoesNotContain('\n', q.Prompt + q.Reference); Assert.DoesNotContain('`', q.Prompt + q.Reference); Assert.DoesNotContain('*', q.Prompt + q.Reference);
        });
        Assert.Equal(QuestionBank.All.Count, QuestionBank.All.Select(q => q.Id).Distinct().Count());
        Assert.Equal(QuestionBank.All.Count, QuestionBank.All.Select(q => q.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(QuestionBank.All.Count, QuestionBank.All.Select(q => q.Prompt).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Every_practice_topic_has_at_least_twelve_questions()
    {
        var perTopic = QuestionBank.All.GroupBy(q => q.Domain).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new[] { LearningDomain.ApiSecurity, LearningDomain.CSharpDotNet, LearningDomain.Databases, LearningDomain.DistributedSystems,
            LearningDomain.LeetCode, LearningDomain.PaymentsFintech, LearningDomain.ProductionDevOps, LearningDomain.SystemDesign }.Order(), perTopic.Keys.Order());
        Assert.All(perTopic, topic => Assert.True(topic.Value >= 12, $"{topic.Key} has {topic.Value}"));
        // The product catalogue states the bank's real size, so the two can't drift apart.
        Assert.Contains($"{QuestionBank.All.Count} questions across eight domains", Jarvis.Orchestrator.Coaching.ProductModules.All.Single(m => m.Id == "technical").Available);
        Assert.Equal(perTopic.Keys.ToHashSet(), TrainingDrillService.Topics.ToHashSet());
    }

    // Attempts, review cards and replay refer to a question by id, and several tests by position. The first sixteen are fixed.
    [Fact]
    public void Adding_questions_never_moves_or_renames_an_earlier_one()
    {
        Assert.True(QuestionBank.All.Count >= 124);
        for (var number = 1; number <= QuestionBank.All.Count; number++) Assert.Equal(Id(number), QuestionBank.All[number - 1].Id);
        Assert.Equal(("Async without extra threads", LearningDomain.CSharpDotNet), (QuestionBank.All[0].Title, QuestionBank.All[0].Domain));
        Assert.Equal(("Binary search invariant", LearningDomain.LeetCode), (QuestionBank.All[15].Title, QuestionBank.All[15].Domain));
        Assert.Equal(["CSharpDotNet", "CSharpDotNet", "DistributedSystems", "DistributedSystems", "Databases", "Databases", "ApiSecurity", "ApiSecurity",
            "ProductionDevOps", "ProductionDevOps", "PaymentsFintech", "PaymentsFintech", "SystemDesign", "SystemDesign", "LeetCode", "LeetCode"],
            QuestionBank.All.Take(16).Select(q => q.Domain.ToString()));
        Assert.Same(QuestionBank.All[16], QuestionBank.Get(Id(17)));
        // The first set (17 to 32) is fixed too, now that it has been released to development.
        Assert.Equal(("Cancellation that actually cancels", "Fewest steps through a grid"), (QuestionBank.All[16].Title, QuestionBank.All[31].Title));
        Assert.Equal(("Disposing what you own", "The k most frequent values"), (QuestionBank.All[32].Title, QuestionBank.All[47].Title));
        // Released later: 49 to 64 and 65; content breadth 4 adds 66 to 81 after them.
        Assert.Equal(("Null where you didn't expect it", "A loop in a linked list", "From address bar to page"),
            (QuestionBank.All[48].Title, QuestionBank.All[63].Title, QuestionBank.All[64].Title));
        Assert.Equal(("Tracking you didn't need", "The next warmer day"), (QuestionBank.All[65].Title, QuestionBank.All[80].Title));
        Assert.Equal(("Catching everything", "Merging many sorted lists"), (QuestionBank.All[81].Title, QuestionBank.All[96].Title));
        Assert.Equal(("Repaid from a share of sales", "Refunds after repayment"), (QuestionBank.All[97].Title, QuestionBank.All[99].Title));
        Assert.Equal(("Middleware in the wrong order", "Fewest coins"), (QuestionBank.All[100].Title, QuestionBank.All[115].Title));
        Assert.Equal(("Dapper or EF Core", "Counting islands"), (QuestionBank.All[116].Title, QuestionBank.All[123].Title));
    }
}
