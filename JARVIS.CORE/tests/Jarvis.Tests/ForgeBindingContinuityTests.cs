using Jarvis.Api;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// A desired Forge binding authorises new paid Forge work only while it is continuous with current availability (same host
// and generation, provable host, no unconsumed pending start). Fixture route; no provider.
public sealed class ForgeBindingContinuityTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private sealed record World(IServiceProvider Services, Guid Session, ForgeProgramme Programme)
    {
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public IConfiguration Configuration => Services.GetRequiredService<IConfiguration>();
        public ReloadSource Reloads { get; init; } = null!;
        public ForgeRealtimeAdmission Admission => Services.GetRequiredService<ForgeRealtimeAdmission>();
        public Task<VoiceWindowGrant> Reserve() => Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Session, Route.Model,
            0.01m, new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default);
        public Task<bool> Bound() => Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(Session));
    }

    private static async Task<World> Build(ProviderFactory root)
    {
        var reloads = new ReloadSource();
        var services = root.WithWebHostBuilder(b => { b.UseSetting(ConfigKeys.ForgeEnabled, "true"); b.ConfigureAppConfiguration(c => c.Add(reloads)); }).Services;
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var w = new World(services, Guid.NewGuid(), programme) { Reloads = reloads };
        await w.Admission.BindAsync(w.Session, programme.Id);
        return w;
    }

    [Fact]
    public async Task A_continuous_binding_admits_a_Forge_window()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var binding = await w.Store.ReadAsync(s => s.ForgeRealtimeBindings[w.Session]);
        Assert.NotEqual(Guid.Empty, binding.AvailabilityHost);
        Assert.Equal(UsageProgrammes.Forge, (await w.Reserve()).Reservation.Programme);
    }

    public static TheoryData<string> Reloads => new() { "same-value", "coalesced" };

    [Theory]
    [MemberData(nameof(Reloads))]
    public async Task Any_reload_after_binding_stops_new_paid_Forge_admission_and_clears_the_binding(string reload)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        if (reload == "coalesced") { w.Configuration[ConfigKeys.ForgeEnabled] = "false"; w.Configuration[ConfigKeys.ForgeEnabled] = "true"; }
        w.Reloads.Trigger();   // a configuration source publishes a reload
        var grant = await w.Reserve();
        Assert.Null(grant.Reservation.Programme);   // an ordinary window passes normal global admission
        Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, grant.ForgeFallback);
        Assert.False(await w.Bound());
        Assert.DoesNotContain(UsageProgrammes.Forge, await w.Store.ReadAsync(s => s.UsageReservations.Values.Select(r => r.Programme).ToArray()));
        // A fresh explicit bind under the new snapshot passes normal admission.
        await w.Admission.BindAsync(w.Session, w.Programme.Id);
        Assert.Equal(UsageProgrammes.Forge, (await w.Reserve()).Reservation.Programme);
    }

    [Fact]
    public async Task A_Forge_window_prepared_before_a_reload_is_refused_at_dispatch_as_replaceable_and_keeps_its_label()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var ticket = await LockedVoiceBoundaryTests.StartAsync(w.Services, locked: false);
        var bound = w with { Session = ticket.Lease.SessionId };
        await bound.Admission.BindAsync(bound.Session, bound.Programme.Id);
        var prepared = (await bound.Reserve()).Reservation;
        Assert.Equal(UsageProgrammes.Forge, prepared.Programme);
        bound.Reloads.Trigger();
        var error = await Assert.ThrowsAsync<DomainException>(() => bound.Services.GetRequiredService<VoiceWindowDispatch>().MarkDispatchedAsync(ticket.Lease, prepared.Id, default));
        Assert.True(VoiceWindowDispatch.IsReplaceable(error));
        Assert.Equal(UsageProgrammes.Forge, await bound.Store.ReadAsync(s => s.UsageReservations[prepared.Id].Programme));
        Assert.Equal(ProviderAttemptOutcome.Preparing, await bound.Store.ReadAsync(s => s.ProviderAttempts[prepared.Id].Outcome));
    }

    public static TheoryData<string> Unprovable => new() { "legacy-empty-host", "pending-owned", "other-host" };

    [Theory]
    [MemberData(nameof(Unprovable))]
    public async Task A_binding_whose_continuity_cannot_be_proven_fails_closed(string kind)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        await w.Store.UpdateAsync(s =>
        {
            var b = s.ForgeRealtimeBindings[w.Session];
            s.ForgeRealtimeBindings[w.Session] = kind switch
            {
                "legacy-empty-host" => b with { AvailabilityHost = Guid.Empty, AvailabilityGeneration = 0 },
                "pending-owned" => b with { PendingOperationId = Guid.NewGuid() },
                _ => b with { AvailabilityHost = Guid.NewGuid() }
            };
            return true;
        });
        var grant = await w.Reserve();
        Assert.Null(grant.Reservation.Programme); Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, grant.ForgeFallback);
        Assert.False(await w.Bound());
    }

    [Fact]
    public void The_frozen_window_attribution_carries_no_continuity_or_pending_fields()
    {
        var names = typeof(ForgeWindowAttribution).GetProperties().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "SessionId", "ProgrammeId", "OwnerScope", "ConfigurationVersion" }, names);
    }

    // A test configuration source that publishes a reload through the root reload token, like a reloadable file source.
    public sealed class ReloadSource : IConfigurationSource
    {
        private readonly Provider provider = new();
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
        public void Trigger() => provider.Trigger();
        private sealed class Provider : ConfigurationProvider { public void Trigger() => OnReload(); }
    }
}
