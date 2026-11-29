using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Each window is reserved with the attribution the conversation wants; Forge refusals fall back to an ordinary window and clear
// the desired practice, while global refusals propagate unchanged. Fixture route; no provider.
public sealed class VoiceWindowReservationTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private sealed record World(IServiceProvider Services, Guid Session, ForgeProgramme Programme)
    {
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public Task<VoiceWindowGrant> Reserve(decimal? forgeAllowance = 5) =>
            Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Session, Route.Model, 0.01m,
                new(5, 5, 5, 5, 5, ForgeMonthlyGbp: forgeAllowance), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default);
        public Task<bool> Bound() => Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(Session));
    }

    private static async Task<World> Build(ProviderFactory root, bool bind = true)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting("Forge:Enabled", "true")).Services;
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var w = new World(services, Guid.NewGuid(), programme);
        if (bind) await services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(w.Session, programme.Id);
        return w;
    }

    [Fact]
    public async Task Without_desired_Forge_practice_the_window_is_an_ordinary_reservation()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root, bind: false);
        var grant = await w.Reserve();
        Assert.Null(grant.Reservation.Programme); Assert.Null(grant.ForgeFallback);
        Assert.True(await w.Store.ReadAsync(s => ForgeRealtimeAdmission.AttributionCurrent(s, grant.Reservation)));
    }

    [Fact]
    public async Task With_desired_Forge_practice_the_window_is_Forge_attributed_with_its_frozen_binding()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var grant = await w.Reserve();
        Assert.Equal(UsageProgrammes.Forge, grant.Reservation.Programme); Assert.Null(grant.ForgeFallback);
        Assert.Equal(w.Programme.Id, await w.Store.ReadAsync(s => s.ForgeWindowAttributions[grant.Reservation.Id].ProgrammeId));
        Assert.True(await w.Store.ReadAsync(s => ForgeRealtimeAdmission.AttributionCurrent(s, grant.Reservation)));
    }

    public static TheoryData<string> ForgeRefusals => new() { "paused", "disabled", "no-allowance", "allowance-reached" };

    [Theory]
    [MemberData(nameof(ForgeRefusals))]
    public async Task A_Forge_refusal_falls_back_to_an_ordinary_window_and_clears_the_desired_practice(string refusal)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        decimal? allowance = 5;
        switch (refusal)
        {
            case "paused": await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id, new(w.Programme.Revision, true)); break;
            case "disabled": w.Services.GetRequiredService<IConfiguration>()["Forge:Enabled"] = "false"; break;
            case "no-allowance": allowance = null; break;
            default: allowance = 0.005m; break;   // smaller than one window's reservation: the Forge sub-allowance refuses
        }
        var grant = await w.Reserve(allowance);
        Assert.Null(grant.Reservation.Programme); Assert.NotNull(grant.ForgeFallback);
        Assert.False(await w.Bound());
        if (refusal == "allowance-reached") Assert.Equal(UsageProgrammes.ForgeAllowanceReached, grant.ForgeFallback);
    }

    [Fact]
    public async Task A_global_budget_refusal_propagates_and_keeps_the_desired_practice()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        await w.Store.UpdateAsync(s => { s.AgentControls = s.AgentControls with { PaidAiPaused = true }; return true; });
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Reserve());
        Assert.Equal(503, error.StatusCode);
        Assert.True(await w.Bound());
        Assert.Empty(await w.Store.ReadAsync(s => s.UsageReservations));
    }

    [Fact]
    public async Task A_prepared_window_whose_attribution_no_longer_matches_is_not_reused()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var forge = (await w.Reserve()).Reservation;
        await w.Services.GetRequiredService<ForgeRealtimeAdmission>().ClearAsync(w.Session);   // Forge stopped
        Assert.False(await w.Store.ReadAsync(s => ForgeRealtimeAdmission.AttributionCurrent(s, forge)));
        var global = (await w.Reserve()).Reservation;
        await w.Services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(w.Session, w.Programme.Id);   // Forge started
        Assert.False(await w.Store.ReadAsync(s => ForgeRealtimeAdmission.AttributionCurrent(s, global)));
    }
}
