using Jarvis.Api;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// R3/R4: a pending-owned binding admits and dispatches a paid Forge window only while it is continuous with the request that
// created it (same capture, same connection lease, immediate successor window, within 60 seconds, same availability). Any
// failure falls back (reservation) or refuses as replaceable (dispatch) and ends the request. Fixture route; no provider.
public sealed class ForgePendingContinuityTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
    private const long Creating = 3;

    private sealed record World(IServiceProvider Services, VoiceTicket Ticket, ForgeBindingContinuityTests.ReloadSource Reloads, ForgePendingStart Pending)
    {
        public Guid Session => Ticket.Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public Task<VoiceWindowGrant> Reserve(long window = Creating + 1, bool context = true) =>
            Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Session, Route.Model, 0.01m,
                new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default,
                context ? Ticket.Lease : null, window);
        public Task Dispatch(Guid reservation, long window = Creating + 1) =>
            Services.GetRequiredService<VoiceWindowDispatch>().MarkDispatchedAsync(Ticket.Lease, reservation, default, window);
        public Task Say(string text) => Services.GetRequiredService<ISessionStore>().UpdateAsync(Session, s => s with
            { Messages = [.. s.Messages ?? [], new(Guid.NewGuid(), ChatRoles.User, text, DateTimeOffset.UtcNow)] });
        public Task<(bool Pending, bool Bound, bool Ended)> State() => Store.ReadAsync(s => (s.ForgePendingStarts.ContainsKey(Session),
            s.ForgeRealtimeBindings.ContainsKey(Session), s.ForgeEndedStarts.GetValueOrDefault(Session) == Pending.OperationId));
    }

    private static async Task<World> Build(ProviderFactory root)
    {
        var reloads = new ForgeBindingContinuityTests.ReloadSource();
        var services = root.WithWebHostBuilder(b => { b.UseSetting(ConfigKeys.ForgeEnabled, "true"); b.ConfigureAppConfiguration(c => c.Add(reloads)); }).Services;
        var ticket = await LockedVoiceBoundaryTests.StartAsync(services, locked: false);
        await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var utterance = Guid.NewGuid();
        await services.GetRequiredService<ISessionStore>().UpdateAsync(ticket.Lease.SessionId, s => s with
            { Messages = [.. s.Messages ?? [], new(utterance, ChatRoles.User, "Forge practice system design", DateTimeOffset.UtcNow)] });
        var pending = await services.GetRequiredService<ForgePracticeStart>().RequestAsync(new(ticket.Lease, Creating, true), utterance,
            TrainingMode.ArchitectureChallenge, LearningDomain.SystemDesign);
        return new World(services, ticket, reloads, pending);
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));

    [Fact]
    public async Task The_immediate_successor_window_on_the_same_lease_is_admitted_and_dispatched_as_Forge_without_consuming_the_request()
    {
        using var root = Root();
        var w = await Build(root);
        var grant = await w.Reserve();
        Assert.Equal(UsageProgrammes.Forge, grant.Reservation.Programme);
        Assert.Null(grant.ForgeFallback);
        await w.Dispatch(grant.Reservation.Id);
        Assert.Equal(ProviderAttemptOutcome.Dispatched, await w.Store.ReadAsync(s => s.ProviderAttempts[grant.Reservation.Id].Outcome));
        // Admission and dispatch never consume: the pending start and its pending-owned binding remain for consumption.
        Assert.Equal((true, true, false), await w.State());
        Assert.Equal(w.Pending.OperationId, await w.Store.ReadAsync(s => s.ForgeRealtimeBindings[w.Session].PendingOperationId));
    }

    public static TheoryData<string> Breaks => new()
    {
        "no-window-context", "same-window", "skipped-window", "newer-speech", "lease-replaced", "aged", "reload"
    };

    [Theory]
    [MemberData(nameof(Breaks))]
    public async Task A_discontinuous_pending_request_never_admits_paid_Forge_work_and_ends(string kind)
    {
        using var root = Root();
        var w = await Build(root);
        long window = Creating + 1; var context = true;
        switch (kind)
        {
            case "no-window-context": context = false; break;
            case "same-window": window = Creating; break;
            case "skipped-window": window = Creating + 2; break;
            case "newer-speech": await w.Say("actually, never mind"); break;
            case "lease-replaced": await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Fence = s.AudioLease.Fence + 1 }; return true; }); break;
            case "aged":
                await w.Store.UpdateAsync(s => { s.ForgePendingStarts[w.Session] = s.ForgePendingStarts[w.Session] with
                    { CreatedAt = s.ForgePendingStarts[w.Session].CreatedAt.AddSeconds(-(ForgeRealtimeAdmission.PendingSeconds + 1)) }; return true; });
                break;
            case "reload": w.Reloads.Trigger(); break;
        }
        var before = await w.Store.ReadAsync(s => s.ForgeRealtimeBindings[w.Session]);
        var grant = await w.Reserve(window, context);
        Assert.Null(grant.Reservation.Programme);
        Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, grant.ForgeFallback);
        Assert.DoesNotContain(UsageProgrammes.Forge, await w.Store.ReadAsync(s => s.UsageReservations.Values.Select(r => r.Programme).ToArray()));
        Assert.Equal((false, false, true), await w.State());   // pending start ended with its binding (compare-and-clear)
        Assert.NotNull(before.PendingOperationId);
    }

    public static TheoryData<string> DispatchBreaks => new() { "newer-speech", "wrong-window", "aged" };

    // Proven at admission, then lost before dispatch: refused as replaceable, the request is ended and committed, and the
    // prepared Forge window keeps its label and Preparing attempt for the conditional discard.
    [Theory]
    [MemberData(nameof(DispatchBreaks))]
    public async Task Continuity_lost_after_admission_refuses_dispatch_and_ends_the_request(string kind)
    {
        using var root = Root();
        var w = await Build(root);
        var prepared = (await w.Reserve()).Reservation;
        Assert.Equal(UsageProgrammes.Forge, prepared.Programme);
        long window = Creating + 1;
        switch (kind)
        {
            case "newer-speech": await w.Say("something else"); break;
            case "wrong-window": window = 0; break;
            case "aged":
                await w.Store.UpdateAsync(s => { s.ForgePendingStarts[w.Session] = s.ForgePendingStarts[w.Session] with
                    { CreatedAt = s.ForgePendingStarts[w.Session].CreatedAt.AddSeconds(-(ForgeRealtimeAdmission.PendingSeconds + 1)) }; return true; });
                break;
        }
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Dispatch(prepared.Id, window));
        Assert.True(VoiceWindowDispatch.IsReplaceable(error));
        Assert.Equal((false, false, true), await w.State());
        Assert.Equal(UsageProgrammes.Forge, await w.Store.ReadAsync(s => s.UsageReservations[prepared.Id].Programme));
        Assert.Equal(ProviderAttemptOutcome.Preparing, await w.Store.ReadAsync(s => s.ProviderAttempts[prepared.Id].Outcome));
    }
}
