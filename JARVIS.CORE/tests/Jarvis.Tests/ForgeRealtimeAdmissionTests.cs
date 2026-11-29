using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Desired Forge binding and window admission inside one composite transaction. Synthetic programme and limits; no provider.
public sealed class ForgeRealtimeAdmissionTests
{
    private static readonly BudgetLimits Limits = new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5);

    private sealed record World(IServiceProvider Services, Guid Session, ForgeProgramme Programme)
    {
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public ForgeRealtimeAdmission Admission => Services.GetRequiredService<ForgeRealtimeAdmission>();
        public Task<UsageReservation> Admit(Guid id, string? programme = UsageProgrammes.Forge) =>
            Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => ForgeRealtimeAdmission.AdmitWindowAsync(w,
                Services.GetRequiredService<IForgeAvailability>(), Session,
                new(id, Session, "fixture", 0.01m, Limits, UsageLane.Voice, ProviderIds.OpenAi, null, null, null, programme)));
        public Task<bool> Reserved(Guid id) => Store.ReadAsync(s => s.UsageReservations.ContainsKey(id) || s.GbpCommitments.ContainsKey(id));
    }

    private static async Task<World> Build(ProviderFactory root)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting("Forge:Enabled", "true")).Services;
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        return new(services, Guid.NewGuid(), programme);
    }

    [Fact]
    public async Task Binding_records_the_owner_authorised_programme_and_is_idempotent()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        var binding = await w.Admission.BindAsync(w.Session, w.Programme.Id);
        Assert.Equal((w.Programme.Id, ForgeProgrammePolicy.OwnerScope, w.Programme.ConfigurationVersion), (binding.ProgrammeId, binding.OwnerScope, binding.ConfigurationVersion));
        Assert.Equal(binding, await w.Admission.BindAsync(w.Session, w.Programme.Id));
        Assert.True(await w.Admission.ClearAsync(w.Session)); Assert.False(await w.Admission.ClearAsync(w.Session));
    }

    [Fact]
    public async Task A_current_binding_admits_a_Forge_attributed_window_in_one_transaction()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root); await w.Admission.BindAsync(w.Session, w.Programme.Id);
        var id = Guid.NewGuid();
        var reservation = await w.Admit(id);
        Assert.Equal(UsageProgrammes.Forge, reservation.Programme);
        Assert.True(await w.Reserved(id));
    }

    public static TheoryData<string> Refusals => new() { "paused", "deleted", "configuration", "disabled", "unbound", "global-request" };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_programme_change_committed_before_admission_refuses_it_and_writes_nothing(string change)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root); await w.Admission.BindAsync(w.Session, w.Programme.Id);
        var programmes = w.Services.GetRequiredService<ForgeProgrammeService>();
        switch (change)
        {
            case "paused": await programmes.PauseAsync(w.Programme.Id, new(w.Programme.Revision, true)); break;
            case "deleted": Assert.True(await programmes.DeleteAsync(w.Programme.Id, w.Programme.Revision)); break;
            case "configuration": await w.Store.UpdateAsync(s => { s.ForgeRealtimeBindings[w.Session] = s.ForgeRealtimeBindings[w.Session] with { ConfigurationVersion = 2 }; return true; }); break;
            case "disabled": w.Services.GetRequiredService<IConfiguration>()["Forge:Enabled"] = "false"; break;
            case "unbound": await w.Admission.ClearAsync(w.Session); break;
        }
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<DomainException>(() => w.Admit(id, change == "global-request" ? null : UsageProgrammes.Forge));
        Assert.False(await w.Reserved(id));
        if (change == "deleted") Assert.False(await w.Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(w.Session)));
        if (change == "disabled")
        {
            // Records are retained while disabled, and re-enabling resurrects no admitted work.
            Assert.True(await w.Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(w.Session)));
            w.Services.GetRequiredService<IConfiguration>()["Forge:Enabled"] = "true";
            Assert.False(await w.Reserved(id));
        }
    }

    [Fact]
    public async Task A_paused_or_retired_target_cannot_be_bound()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root);
        await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id, new(w.Programme.Revision, true));
        await Assert.ThrowsAsync<DomainException>(() => w.Admission.BindAsync(w.Session, w.Programme.Id));
        var retired = Guid.NewGuid();
        await w.Store.UpdateAsync(s => s.RetiredSessions.Add(retired));
        await Assert.ThrowsAsync<DomainException>(() => w.Admission.BindAsync(retired, w.Programme.Id));
        Assert.Empty(await w.Store.ReadAsync(s => s.ForgeRealtimeBindings));
    }

    private static async Task<(World World, AudioLease Lease)> BoundWithLease(ProviderFactory root)
    {
        var w = await Build(root);
        var ticket = await LockedVoiceBoundaryTests.StartAsync(w.Services, locked: false);
        var bound = w with { Session = ticket.Lease.SessionId };
        await bound.Admission.BindAsync(bound.Session, bound.Programme.Id);
        return (bound, ticket.Lease);
    }

    [Fact]
    public async Task A_device_locked_after_binding_refuses_admission_and_writes_nothing()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (w, lease) = await BoundWithLease(root);
        var unlocked = Guid.NewGuid();
        await w.Admit(unlocked);   // control: the same bound, unlocked conversation is admitted
        Assert.True(await w.Reserved(unlocked));
        Assert.True((await w.Services.GetRequiredService<AudioOwnership>().RenewAsync(lease, default, locked: true)).Locked);
        var id = Guid.NewGuid();
        Assert.Equal(403, (await Assert.ThrowsAsync<DomainException>(() => w.Admit(id))).StatusCode);
        Assert.False(await w.Reserved(id)); Assert.False(await w.Store.ReadAsync(s => s.ProviderAttempts.ContainsKey(id)));
        Assert.True(await w.Store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(w.Session)));   // binding and accounting kept
        Assert.True(await w.Reserved(unlocked));
    }

    [Fact]
    public async Task A_reservation_for_another_conversation_is_refused_and_writes_nothing()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (w, _) = await BoundWithLease(root);
        var other = Guid.NewGuid(); var id = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(x =>
            ForgeRealtimeAdmission.AdmitWindowAsync(x, w.Services.GetRequiredService<IForgeAvailability>(), w.Session,
                new(id, other, "fixture", 0.01m, Limits, UsageLane.Voice, ProviderIds.OpenAi, null, null, null, UsageProgrammes.Forge))));
        Assert.Equal(409, error.StatusCode);
        Assert.False(await w.Reserved(id)); Assert.False(await w.Store.ReadAsync(s => s.ProviderAttempts.ContainsKey(id)));
        var matching = Guid.NewGuid();
        await w.Admit(matching);   // control: the matching conversation commits once
        Assert.Equal(1, await w.Store.ReadAsync(s => s.UsageReservations.Values.Count(r => r.Id == matching && r.RunId == w.Session)));
    }

    private static Task<bool> Dispatchable(World w, Guid reservation) =>
        w.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async x =>
        {
            await ForgeRealtimeAdmission.RequireDispatchableAsync(x, w.Services.GetRequiredService<IForgeAvailability>(), reservation);
            return true;
        });

    private static async Task<Guid> GlobalCandidate(World w)
    {
        var id = Guid.NewGuid();
        await w.Services.GetRequiredService<UsageBudget>().ReserveAsync(id, w.Session, "fixture", 0.01m, Limits, default, UsageLane.Voice, ProviderIds.OpenAi);
        return id;
    }

    private static async Task<string?> Refusal(Func<Task> attempt)
    {
        var error = await Assert.ThrowsAsync<DomainException>(attempt);
        return error.Code;
    }

    [Fact]
    public async Task An_admitted_Forge_candidate_and_a_global_candidate_without_Forge_are_dispatchable()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (w, _) = await BoundWithLease(root);
        var forge = Guid.NewGuid(); await w.Admit(forge);
        Assert.True(await Dispatchable(w, forge));
        Assert.Equal(w.Programme.Id, await w.Store.ReadAsync(s => s.ForgeWindowAttributions[forge].ProgrammeId));
        await w.Admission.ClearAsync(w.Session);
        Assert.True(await Dispatchable(w, await GlobalCandidate(w)));
    }

    [Fact]
    public async Task A_global_candidate_prepared_before_Forge_started_cannot_start_and_keeps_its_label()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (w, _) = await BoundWithLease(root);
        await w.Admission.ClearAsync(w.Session);
        var global = await GlobalCandidate(w);
        await w.Admission.BindAsync(w.Session, w.Programme.Id);   // Forge starts before rollover
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, await Refusal(() => Dispatchable(w, global)));
        Assert.Null(await w.Store.ReadAsync(s => s.UsageReservations[global].Programme));
    }

    [Fact]
    public async Task A_Forge_candidate_prepared_before_Forge_stopped_cannot_start_and_keeps_its_label()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (w, _) = await BoundWithLease(root);
        var forge = Guid.NewGuid(); await w.Admit(forge);
        await w.Admission.ClearAsync(w.Session);   // Forge stops before rollover
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, await Refusal(() => Dispatchable(w, forge)));
        Assert.Equal(UsageProgrammes.Forge, await w.Store.ReadAsync(s => s.UsageReservations[forge].Programme));
    }

    public static TheoryData<string> ChangesBeforeActivation => new() { "paused", "deleted", "configuration", "disabled", "locked", "rebound-other" };

    [Theory]
    [MemberData(nameof(ChangesBeforeActivation))]
    public async Task A_change_after_preparing_a_Forge_window_refuses_its_activation_without_relabelling(string change)
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (w, lease) = await BoundWithLease(root);
        var forge = Guid.NewGuid(); await w.Admit(forge);
        var programmes = w.Services.GetRequiredService<ForgeProgrammeService>();
        switch (change)
        {
            case "paused": await programmes.PauseAsync(w.Programme.Id, new(w.Programme.Revision, true)); break;
            case "deleted": await programmes.DeleteAsync(w.Programme.Id, w.Programme.Revision); break;
            case "configuration": await w.Store.UpdateAsync(s => { s.ForgeRealtimeBindings[w.Session] = s.ForgeRealtimeBindings[w.Session] with { ConfigurationVersion = 2 }; return true; }); break;
            case "disabled": w.Services.GetRequiredService<IConfiguration>()["Forge:Enabled"] = "false"; break;
            case "locked": await w.Services.GetRequiredService<AudioOwnership>().RenewAsync(lease, default, locked: true); break;
            default:
                var other = await programmes.CreateAsync(new(Guid.NewGuid(), ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"),
                    ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
                await w.Admission.BindAsync(w.Session, other.Id); break;
        }
        await Assert.ThrowsAsync<DomainException>(() => Dispatchable(w, forge));
        Assert.Equal(UsageProgrammes.Forge, await w.Store.ReadAsync(s => s.UsageReservations[forge].Programme));
        Assert.True(await w.Reserved(forge));   // the hold is kept; discarding an undispatched candidate is the caller's next step
    }

    [Fact]
    public async Task Retention_removes_a_retired_conversation_s_binding_and_frozen_window_attributions()
    {
        using var root = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var w = await Build(root); var now = DateTimeOffset.UtcNow;
        var old = w with { Session = Guid.NewGuid() };
        await w.Services.GetRequiredService<Jarvis.Orchestrator.Sessions.ISessionStore>().AddAsync(new(old.Session, ActivityType.General, "Old practice",
            SessionStatus.Ended, null, null, now.AddDays(-30), now.AddDays(-30), []));
        await old.Admission.BindAsync(old.Session, old.Programme.Id);
        var forge = Guid.NewGuid(); await old.Admit(forge);
        var privacy = w.Services.GetRequiredService<IPrivacyStore>(); var policy = new RetentionPolicy(Enabled: true, SessionDays: 7);
        var preview = await privacy.PreviewAsync(policy, now);
        await privacy.RetainAsync(new(Guid.NewGuid(), now, preview.PolicyFingerprint, PrivacyData.RetentionPhrase), policy, now);
        Assert.False(await w.Store.ReadAsync(s => s.ForgeWindowAttributions.ContainsKey(forge) || s.ForgeRealtimeBindings.ContainsKey(old.Session)));
    }
}


