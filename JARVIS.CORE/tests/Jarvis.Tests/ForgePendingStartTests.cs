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

// VC1/VC3: an explicit "Forge practice" request, authorised by Core from the trusted captured utterance, records a content-free
// pending start and a pending-owned binding in one transaction. Stop clears both. No drill, no reservation, no provider.
public sealed class ForgePendingStartTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    internal sealed record World(IServiceProvider Services, VoiceTicket Ticket)
    {
        public Guid Session => Ticket.Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public ForgePracticeStart Starts => Services.GetRequiredService<ForgePracticeStart>();
        public ForgeVoiceContext Context(bool continuous = true) => new(Ticket.Lease, 3, continuous);
        public async Task<Guid> Say(string text, bool restricted = false)
        {
            var id = Guid.NewGuid();
            await Services.GetRequiredService<ISessionStore>().UpdateAsync(Session, s => s with
                { Messages = [.. s.Messages ?? [], new(id, ChatRoles.User, text, DateTimeOffset.UtcNow, Restricted: restricted)] });
            return id;
        }
        public Task<ForgePendingStart> Request(Guid utterance, bool continuous = true) =>
            Starts.RequestAsync(Context(continuous), utterance, TrainingMode.ArchitectureChallenge, LearningDomain.SystemDesign);
        public Task<(bool Pending, bool Bound)> State() => Store.ReadAsync(s => (s.ForgePendingStarts.ContainsKey(Session), s.ForgeRealtimeBindings.ContainsKey(Session)));
        public Task<ForgeProgramme> Programme() => Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
    }

    private static async Task<World> Build(ProviderFactory root, int programmes = 1)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting(ConfigKeys.ForgeEnabled, "true")).Services;
        var w = new World(services, await LockedVoiceBoundaryTests.StartAsync(services, locked: false));
        for (var i = 0; i < programmes; i++) await w.Programme();
        return w;
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));

    [Theory]
    [InlineData("Forge practice system design", true)]
    [InlineData("let's do forge   PRACTISE on caching", true)]
    [InlineData("practise system design", false)]
    [InlineData("forge ahead and practice", false)]
    [InlineData("forgepractice", false)]
    public void Only_the_explicit_phrase_is_a_Forge_request(string text, bool expected) =>
        Assert.Equal(expected, ForgePracticeStart.IsExplicit(text));

    [Fact]
    public async Task An_explicit_request_records_a_content_free_pending_start_and_a_pending_owned_binding_and_nothing_paid()
    {
        using var root = Root();
        var w = await Build(root);
        var programme = (await w.Services.GetRequiredService<IForgeProgrammeReader>().ListAsync(ForgeProgrammePolicy.OwnerScope)).Single();
        var utterance = await w.Say("Forge practice system design");
        var pending = await w.Request(utterance);

        Assert.Equal(VoicePracticeService.Operation("start", w.Session, utterance), pending.OperationId);
        Assert.Equal((programme.Id, programme.ConfigurationVersion, w.Ticket.Lease.Fence, w.Ticket.Lease.DeviceId, 3L),
            (pending.ProgrammeId, pending.ConfigurationVersion, pending.LeaseFence, pending.DeviceId, pending.CreatingWindow));
        Assert.NotEqual(Guid.Empty, pending.AvailabilityHost);
        var saved = await w.Store.ReadAsync(s => (s.ForgePendingStarts[w.Session], s.ForgeRealtimeBindings[w.Session], s.TrainingDrills.Count,
            s.UsageReservations.Count, s.ProviderAttempts.Count));
        Assert.Equal(pending, saved.Item1);
        Assert.Equal(pending.OperationId, saved.Item2.PendingOperationId);
        Assert.Equal((pending.AvailabilityHost, pending.AvailabilityGeneration), (saved.Item2.AvailabilityHost, saved.Item2.AvailabilityGeneration));
        Assert.Equal((0, 0, 0), (saved.Item3, saved.Item4, saved.Item5));
        // Identifiers and enums only: no captured text. Language is a locale identifier, and nothing sets it yet.
        Assert.DoesNotContain(typeof(ForgePendingStart).GetProperties(), p => p.PropertyType == typeof(string) && p.Name is not ("OwnerScope" or "DeviceId" or "Language"));
        Assert.Null(pending.Language);
        Assert.DoesNotContain("Language", System.Text.Json.JsonSerializer.Serialize(pending));   // omitted when null, so the stored form is unchanged
        // Replaying the same request returns the same pending start.
        Assert.Equal(pending, await w.Request(utterance));
    }

    public static TheoryData<string> Refusals => new()
    {
        "plain-practise", "not-latest", "restricted", "forged-id", "not-continuous", "no-programme", "two-programmes",
        "paused-only", "lease-replaced", "locked", "retired", "private-interview", "forge-disabled"
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_request_without_current_explicit_authority_refuses_and_writes_nothing(string kind)
    {
        using var root = Root();
        var w = await Build(root, programmes: kind switch { "no-programme" => 0, "two-programmes" => 2, _ => 1 });
        var utterance = await w.Say(kind == "plain-practise" ? "practise system design" : "Forge practice system design", restricted: kind == "restricted");
        var context = w.Context(continuous: kind != "not-continuous");
        switch (kind)
        {
            case "not-latest": await w.Say("actually, something else"); break;
            case "forged-id": utterance = Guid.NewGuid(); break;
            case "paused-only":
                var only = (await w.Services.GetRequiredService<IForgeProgrammeReader>().ListAsync(ForgeProgrammePolicy.OwnerScope)).Single();
                await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(only.Id, new(only.Revision, true));
                break;
            case "lease-replaced": await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Fence = s.AudioLease.Fence + 1 }; return true; }); break;
            case "locked": await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Locked = true }; return true; }); break;
            case "retired": await w.Store.UpdateAsync(s => s.RetiredSessions.Add(w.Session)); break;
            case "private-interview": await w.Store.UpdateAsync(s => { var id = Guid.NewGuid(); s.VoiceCoachings[id] = new(id, w.Session, "private-recording", null, null, null, Guid.NewGuid(), DateTimeOffset.UtcNow) { SourceRecordingId = Guid.NewGuid() }; return true; }); break;
        }
        var starts = w.Starts;
        if (kind == "forge-disabled")
        {
            var disabled = root.WithWebHostBuilder(b => b.UseSetting(ConfigKeys.ForgeEnabled, "false")).Services;
            starts = new ForgePracticeStart(disabled.GetRequiredService<ICoreTransaction>(), disabled.GetRequiredService<IForgeAvailability>(), TimeProvider.System);
            w = w with { Services = disabled };
        }
        var error = await Assert.ThrowsAsync<DomainException>(() => starts.RequestAsync(context, utterance, TrainingMode.ArchitectureChallenge, LearningDomain.SystemDesign));
        Assert.Contains(kind switch
        {
            "plain-practise" => "Say \"Forge practice\"", "not-latest" or "restricted" or "forged-id" => "latest unrestricted captured",
            "not-continuous" => "continuous voice", "no-programme" or "paused-only" => "no active Forge programme", "two-programmes" => "More than one",
            "lease-replaced" => "lease expired", "locked" => "Unlock", "retired" => "retired", "private-interview" => "private interview", _ => "Forge"
        }, error.Message);
        if (kind == "forge-disabled") Assert.Equal(404, error.StatusCode);
        Assert.Equal((false, false), await w.State());
    }

    [Fact]
    public async Task A_newer_explicit_request_supersedes_the_older_pending_start()
    {
        using var root = Root();
        var w = await Build(root);
        var first = await w.Request(await w.Say("Forge practice caching"));
        var second = await w.Request(await w.Say("Forge practice queues"));
        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.Equal(second, await w.Store.ReadAsync(s => s.ForgePendingStarts[w.Session]));
        Assert.Equal(second.OperationId, await w.Store.ReadAsync(s => s.ForgeRealtimeBindings[w.Session].PendingOperationId));
    }

    public static TheoryData<string> Endings => new() { "stop", "fallback", "delete" };

    // PS2: once a request ends (stop, fallback invalidation, programme delete), repeating the same captured utterance never
    // queues or binds again and never refreshes its continuity; a new explicit capture starts normally.
    [Theory]
    [MemberData(nameof(Endings))]
    public async Task An_ended_request_is_never_resurrected_by_repeating_its_utterance_but_a_new_request_starts(string ending)
    {
        using var root = Root();
        var w = await Build(root);
        var u1 = await w.Say("Forge practice system design");
        var first = await w.Request(u1);
        switch (ending)
        {
            case "stop": Assert.True(await w.Starts.StopAsync(w.Session)); break;
            case "fallback":
                await w.Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), w.Session, Route.Model, 0.01m,
                    new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default);
                break;
            default:
                var programme = (await w.Services.GetRequiredService<IForgeProgrammeReader>().ListAsync(ForgeProgrammePolicy.OwnerScope)).Single();
                Assert.True(await w.Services.GetRequiredService<ForgeProgrammeService>().DeleteAsync(programme.Id, programme.Revision));
                await w.Programme();   // so only the ended request, not a missing programme, can refuse the repeat
                break;
        }
        Assert.Equal((false, false), await w.State());
        Assert.Equal(first.OperationId, await w.Store.ReadAsync(s => s.ForgeEndedStarts[w.Session]));

        var error = await Assert.ThrowsAsync<DomainException>(() => w.Starts.RequestAsync(new(w.Ticket.Lease, 7, true), u1,
            TrainingMode.ArchitectureChallenge, LearningDomain.SystemDesign));
        Assert.Equal(ForgePracticeStart.Ended, error.Code);
        Assert.Equal((false, false), await w.State());

        var second = await w.Request(await w.Say("Forge practice queues"));
        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.Equal((true, true), await w.State());
    }

    [Fact]
    public async Task Stop_clears_a_pending_only_start_and_its_binding_and_is_idempotent()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Request(await w.Say("Forge practice system design"));
        Assert.True(await w.Starts.StopAsync(w.Session));
        Assert.Equal((false, false), await w.State());
        Assert.False(await w.Starts.StopAsync(w.Session));
    }

    // Until pending continuity is proven (the consumption slice), a pending-owned binding never admits paid Forge work: the
    // reservation falls back to an ordinary window and invalidates the binding and the pending start it owns, together.
    [Fact]
    public async Task A_pending_owned_binding_falls_back_to_an_ordinary_window_and_clears_both_records()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Request(await w.Say("Forge practice system design"));
        var grant = await w.Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), w.Session, Route.Model, 0.01m,
            new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default);
        Assert.Null(grant.Reservation.Programme);
        Assert.Equal(ForgeRealtimeAdmission.ContinuityLost, grant.ForgeFallback);
        Assert.Equal((false, false), await w.State());
    }

    [Fact]
    public async Task Invalidation_never_clears_a_newer_pending_start()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Request(await w.Say("Forge practice caching"));
        var stale = await w.Store.ReadAsync(s => s.ForgeRealtimeBindings[w.Session]);
        var newer = await w.Request(await w.Say("Forge practice queues"));
        Assert.False(await w.Store.UpdateAsync(s => ForgeRealtimeAdmission.Invalidate(s, stale)));
        Assert.Equal(newer, await w.Store.ReadAsync(s => s.ForgePendingStarts[w.Session]));
        Assert.Equal((true, true), await w.State());
    }

    [Fact]
    public async Task Programme_delete_and_retention_retirement_clear_the_pending_start()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Request(await w.Say("Forge practice system design"));
        var programme = (await w.Services.GetRequiredService<IForgeProgrammeReader>().ListAsync(ForgeProgrammePolicy.OwnerScope)).Single();
        Assert.True(await w.Services.GetRequiredService<ForgeProgrammeService>().DeleteAsync(programme.Id, programme.Revision));
        Assert.Equal((false, false), await w.State());

        var retired = await Build(root);
        await retired.Request(await retired.Say("Forge practice system design"));
        await retired.Store.UpdateAsync(s => { PrivacyData.RetainRuntime(s, new RetentionPolicy(Enabled: true), DateTimeOffset.UtcNow, new([retired.Session], [], [], [], [], [], [], [], [], [])); return true; });
        Assert.Equal((false, false), await retired.State());
    }

}public sealed partial class PostgresSessionTests{
    // PostgreSQL: the single active programme is resolved by the composite transaction's own read, the pending start and binding
    // commit together, a second active programme refuses with no write, and delete clears the pending start.
    [PostgresFact]
    public async Task Postgres_request_resolves_the_single_active_programme_in_the_transaction_and_delete_clears_it()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var root = new PostgresApiFactory(database.ConnectionString);
        using var host = root.WithWebHostBuilder(b => b.UseSetting(ConfigKeys.ForgeEnabled, "true"));
        var w = new ForgePendingStartTests.World(host.Services, await LockedVoiceBoundaryTests.StartAsync(host.Services, locked: false));
        var programme = await w.Programme();
        var pending = await w.Request(await w.Say("Forge practice system design"));
        Assert.Equal(programme.Id, pending.ProgrammeId);
        Assert.Equal((true, true), await w.State());
        Assert.True(await w.Starts.StopAsync(w.Session));

        await w.Programme();
        // The stopped request has ended (PS2): its utterance can never restart, even on PostgreSQL.
        Assert.Equal(ForgePracticeStart.Ended, (await Assert.ThrowsAsync<DomainException>(() => w.Request(pending.UtteranceId))).Code);
        var fresh = await w.Say("Forge practice system design again");
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Request(fresh));
        Assert.Contains("More than one", error.Message);
        Assert.Equal((false, false), await w.State());

        var reader = host.Services.GetRequiredService<IForgeProgrammeReader>();
        var second = (await reader.ListAsync(ForgeProgrammePolicy.OwnerScope)).Single(p => p.Id != programme.Id);
        await host.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(second.Id, new(second.Revision, true));
        await w.Request(fresh);
        Assert.Equal((true, true), await w.State());
        Assert.True(await host.Services.GetRequiredService<ForgeProgrammeService>().DeleteAsync(programme.Id, programme.Revision));
        Assert.Equal((false, false), await w.State());
    }

    // PS3: the PostgreSQL live-programme read sees writes staged earlier in the same composite transaction, like memory.
    [PostgresFact]
    public async Task Postgres_live_programme_read_includes_staged_additions_and_excludes_staged_deletions()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var root = new PostgresApiFactory(database.ConnectionString);
        using var host = root.WithWebHostBuilder(b => b.UseSetting(ConfigKeys.ForgeEnabled, "true"));
        var committed = await host.Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var staged = committed with { Id = Guid.NewGuid() };
        var seen = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async writes =>
        {
            var before = (await writes.ReadLiveForgeProgrammesAsync(ForgeProgrammePolicy.OwnerScope)).Select(p => p.Id).ToHashSet();
            await writes.SaveForgeProgrammeAsync(staged);
            await writes.SaveForgeProgrammeAsync(committed with { DeletedAt = committed.UpdatedAt, Paused = true, Revision = committed.Revision + 1 });
            var after = (await writes.ReadLiveForgeProgrammesAsync(ForgeProgrammePolicy.OwnerScope)).Select(p => p.Id).ToHashSet();
            return (before, after);
        });
        Assert.Equal([committed.Id], seen.before);
        Assert.Equal([staged.Id], seen.after);
    }
}
