using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Dispatch commits together with every dispatch-time authority check: held audio lease against the current canonical lease and
// session, reservation identity, and Forge attribution. A refusal leaves the window undispatched. Fixture route only.
public sealed class VoiceWindowDispatchTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
    private static readonly BudgetLimits Limits = new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5);

    private sealed record World(IServiceProvider Services, AudioLease Lease, ForgeProgramme Programme)
    {
        public Guid Session => Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public ForgeRealtimeAdmission Admission => Services.GetRequiredService<ForgeRealtimeAdmission>();
        public Task Dispatch(Guid id, AudioLease? held = null) => Services.GetRequiredService<VoiceWindowDispatch>().MarkDispatchedAsync(held ?? Lease, id, default);
        public Task<string> Outcome(Guid id) => Store.ReadAsync(s => s.ProviderAttempts[id].Outcome);
        public Task<UsageReservation> ForgeWindow(Guid id) => Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => ForgeRealtimeAdmission.AdmitWindowAsync(w,
            Services.GetRequiredService<IForgeAvailability>(), Session,
            new(id, Session, Route.Model, 0.01m, Limits, UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, UsageProgrammes.Forge)));
        public Task<UsageReservation> GlobalWindow(Guid id) =>
            Services.GetRequiredService<UsageBudget>().ReserveAsync(id, Session, Route, VoiceMode.Everyday, 0.01m, Limits, default);
    }

    private static async Task<World> Build(ProviderFactory root)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting("Forge:Enabled", "true")).Services;
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var ticket = await LockedVoiceBoundaryTests.StartAsync(services, locked: false);
        return new(services, ticket.Lease, programme);
    }

    [Fact]
    public async Task A_current_Forge_window_dispatches_and_after_Forge_stops_it_stays_undispatched()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        await w.Admission.BindAsync(w.Session, w.Programme.Id);
        var current = Guid.NewGuid(); await w.ForgeWindow(current);
        await w.Dispatch(current);
        Assert.Equal(ProviderAttemptOutcome.Dispatched, await w.Outcome(current));
        var stale = Guid.NewGuid(); await w.ForgeWindow(stale);
        await w.Admission.ClearAsync(w.Session);
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, (await Assert.ThrowsAsync<DomainException>(() => w.Dispatch(stale))).Code);
        Assert.Equal(ProviderAttemptOutcome.Preparing, await w.Outcome(stale));
    }

    [Fact]
    public async Task A_global_window_dispatches_normally_but_not_while_Forge_practice_is_wanted()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var ordinary = Guid.NewGuid(); await w.GlobalWindow(ordinary);
        await w.Dispatch(ordinary);
        Assert.Equal(ProviderAttemptOutcome.Dispatched, await w.Outcome(ordinary));
        var global = Guid.NewGuid(); await w.GlobalWindow(global);
        await w.Admission.BindAsync(w.Session, w.Programme.Id);
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, (await Assert.ThrowsAsync<DomainException>(() => w.Dispatch(global))).Code);
        Assert.Equal(ProviderAttemptOutcome.Preparing, await w.Outcome(global));
        Assert.Null(await w.Store.ReadAsync(s => s.UsageReservations[global].Programme));
    }

    public static TheoryData<string> AuthorityLostBeforeDispatch => new() { "expired", "released", "fence", "ended", "handoff", "other-conversation" };

    [Theory]
    [MemberData(nameof(AuthorityLostBeforeDispatch))]
    public async Task Authority_lost_before_dispatch_is_observed_in_the_dispatch_transaction(string lost)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var id = Guid.NewGuid(); await w.GlobalWindow(id);
        var held = w.Lease;
        // Each change is committed directly to canonical state with no local fence notification, modelling another host.
        switch (lost)
        {
            case "expired": await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }; return true; }); break;
            case "released": await w.Store.UpdateAsync(s => { s.AudioLease = null; return true; }); break;
            case "fence": await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Fence = s.AudioLease.Fence + 1 }; return true; }); break;
            case "ended": await w.Services.GetRequiredService<ISessionStore>().UpdateAsync(w.Session, x => x with { Status = SessionStatus.Ended }); break;
            case "handoff": await w.Services.GetRequiredService<ISessionStore>().UpdateAsync(w.Session, x => x with { ActiveDeviceId = "another-device" }); break;
            default: held = held with { SessionId = Guid.NewGuid() }; break;
        }
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Dispatch(id, held));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal(ProviderAttemptOutcome.Preparing, await w.Outcome(id));
        Assert.True(await w.Store.ReadAsync(s => s.UsageReservations.ContainsKey(id) && s.GbpCommitments.ContainsKey(id)));   // hold kept for existing accounting
    }

    [Fact]
    public async Task A_renewed_lease_with_a_later_expiry_still_dispatches()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var renewed = await w.Services.GetRequiredService<AudioOwnership>().RenewAsync(w.Lease, default);
        Assert.True(renewed.ExpiresAt >= w.Lease.ExpiresAt);
        var id = Guid.NewGuid(); await w.GlobalWindow(id);
        await w.Dispatch(id);   // the held lease's own expiry is not used; the current canonical lease governs
        Assert.Equal(ProviderAttemptOutcome.Dispatched, await w.Outcome(id));
    }

    [Fact]
    public async Task Forge_eligibility_refusals_are_replaceable_and_authority_refusals_are_not()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        await w.Admission.BindAsync(w.Session, w.Programme.Id);
        var forge = Guid.NewGuid(); await w.ForgeWindow(forge);
        await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id, new(w.Programme.Revision, true));
        var paused = await Assert.ThrowsAsync<DomainException>(() => w.Dispatch(forge));
        Assert.Equal(VoiceWindowDispatch.AttributionRefused, paused.Code); Assert.True(VoiceWindowDispatch.IsReplaceable(paused));
        await w.Admission.ClearAsync(w.Session);
        var global = Guid.NewGuid(); await w.GlobalWindow(global);
        await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }; return true; });
        var expired = await Assert.ThrowsAsync<DomainException>(() => w.Dispatch(global));
        Assert.False(VoiceWindowDispatch.IsReplaceable(expired));   // lost audio authority ends the window; it is never retried
        Assert.Equal(ProviderAttemptOutcome.Preparing, await w.Outcome(forge)); Assert.Equal(ProviderAttemptOutcome.Preparing, await w.Outcome(global));
    }
}
