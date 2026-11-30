using Jarvis.Api;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Atomic consumption: in the admitted Forge successor window, a continuous pending request becomes exactly one drill with
// ID = the pending operation, from the stored mode and topic, tagged with the Forge programme; the binding becomes active.
// Fixture route; no provider.
public sealed class ForgePendingConsumeTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
    private const long Creating = 3;

    private sealed record World(IServiceProvider Services, VoiceTicket Ticket, ForgePendingStart Pending, ForgeProgramme Programme)
    {
        public Guid Session => Ticket.Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public ForgePracticeStart Starts => Services.GetRequiredService<ForgePracticeStart>();
        public async Task<UsageReservation> Window(long window = Creating + 1) =>
            (await Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Session, Route.Model, 0.01m,
                new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default,
                Ticket.Lease, window)).Reservation;
        public Task<TrainingDrill> Consume(Guid reservation, long window = Creating + 1, bool continuous = true) =>
            Starts.ConsumeAsync(new(Ticket.Lease, window, continuous), reservation);
        public Task Say(string text) => Services.GetRequiredService<ISessionStore>().UpdateAsync(Session, s => s with
            { Messages = [.. s.Messages ?? [], new(Guid.NewGuid(), ChatRoles.User, text, DateTimeOffset.UtcNow)] });
        public Task<(bool Pending, Guid? Owner, bool Ended, int Drills)> State() => Store.ReadAsync(s => (s.ForgePendingStarts.ContainsKey(Session),
            s.ForgeRealtimeBindings.GetValueOrDefault(Session)?.PendingOperationId, s.ForgeEndedStarts.GetValueOrDefault(Session) == Pending.OperationId,
            s.TrainingDrills.Values.Count(d => d.SessionId == Session)));
    }

    private static async Task<World> Build(ProviderFactory root)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting(ConfigKeys.ForgeEnabled, "true")).Services;
        var ticket = await LockedVoiceBoundaryTests.StartAsync(services, locked: false);
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var utterance = Guid.NewGuid();
        await services.GetRequiredService<ISessionStore>().UpdateAsync(ticket.Lease.SessionId, s => s with
            { Messages = [.. s.Messages ?? [], new(utterance, ChatRoles.User, "Forge practice system design", DateTimeOffset.UtcNow)] });
        var pending = await services.GetRequiredService<ForgePracticeStart>().RequestAsync(new(ticket.Lease, Creating, true), utterance,
            TrainingMode.RapidDrill, LearningDomain.SystemDesign);
        return new World(services, ticket, pending, programme);
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));

    [Fact]
    public async Task The_admitted_successor_window_consumes_the_request_into_exactly_one_Forge_drill_and_replays_it()
    {
        using var root = Root();
        var w = await Build(root);
        var window = await w.Window();
        Assert.Equal(UsageProgrammes.Forge, window.Programme);

        var drill = await w.Consume(window.Id);
        Assert.Equal(w.Pending.OperationId, drill.Id);
        Assert.Equal((TrainingMode.RapidDrill, LearningDomain.SystemDesign), (drill.Mode, drill.RequestedTopic));   // stored, not model input
        Assert.Equal(new TrainingDrillForge(w.Programme.Id, w.Programme.OwnerScope, w.Programme.ConfigurationVersion), drill.Forge);
        Assert.Equal((false, (Guid?)null, false, 1), await w.State());   // consumed (not ended); binding active; one drill

        Assert.Equal(drill.Id, (await w.Consume(window.Id)).Id);            // duplicate replays the same drill
        Assert.Equal(1, (await w.State()).Drills);
        // The active binding keeps admitting Forge windows on the same host and generation.
        Assert.Equal(UsageProgrammes.Forge, (await w.Window(Creating + 2)).Programme);
    }

    public static TheoryData<string> ContinuityBreaks => new() { "skipped-window", "newer-speech" };

    // Continuity lost at consumption: the invalidation commits (the request ends) and no drill is created.
    [Theory]
    [MemberData(nameof(ContinuityBreaks))]
    public async Task A_discontinuous_request_ends_without_a_drill(string kind)
    {
        using var root = Root();
        var w = await Build(root);
        var window = await w.Window();
        long at = Creating + 1;
        if (kind == "newer-speech") await w.Say("actually, never mind"); else at = Creating + 2;
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Consume(window.Id, at));
        Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, error.Code);
        var state = await w.State();
        Assert.Equal((false, true, 0), (state.Pending, state.Ended, state.Drills));
        Assert.False(await w.Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(w.Session)));
    }

    public static TheoryData<string> Refusals => new() { "ordinary-window", "not-continuous", "paused", "active-drill" };

    // Every other refusal commits nothing: the request stays pending, no drill.
    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Other_refusals_leave_the_request_pending_and_create_nothing(string kind)
    {
        using var root = Root();
        var w = await Build(root);
        var window = await w.Window();
        var reservation = window.Id; var continuous = true;
        var drillsBefore = 0;
        switch (kind)
        {
            case "ordinary-window": reservation = Guid.NewGuid(); break;   // not this conversation's admitted Forge window
            case "not-continuous": continuous = false; break;
            case "paused":
                await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id, new(w.Programme.Revision, true));
                break;
            case "active-drill":
                await w.Services.GetRequiredService<TrainingDrillService>().StartAsync(new(Guid.NewGuid(), w.Session, TrainingMode.RapidDrill), default);
                drillsBefore = 1;
                break;
        }
        await Assert.ThrowsAsync<DomainException>(() => w.Consume(reservation, continuous: continuous));
        var state = await w.State();
        Assert.Equal((true, (Guid?)w.Pending.OperationId, false, drillsBefore), state);
    }

    private static async Task<Guid> Capture(World w, string text)
    {
        var id = Guid.NewGuid();
        await w.Services.GetRequiredService<ISessionStore>().UpdateAsync(w.Session, s => s with
            { Messages = [.. s.Messages ?? [], new(id, ChatRoles.User, text, DateTimeOffset.UtcNow)] });
        return id;
    }

    private static Task<ForgePendingStart> Request(World w, Guid utterance, long window) =>
        w.Starts.RequestAsync(new(w.Ticket.Lease, window, true), utterance, TrainingMode.RapidDrill, LearningDomain.SystemDesign);

    // CC1: after consumption, repeating the same original utterance is inert: no pending start, no refreshed continuity, the
    // active binding is untouched, no extra drill, and the next window is still admitted as Forge.
    [Fact]
    public async Task Replaying_a_consumed_request_is_inert()
    {
        using var root = Root();
        var w = await Build(root);
        var drill = await w.Consume((await w.Window()).Id);
        var before = await w.Store.ReadAsync(s => (s.ForgeRealtimeBindings[w.Session], s.UsageReservations.Count, s.ForgePendingStarts.ContainsKey(w.Session)));

        var replay = await Assert.ThrowsAsync<DomainException>(() => Request(w, w.Pending.UtteranceId, 7));
        Assert.Equal(ForgePracticeStart.Consumed, replay.Code);
        Assert.Equal(before, await w.Store.ReadAsync(s => (s.ForgeRealtimeBindings[w.Session], s.UsageReservations.Count, s.ForgePendingStarts.ContainsKey(w.Session))));
        Assert.Equal(1, (await w.State()).Drills);
        Assert.Equal(drill.Id, (await w.Store.ReadAsync(s => s.TrainingDrills.Values.Single(d => d.SessionId == w.Session))).Id);
        Assert.Equal(UsageProgrammes.Forge, (await w.Window(Creating + 2)).Programme);
    }

    // CC2: a missing pending record at consumption is unprovable continuity: the invalidation commits (the known operation ends)
    // and only then refuses; the frozen window accounting is unchanged; the unchanged utterance stays inert and a fresh one starts.
    [Fact]
    public async Task A_missing_pending_record_at_consumption_ends_the_known_request()
    {
        using var root = Root();
        var w = await Build(root);
        var window = await w.Window();
        await w.Store.UpdateAsync(s => s.ForgePendingStarts.Remove(w.Session));
        var accounting = await w.Store.ReadAsync(s => (s.UsageReservations[window.Id], s.ProviderAttempts[window.Id].Outcome));

        var error = await Assert.ThrowsAsync<DomainException>(() => w.Consume(window.Id));
        Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, error.Code);
        Assert.False(await w.Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(w.Session)));
        Assert.Equal(w.Pending.OperationId, await w.Store.ReadAsync(s => s.ForgeEndedStarts[w.Session]));
        Assert.Equal(accounting, await w.Store.ReadAsync(s => (s.UsageReservations[window.Id], s.ProviderAttempts[window.Id].Outcome)));
        Assert.Equal(0, (await w.State()).Drills);

        Assert.Equal(ForgePracticeStart.Ended, (await Assert.ThrowsAsync<DomainException>(() => Request(w, w.Pending.UtteranceId, 7))).Code);
        var fresh = await Request(w, await Capture(w, "Forge practice queues"), 7);
        Assert.NotEqual(w.Pending.OperationId, fresh.OperationId);
    }

    // CC2 with a competing ended marker: an old dangling binding at consumption must not overwrite the newer stopped request's marker.
    [Fact]
    public async Task A_dangling_binding_at_consumption_keeps_the_newer_stopped_requests_marker()
    {
        using var root = Root();
        var w = await Build(root);
        var window = await w.Window();
        var bindingP = await w.Store.ReadAsync(s => s.ForgeRealtimeBindings[w.Session]);
        var q = await Request(w, await Capture(w, "Forge practice queues"), Creating);
        Assert.True(await w.Starts.StopAsync(w.Session));
        await w.Store.UpdateAsync(s => { s.ForgeRealtimeBindings[w.Session] = bindingP; return true; });   // synthetic: P's binding only

        var error = await Assert.ThrowsAsync<DomainException>(() => w.Consume(window.Id));
        Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, error.Code);
        Assert.Equal(q.OperationId, await w.Store.ReadAsync(s => s.ForgeEndedStarts[w.Session]));   // Q's marker survives
        Assert.Equal(ForgePracticeStart.Ended, (await Assert.ThrowsAsync<DomainException>(() => Request(w, q.UtteranceId, 7))).Code);
        Assert.Equal(0, (await w.State()).Drills);
    }
}
