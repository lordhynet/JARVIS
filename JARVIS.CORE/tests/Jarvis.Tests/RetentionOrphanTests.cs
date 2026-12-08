using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

/// <summary>ADR 0075 slice 2: orphaned assessments, agent actions and tool invocations age out; records with a live parent don't.</summary>
public sealed class RetentionOrphanTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 2, 0, 0, TimeSpan.Zero);
    private static readonly RetentionPolicy Policy = new(Enabled: true, AnswerDays: 30, ArtifactDays: 30);
    private static AiCoachAssessment Assessment(Guid parent, DateTimeOffset at) => new(Guid.NewGuid(), parent, 1, [], "s", [], "m", at);
    private static AgentActionProposal Action(Guid run, DateTimeOffset expires) =>
        new(Guid.NewGuid(), run, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "d", "cap", "1", "{}", expires);
    private static AgentToolInvocation Invocation(Guid run, DateTimeOffset at) =>
        new(Guid.NewGuid(), Guid.NewGuid(), run, Guid.NewGuid(), "h", "cap", "1", "a", ReasoningDataClass.Personal, "Completed", at, at.AddMinutes(5), CompletedAt: at);

    [Fact]
    public void Old_orphans_are_selected_counted_and_removed_while_live_parents_and_recent_orphans_stay()
    {
        var state = new RuntimeState();
        var old = Now.AddDays(-40); var recent = Now.AddDays(-5);
        var liveRun = new AgentRun(Guid.NewGuid(), null, "o", "w", 1, false, Now.AddDays(-1), Now.AddDays(1), AgentRunStatus.Running, []);
        var purgedRun = liveRun with { Id = Guid.NewGuid(), DeletedAt = Now.AddDays(-35) };
        state.AgentRuns[liveRun.Id] = liveRun; state.AgentRuns[purgedRun.Id] = purgedRun;

        var orphanAssessment = Assessment(Guid.NewGuid(), old);           // parent missing
        var recentOrphanAssessment = Assessment(Guid.NewGuid(), recent);   // too recent
        foreach (var a in new[] { orphanAssessment, recentOrphanAssessment }) state.AiCoachAssessments[a.Id] = a;
        var missingRunAction = Action(Guid.NewGuid(), old); var purgedRunAction = Action(purgedRun.Id, old); var liveRunAction = Action(liveRun.Id, old);
        foreach (var a in new[] { missingRunAction, purgedRunAction, liveRunAction }) state.AgentActions[a.Id] = a;
        var orphanInvocation = Invocation(purgedRun.Id, old); var liveInvocation = Invocation(liveRun.Id, old);
        foreach (var i in new[] { orphanInvocation, liveInvocation }) state.AgentToolInvocations[i.Id] = i;

        var selection = PrivacyData.Select(state, [], [], Policy, Now);
        Assert.Equal([orphanAssessment.Id], selection.OrphanAssessments);
        Assert.Equal(new[] { missingRunAction.Id, purgedRunAction.Id }.Order(), selection.OrphanActions.Order());
        Assert.Equal([orphanInvocation.Id], selection.OrphanInvocations);
        Assert.Equal(4, selection.Counts.OrphanedRecords);                 // the preview count is what the sweep removes

        PrivacyData.RetainRuntime(state, Policy, Now, selection);
        Assert.Equal([recentOrphanAssessment.Id], state.AiCoachAssessments.Keys);
        Assert.Equal([liveRunAction.Id], state.AgentActions.Keys);
        Assert.Equal([liveInvocation.Id], state.AgentToolInvocations.Keys);
    }

    [Fact]
    public void An_assessment_with_a_live_coaching_attempt_or_import_is_never_an_orphan()
    {
        var state = new RuntimeState();
        var document = new ImportedDocument(Guid.NewGuid(), "cv", "CV", "text", "h", 1, Now.AddDays(-100), []);
        state.ImportedDocuments[document.Id] = document;
        var assessment = Assessment(document.Id, Now.AddDays(-100));
        state.AiCoachAssessments[assessment.Id] = assessment;
        Assert.Empty(PrivacyData.SelectOrphans(state, Policy, Now).Assessments);
        state.ImportedDocuments[document.Id] = document with { DeletedAt = Now.AddDays(-50) };
        Assert.Equal([assessment.Id], PrivacyData.SelectOrphans(state, Policy, Now).Assessments);
    }
}
