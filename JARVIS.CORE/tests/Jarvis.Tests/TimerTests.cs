using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Notifications;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Jarvis.Orchestrator.Domains;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0072 slice 1: owner timers on the notification outbox.</summary>
public sealed class TimerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 23, 0, 0, TimeSpan.Zero);   // inside the default quiet hours (22:00–08:00)
    private static readonly IReadOnlyDictionary<string, WorkflowDescriptor> NoWorkflows = new Dictionary<string, WorkflowDescriptor>();

    [Fact]
    public void Set_is_bounded_replayable_and_refuses_a_reused_id_for_other_input()
    {
        var s = new RuntimeState(); var id = Guid.NewGuid();
        var view = Timers.Set(s, new(id, 600, "  Pasta  "), Now);
        Assert.Equal(("Pasta", Now.AddMinutes(10), "running"), (view.Label, view.DueAt, view.Status));
        Assert.Equal(view, Timers.Set(s, new(id, 600, "Pasta"), Now.AddSeconds(5)));
        Assert.Equal(409, Assert.Throws<DomainException>(() => Timers.Set(s, new(id, 300, "Pasta"), Now)).StatusCode);
        Assert.Equal("Timer", Timers.Set(s, new(Guid.NewGuid(), 10, null), Now).Label);
        foreach (var seconds in new[] { 9, 24 * 60 * 60 + 1 })
            Assert.Equal(400, Assert.Throws<DomainException>(() => Timers.Set(s, new(Guid.NewGuid(), seconds), Now)).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => Timers.Set(s, new(Guid.NewGuid(), 60, new string('a', 81)), Now)).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => Timers.Set(s, new(Guid.NewGuid(), 60, "a\nb"), Now)).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => Timers.Set(s, new(Guid.Empty, 60), Now)).StatusCode);
        for (var i = 0; i < 18; i++) Timers.Set(s, new(Guid.NewGuid(), 60), Now);
        Assert.Equal(409, Assert.Throws<DomainException>(() => Timers.Set(s, new(Guid.NewGuid(), 60), Now)).StatusCode);   // 20 active
    }

    [Fact]
    public void A_due_timer_is_released_in_quiet_hours_and_while_paused_and_a_cancelled_one_never_is()
    {
        var s = new RuntimeState { AgentControls = new AgentControls(Paused: true) };
        var due = Timers.Set(s, new(Guid.NewGuid(), 60, "Due"), Now); var cancelled = Timers.Set(s, new(Guid.NewGuid(), 60, "Cancelled"), Now);
        var other = new AgentNotification(Guid.NewGuid(), Guid.NewGuid(), "Workflow ready", Now, Now, Now.AddHours(6));
        s.AgentOutbox[other.Id] = other;
        Timers.Cancel(s, cancelled.Id, Now.AddSeconds(30));
        var later = Now.AddSeconds(61);
        Assert.True(AgentEligibility.HasTickWork(s, later, NoWorkflows));
        Timers.Release(s, later);
        Assert.True(s.AgentOutbox[due.Id].Delivered);
        Assert.False(s.AgentOutbox[cancelled.Id].Delivered);
        Assert.False(s.AgentOutbox[other.Id].Delivered);   // other notices keep the pause and quiet-hours rules
        Assert.Equal("done", Timers.View(s.AgentOutbox[due.Id], later).Status);
        Assert.Equal("cancelled", Timers.Cancel(s, cancelled.Id, later).Status);
        Assert.Equal("done", Timers.Cancel(s, due.Id, later).Status);   // cancelling after release reports it already fired
        Assert.False(AgentEligibility.HasTickWork(s, later, NoWorkflows));
        Assert.Empty(Timers.List(s, later));
    }

    [Fact]
    public void Push_admits_timers_regardless_of_quiet_hours_and_pause_and_carries_no_label()
    {
        var s = new RuntimeState { AgentControls = new AgentControls(Paused: true) };
        var timer = new AgentNotification(Guid.NewGuid(), Guid.Empty, "SECRET_LABEL", Now, Now, Now.AddHours(1), Delivered: true, Category: NotificationCategories.Timer);
        Assert.True(PushEligibility.Allowed(s, timer, Now, travelWhenPaused: true));
        Assert.False(PushEligibility.Allowed(s, timer with { CancelledAt = Now }, Now, true));
        Assert.False(PushEligibility.Allowed(s, timer with { Category = NotificationCategories.Agent }, Now, true));   // an ordinary notice is still paused
        var payload = WebPushSender.Payload(timer.Id, timer);
        Assert.DoesNotContain("SECRET_LABEL", payload);
        Assert.Contains("JARVIS timer", payload); Assert.Contains(WebPushSender.TimerBody, payload);
    }

    [Fact]
    public void Existing_notices_serialise_without_the_new_fields()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new AgentNotification(Guid.NewGuid(), Guid.NewGuid(), "x", Now, Now, Now.AddHours(1)));
        Assert.DoesNotContain("CancelledAt", json); Assert.DoesNotContain("VoiceAnnouncedAt", json);
    }

    // TIM-L1: the real agent tick releases a due timer while agents are paused, and leaves a cancelled one and an ordinary notice alone.
    [Fact]
    public async Task The_agent_tick_releases_a_due_timer_while_agents_are_paused()
    {
        using var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var timers = host.Services.GetRequiredService<TimerService>();
        var due = await timers.SetAsync(new(Guid.NewGuid(), 60, "Due")); var cancelled = await timers.SetAsync(new(Guid.NewGuid(), 60, "Cancelled"));
        await timers.CancelAsync(cancelled.Id);
        var other = Guid.NewGuid();
        await store.UpdateAsync(s => {
            s.AgentControls = s.AgentControls with { Paused = true };
            foreach (var id in new[] { due.Id, cancelled.Id }) s.AgentOutbox[id] = s.AgentOutbox[id] with { DeliverAfter = DateTimeOffset.UtcNow.AddSeconds(-1) };
            s.AgentOutbox[other] = new(other, Guid.NewGuid(), "Workflow ready", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow.AddHours(1));
            return true; });
        await host.Services.GetRequiredService<AgentRuntime>().TickAsync(default);
        var outbox = await store.ReadAsync(s => s.AgentOutbox);
        Assert.True(outbox[due.Id].Delivered);
        Assert.False(outbox[cancelled.Id].Delivered);
        Assert.False(outbox[other].Delivered);
    }

    [Fact]
    public async Task The_owner_routes_set_list_and_cancel()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/timers")).StatusCode);
        var id = Guid.NewGuid();
        var set = await (await owner.PostAsJsonAsync("/api/timers", new SetTimerRequest(id, 300, "Tea"))).Content.ReadFromJsonAsync<TimerView>(LifeScenarioTests.Json);
        Assert.Equal(("Tea", "running"), (set!.Label, set.Status));
        Assert.Equal([id], (await owner.GetFromJsonAsync<TimerView[]>("/api/timers", LifeScenarioTests.Json))!.Select(t => t.Id));
        var cancelled = await (await owner.PostAsync($"/api/timers/{id}/cancel", null)).Content.ReadFromJsonAsync<TimerView>(LifeScenarioTests.Json);
        Assert.Equal("cancelled", cancelled!.Status);
        Assert.Empty((await owner.GetFromJsonAsync<TimerView[]>("/api/timers", LifeScenarioTests.Json))!);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/timers", new SetTimerRequest(Guid.NewGuid(), 5))).StatusCode);
    }
}
