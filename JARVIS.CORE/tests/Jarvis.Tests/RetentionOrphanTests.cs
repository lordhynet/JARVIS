using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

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

    // RO-L1: a parent purged in the same sweep cascades its records; they are not counted again as orphans.
    [Fact]
    public void Records_of_a_run_purged_in_the_same_sweep_cascade_and_are_not_counted_as_orphans()
    {
        var state = new RuntimeState();
        var old = Now.AddDays(-40);
        var run = new AgentRun(Guid.NewGuid(), null, "o", "w", 1, false, old, old.AddDays(1), AgentRunStatus.Succeeded, []);
        state.AgentRuns[run.Id] = run;
        var action = Action(run.Id, old); var invocation = Invocation(run.Id, old);
        state.AgentActions[action.Id] = action; state.AgentToolInvocations[invocation.Id] = invocation;
        var selection = PrivacyData.Select(state, [], [], Policy, Now);
        Assert.Contains(run.Id, selection.Agents);
        Assert.Equal(0, selection.Counts.OrphanedRecords);
        PrivacyData.RetainRuntime(state, Policy, Now, selection);
        Assert.Empty(state.AgentActions); Assert.Empty(state.AgentToolInvocations);   // removed by the run's own purge
    }

    // RO-L1: the store's preview count equals what its apply removes, through the real in-memory privacy store.
    [Fact]
    public async Task The_store_preview_counts_what_retention_then_removes()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var now = DateTimeOffset.UtcNow; var old = now.AddDays(-40);
        var assessment = Assessment(Guid.NewGuid(), old); var action = Action(Guid.NewGuid(), old);
        await store.UpdateAsync(s => { s.AiCoachAssessments[assessment.Id] = assessment; s.AgentActions[action.Id] = action; return true; });
        var policy = new RetentionPolicy(Enabled: true, AnswerDays: 30, ArtifactDays: 30);
        var preview = await privacy.PreviewAsync(policy, now);
        Assert.Equal(2, preview.Eligible.OrphanedRecords);
        var job = await privacy.RetainAsync(new(Guid.NewGuid(), now, preview.PolicyFingerprint, PrivacyData.RetentionPhrase), policy, now);
        Assert.Equal(2, job.Removed.OrphanedRecords);
        Assert.False(await store.ReadAsync(s => s.AiCoachAssessments.ContainsKey(assessment.Id) || s.AgentActions.ContainsKey(action.Id)));
    }
}
