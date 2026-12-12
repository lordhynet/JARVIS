using System.Net;
using Jarvis.Api.Hosting;
using Jarvis.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jarvis.Tests;

/// <summary>ADR 0078 slice 2: the fail-closed hosting role, the retirement marker and the restored-database rule.</summary>
public sealed class HostingRoleTests
{
    private static readonly HostingStateSnapshot Legacy = HostingStateSnapshot.Legacy;
    private static readonly HostingStateSnapshot Restored = new("set-20261212-0400", null);
    private static readonly HostingStateSnapshot Retired = new(null, DateTimeOffset.UnixEpoch);
    private static readonly HostingStateSnapshot RetiredAndRestored = new("set-1", DateTimeOffset.UnixEpoch);

    public static TheoryData<string> InvalidRoles => new() { "isoltaed", "", " ", "  isolated", "isolated ", "Isolated", "AUTHORITATIVE", "true", "none", "authoritative\n" };

    public static TheoryData<string> States => new() { "legacy", "restored", "retired", "retired+restored" };

    private static HostingStateSnapshot State(string name) => name switch
    {
        "legacy" => Legacy, "restored" => Restored, "retired" => Retired, _ => RetiredAndRestored
    };

    [Theory]
    [MemberData(nameof(InvalidRoles))]
    public void A_supplied_invalid_role_refuses_to_start_on_every_database(string role)
    {
        foreach (var state in new[] { Legacy, Restored, Retired, RetiredAndRestored })
        {
            var decision = HostingRoles.DecideRole(role, state);
            Assert.Null(decision.Authority);
            Assert.NotNull(decision.Refusal);
        }
    }

    [Fact]
    public void A_missing_role_keeps_todays_behaviour_only_on_a_legacy_database()
    {
        Assert.Equal(HostingAuthority.Authoritative, HostingRoles.DecideRole(null, Legacy).Authority);
        Assert.Null(HostingRoles.DecideRole(null, Restored).Authority);
        Assert.Null(HostingRoles.DecideRole(null, Retired).Authority);
        Assert.Null(HostingRoles.DecideRole(null, RetiredAndRestored).Authority);
    }

    [Theory]
    [MemberData(nameof(States))]
    public void Isolated_is_always_allowed_and_stays_isolated(string state) =>
        Assert.Equal(HostingAuthority.Isolated, HostingRoles.DecideRole(HostingRoles.Isolated, State(state)).Authority);

    [Fact]
    public void Authoritative_is_granted_only_on_a_legacy_or_promoted_database()
    {
        Assert.Equal(HostingAuthority.Authoritative, HostingRoles.DecideRole(HostingRoles.Authoritative, Legacy).Authority);
        // A restored copy must be promoted (its identity cleared) before it can run as authoritative.
        Assert.Null(HostingRoles.DecideRole(HostingRoles.Authoritative, Restored).Authority);
        // A retired host runs isolated whatever its role says.
        Assert.Equal(HostingAuthority.Isolated, HostingRoles.DecideRole(HostingRoles.Authoritative, Retired).Authority);
        Assert.Equal(HostingAuthority.Isolated, HostingRoles.DecideRole(HostingRoles.Authoritative, RetiredAndRestored).Authority);
    }

    [Fact]
    public void The_mode_is_decided_once_and_is_not_authoritative_before_the_decision()
    {
        var mode = new HostingMode();
        Assert.False(mode.IsAuthoritative);
        mode.Set(HostingAuthority.Authoritative);
        Assert.True(mode.IsAuthoritative);
        Assert.Throws<InvalidOperationException>(() => mode.Set(HostingAuthority.Isolated));
    }