public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Forge_window_admission_reserves_atomically_and_a_committed_pause_refuses_it()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var root = new PostgresApiFactory(database.ConnectionString);
        using var host = root.WithWebHostBuilder(b => b.UseSetting("Forge:Enabled", "true"));
        var services = host.Services; var session = Guid.NewGuid();
        var programmes = services.GetRequiredService<ForgeProgrammeService>();
        var programme = await programmes.CreateAsync(new(Guid.NewGuid(), ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"),
            ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        await services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(session, programme.Id);
        var limits = new BudgetLimits(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5);
        Task<UsageReservation> Admit(Guid id) => services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => ForgeRealtimeAdmission.AdmitWindowAsync(w,
            services.GetRequiredService<IForgeAvailability>(), session,
            new(id, session, "fixture", 0.01m, limits, UsageLane.Voice, ProviderIds.OpenAi, null, null, null, UsageProgrammes.Forge)));
        var admitted = Guid.NewGuid(); var refused = Guid.NewGuid(); var store = services.GetRequiredService<IRuntimeStore>();
        await Admit(admitted);
        Assert.True(await store.ReadAsync(s => s.UsageReservations[admitted].Programme == UsageProgrammes.Forge && s.ForgeRealtimeBindings.ContainsKey(session)));
        await programmes.PauseAsync(programme.Id, new(programme.Revision, true));
        await Assert.ThrowsAsync<DomainException>(() => Admit(refused));
        Assert.False(await store.ReadAsync(s => s.UsageReservations.ContainsKey(refused) || s.GbpCommitments.ContainsKey(refused)));
    }
}
