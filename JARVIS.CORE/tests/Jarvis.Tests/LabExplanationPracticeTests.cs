using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0060 slice 1: each worked explanation version links to at most three existing training questions, chosen by hand. A link
// resolves to a real question id and version, carries its bank title and domain, and never a reference answer or follow-up.
public sealed class LabExplanationPracticeTests
{
    private static readonly LearningDomain[] Technical =
    [
        LearningDomain.SystemDesign, LearningDomain.DistributedSystems, LearningDomain.Databases, LearningDomain.ApiSecurity,
        LearningDomain.CSharpDotNet, LearningDomain.ProductionDevOps, LearningDomain.PaymentsFintech,
    ];

    private static Guid Question(int number) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{number:000000000000}");

    [Fact]
    public void Every_link_resolves_to_a_bank_question_version_with_its_title_and_a_technical_domain()
    {
        foreach (var lesson in LabExplanationCatalog.Build())
        {
            Assert.NotNull(lesson.Practice);
            Assert.InRange(lesson.Practice!.Count, 0, 3);
            Assert.Equal(lesson.Practice.Count, lesson.Practice.Select(x => x.QuestionId).Distinct().Count());
            foreach (var link in lesson.Practice)
            {
                var question = QuestionBank.All.Single(q => q.Id == link.QuestionId && q.Version == link.QuestionVersion);
                Assert.Equal((question.Title, question.Domain.ToString()), (link.Title, link.Domain));
                Assert.Contains(question.Domain, Technical);
            }
        }
    }

    [Fact]
    public void The_links_are_the_hand_chosen_ones_and_a_lesson_with_links_moved_to_a_new_version()
    {
        var lessons = LabExplanationCatalog.Build().ToDictionary(x => x.Id);
        Assert.Equal(2, lessons["message-queue"].Version);
        Assert.Equal([Question(3), Question(45), Question(8)], lessons["message-queue"].Practice!.Select(x => x.QuestionId));
        Assert.Equal(2, lessons["cache"].Version);
        Assert.Equal([Question(30)], lessons["cache"].Practice!.Select(x => x.QuestionId));
        Assert.Equal(2, lessons["web-request"].Version);
        Assert.Equal([Question(65)], lessons["web-request"].Practice!.Select(x => x.QuestionId));
        Assert.Equal([Question(6), Question(21)], lessons["database-index"].Practice!.Select(x => x.QuestionId));
        Assert.Equal([Question(29)], lessons["rate-limiter"].Practice!.Select(x => x.QuestionId));
        Assert.Equal([Question(51), Question(19)], lessons["circuit-breaker"].Practice!.Select(x => x.QuestionId));
        Assert.Equal([Question(8), Question(11)], lessons["idempotency-key"].Practice!.Select(x => x.QuestionId));
        Assert.Equal([Question(38), Question(5)], lessons["deadlock"].Practice!.Select(x => x.QuestionId));
        Assert.Equal([Question(4), Question(52)], lessons["outbox"].Practice!.Select(x => x.QuestionId));
    }

    [Fact]
    public async Task The_route_carries_the_links_but_never_a_linked_questions_answer_or_follow_ups()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var response = await owner.GetAsync(LabProtocol.ExplanationsRoute);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var lessons = (await response.Content.ReadFromJsonAsync<LabExplanation[]>(LifeScenarioTests.Json))!;

        var linked = lessons.SelectMany(x => x.Practice!).ToArray();
        Assert.Equal(16, linked.Length);
        foreach (var link in linked)
        {
            var question = QuestionBank.All.Single(q => q.Id == link.QuestionId);
            Assert.DoesNotContain(question.Reference, body);
            Assert.All(question.FollowUps, followUp => Assert.DoesNotContain(followUp, body));
            Assert.DoesNotContain(question.Prompt, body);
        }
    }
}