    [Fact]
    public async Task An_isolated_host_answers_health_only_and_starts_no_background_work()
    {
        await using var host = new JarvisApiFactory().WithWebHostBuilder(b => b.UseSetting(HostingRoles.Key, HostingRoles.Isolated));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        TestOwnerManagement.Authorize(client);

        using (var health = await client.GetAsync("/health")) Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        foreach (var path in new[] { "/api/sessions", "/api/devices", "/", "/api/training/questions" })
        {
            using var refused = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        }
        using (var post = await client.PostAsync("/api/voice/prepare", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);

        Assert.False(host.Services.GetRequiredService<HostingMode>().IsAuthoritative);
        var hosted = host.Services.GetServices<IHostedService>().ToList();
        var gated = hosted.OfType<GatedHostedService>().ToList();
        Assert.NotEmpty(gated);
        // Every Core hosted service is wrapped, so none of them started.
        Assert.DoesNotContain(hosted, s => s is not GatedHostedService && s.GetType().Namespace?.StartsWith("Jarvis", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task An_isolated_host_refuses_every_outbound_client_before_any_network_call()
    {
        await using var host = new JarvisApiFactory().WithWebHostBuilder(b => b.UseSetting(HostingRoles.Key, HostingRoles.Isolated));
        using var _ = host.CreateClient();
        var clients = host.Services.GetRequiredService<IHttpClientFactory>();
        foreach (var name in new[] { "providers", "push", "" })
        {
            using var client = clients.CreateClient(name);
            // Port 9 (discard) on loopback: a refusal here must come from the handler, not the network.
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("http://127.0.0.1:9/"));
            Assert.Contains("isolated", error.Message);
        }
    }

    [Fact]
    public async Task The_default_host_stays_authoritative()
    {
        await using var host = new JarvisApiFactory();
        using var client = host.CreateAuthorisedClient();
        using var sessions = await client.GetAsync("/api/sessions");
        Assert.Equal(HttpStatusCode.OK, sessions.StatusCode);
        Assert.True(host.Services.GetRequiredService<HostingMode>().IsAuthoritative);
    }

    [Fact]
    public async Task An_invalid_role_stops_the_host_from_starting()
    {
        await using var host = new JarvisApiFactory().WithWebHostBuilder(b => b.UseSetting(HostingRoles.Key, "isoltaed"));
        Assert.ThrowsAny<Exception>(() => host.CreateClient());
    }

    private static HostingRoleSetting ReadJson(string json) => HostingRoleSetting.Read(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
        .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build());

    public static TheoryData<string> SuppliedInvalidJson => new()
    {
        """{"Hosting":{"Role":null}}""", """{"Hosting":{"Role":{}}}""", """{"Hosting":{"Role":[]}}""", """{"Hosting":{"Role":["isolated"]}}""",
        """{"Hosting":{"Role":{"Value":"authoritative"}}}""", """{"Hosting":{"Role":""}}""", """{"Hosting":{"Role":" "}}""",
        """{"Hosting":{"Role":"Authoritative"}}""", """{"Hosting":{"Role":true}}""", """{"Hosting":{"Role":1}}"""
    };

    [Theory]
    [MemberData(nameof(SuppliedInvalidJson))]
    public void A_supplied_null_object_array_or_invalid_scalar_is_present_and_never_grants_authority(string json)
    {
        var setting = ReadJson(json);
        Assert.True(setting.Present);
        foreach (var state in new[] { Legacy, Restored, Retired, RetiredAndRestored })
            Assert.Null(HostingRoles.Decide(setting, state).Authority);
    }

    [Fact]
    public void Only_true_absence_uses_the_legacy_exception()
    {
        foreach (var json in new[] { "{}", """{"Hosting":{}}""", """{"Hosting":{"Other":"x"}}""" })
        {
            var setting = ReadJson(json);
            Assert.False(setting.Present);
            Assert.Equal(HostingAuthority.Authoritative, HostingRoles.Decide(setting, Legacy).Authority);
            Assert.Null(HostingRoles.Decide(setting, Restored).Authority);
            Assert.Null(HostingRoles.Decide(setting, Retired).Authority);
        }
        Assert.Equal(HostingAuthority.Isolated, HostingRoles.Decide(ReadJson("""{"Hosting":{"Role":"isolated"}}"""), Legacy).Authority);
        Assert.Equal(HostingAuthority.Authoritative, HostingRoles.Decide(ReadJson("""{"Hosting":{"Role":"authoritative"}}"""), Legacy).Authority);
    }

    private sealed class WorkerProbe { public int Disposed; public bool Ran; }

    private sealed class ThrowingWorker(WorkerProbe probe) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            probe.Ran = true;
            await Task.Delay(50, stoppingToken);
            throw new InvalidOperationException("synthetic worker fault");
        }
        public override void Dispose() { Interlocked.Increment(ref probe.Disposed); base.Dispose(); }
    }

    private static (IHost Host, WorkerProbe Probe) GatedHost(HostingAuthority authority, BackgroundServiceExceptionBehavior behavior)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        var probe = new WorkerProbe();
        var mode = new HostingMode(); mode.Set(authority);
        builder.Services.AddSingleton(mode).AddSingleton(probe);
        builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = behavior);
        builder.Services.AddHostedService<ThrowingWorker>();
        GatedHostedService.GateAll(builder.Services);
        return (builder.Build(), probe);
    }

    private static async Task<bool> StopsWithin(IHost host, TimeSpan wait)
    {
        var stopping = new TaskCompletionSource();
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => stopping.TrySetResult());
        await host.StartAsync();
        return await Task.WhenAny(stopping.Task, Task.Delay(wait)) == stopping.Task;
    }

    [Fact]
    public async Task A_gated_worker_fault_still_stops_the_host_under_StopHost_and_disposes_the_worker_once()
    {
        var (host, probe) = GatedHost(HostingAuthority.Authoritative, BackgroundServiceExceptionBehavior.StopHost);
        Assert.True(await StopsWithin(host, TimeSpan.FromSeconds(10)));
        Assert.True(probe.Ran);
        try { await host.StopAsync(); } catch (InvalidOperationException) { }   // the host reports the worker fault on stop, as it does directly
        host.Dispose();
        Assert.Equal(1, probe.Disposed);
    }

    [Fact]
    public async Task A_gated_worker_fault_under_Ignore_keeps_the_host_running()
    {
        var (host, probe) = GatedHost(HostingAuthority.Authoritative, BackgroundServiceExceptionBehavior.Ignore);
        Assert.False(await StopsWithin(host, TimeSpan.FromMilliseconds(600)));
        Assert.True(probe.Ran);
        await host.StopAsync(); host.Dispose();
        Assert.Equal(1, probe.Disposed);
    }

    [Fact]
    public async Task An_isolated_gated_worker_never_runs_and_is_still_disposed_once()
    {
        var (host, probe) = GatedHost(HostingAuthority.Isolated, BackgroundServiceExceptionBehavior.StopHost);
        Assert.False(await StopsWithin(host, TimeSpan.FromMilliseconds(300)));
        Assert.False(probe.Ran);
        await host.StopAsync(); host.Dispose();
        Assert.Equal(1, probe.Disposed);
    }

    [Fact]
    public void Set_identities_are_bounded_and_plain()
    {
        Assert.True(HostingStates.IsSetId("dell-20261212T0400Z.v1"));
        Assert.False(HostingStates.IsSetId(""));
        Assert.False(HostingStates.IsSetId(new string('a', 81)));
        Assert.False(HostingStates.IsSetId("set id"));
        Assert.False(HostingStates.IsSetId("set/../x"));
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task HostingState_marks_clears_retires_and_unretires_and_survives_a_new_context()
    {
        await using var database = await TestDatabase.CreateAsync();
        SessionDbContext Context() => new(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(database.ConnectionString).Options);

        await using (var db = Context()) Assert.Equal(HostingStateSnapshot.Legacy, await HostingStates.ReadAsync(db));

        await using (var db = Context()) Assert.Equal(new HostingStateChange("mark-restored", true, false), await HostingStates.MarkRestoredAsync(db, "set-1", TimeProvider.System));
        await using (var db = Context())
        {
            var state = await HostingStates.ReadAsync(db);
            Assert.True(state.Restored); Assert.False(state.Retired);
            Assert.Null(HostingRoles.DecideRole(HostingRoles.Authoritative, state).Authority);
        }

        await using (var db = Context()) Assert.Equal(new HostingStateChange("clear-restored", false, false), await HostingStates.ClearRestoredAsync(db));
        await using (var db = Context()) Assert.Equal(HostingAuthority.Authoritative, HostingRoles.DecideRole(HostingRoles.Authoritative, await HostingStates.ReadAsync(db)).Authority);

        await using (var db = Context()) Assert.Equal(new HostingStateChange("retire", false, true), await HostingStates.RetireAsync(db, TimeProvider.System));
        await using (var db = Context())
        {
            var retired = await HostingStates.ReadAsync(db);
            Assert.True(retired.Retired);
            // After a restart the retired host still can't regain authority.
            Assert.Equal(HostingAuthority.Isolated, HostingRoles.DecideRole(HostingRoles.Authoritative, retired).Authority);
            Assert.Null(HostingRoles.DecideRole(null, retired).Authority);
        }

        await using (var db = Context()) Assert.Equal(new HostingStateChange("unretire", false, false), await HostingStates.UnretireAsync(db));
        await using (var db = Context())
        {
            Assert.Equal(1, await db.HostingState.CountAsync());
            await Assert.ThrowsAsync<DbUpdateException>(async () =>
            {
                db.HostingState.Add(new HostingStateRow { Id = 2 });
                await db.SaveChangesAsync();
            });
        }
    }
}
