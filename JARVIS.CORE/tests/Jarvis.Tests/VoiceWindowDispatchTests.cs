using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Dispatch and its Forge attribution check commit together; a refusal leaves the window undispatched. Fixture route only.
public sealed class VoiceWindowDispatchTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
    private static readonly BudgetLimits Limits = new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5);

    private static async Task<(IServiceProvider Services, Guid Session, ForgeProgramme Programme)> Build(ProviderFactory root)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting("Forge:Enabled", "true")).Services;
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        return (services, Guid.NewGuid(), programme);
    }

    private static Task<UsageReservation> ForgeWindow(IServiceProvider services, Guid session, Guid id) =>
        services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => ForgeRealtimeAdmission.AdmitWindowAsync(w,
            services.GetRequiredService<IForgeAvailability>(), session,
            new(id, session, Route.Model, 0.01m, Limits, UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, UsageProgrammes.Forge)));

    private static Task<UsageReservation> GlobalWindow(IServiceProvider services, Guid session, Guid id) =>
        services.GetRequiredService<UsageBudget>().ReserveAsync(id, session, Route, VoiceMode.Everyday, 0.01m, Limits, default);

    private static Task<string> Outcome(IServiceProvider services, Guid id) =>
        services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.ProviderAttempts[id].Outcome);

    private static Task Dispatch(IServiceProvider services, Guid id) =>
        services.GetRequiredService<VoiceWindowDispatch>().MarkDispatchedAsync(id, default);

    [Fact]
    public async Task A_current_Forge_window_dispatches_and_after_Forge_stops_it_stays_undispatched()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session, programme) = await Build(root);
        var admission = services.GetRequiredService<ForgeRealtimeAdmission>();
        await admission.BindAsync(session, programme.Id);
        var current = Guid.NewGuid(); await ForgeWindow(services, session, current);
        await Dispatch(services, current);
        Assert.Equal(ProviderAttemptOutcome.Dispatched, await Outcome(services, current));
        var stale = Guid.NewGuid(); await ForgeWindow(services, session, stale);
        await admission.ClearAsync(session);
        var error = await Assert.ThrowsAsync<DomainException>(() => Dispatch(services, stale));
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, error.Code);
        Assert.Equal(ProviderAttemptOutcome.Preparing, await Outcome(services, stale));
    }

    [Fact]
    public async Task A_global_window_dispatches_normally_but_not_while_Forge_practice_is_wanted()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session, programme) = await Build(root);
        var ordinary = Guid.NewGuid(); await GlobalWindow(services, session, ordinary);
        await Dispatch(services, ordinary);
        Assert.Equal(ProviderAttemptOutcome.Dispatched, await Outcome(services, ordinary));
        var global = Guid.NewGuid(); await GlobalWindow(services, session, global);
        await services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(session, programme.Id);
        var error = await Assert.ThrowsAsync<DomainException>(() => Dispatch(services, global));
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, error.Code);
        Assert.Equal(ProviderAttemptOutcome.Preparing, await Outcome(services, global));
        Assert.Null(await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.UsageReservations[global].Programme));
    }
}
