using Jarvis.Persistence;

namespace Jarvis.Api.Hosting;

public enum HostingAuthority { Authoritative, Isolated }

/// <summary>The startup decision: an authority, or a refusal to start with a content-free reason.</summary>
public sealed record HostingDecision(HostingAuthority? Authority, string? Refusal)
{
    public static HostingDecision Allow(HostingAuthority authority) => new(authority, null);
    public static HostingDecision Refuse(string reason) => new(null, reason);
}

/// <summary>
/// ADR 0078 §5: the fail-closed hosting role. Precedence: the retirement marker, then an uncleared restored identity, then the
/// role. A supplied value must be exactly "isolated" or "authoritative" (ordinal); anything else refuses to start on every database.
/// A missing role keeps today's behaviour only on a legacy database (neither restored nor retired).
/// </summary>
public static class HostingRoles
{
    public const string Key = "Hosting:Role";
    public const string Isolated = "isolated", Authoritative = "authoritative";

    /// <summary>Convenience for a plain string: null means the key is absent.</summary>
    public static HostingDecision DecideRole(string? role, HostingStateSnapshot state) => Decide(new HostingRoleSetting(role is not null, role), state);

    public static HostingDecision Decide(HostingRoleSetting setting, HostingStateSnapshot state)
    {
        var role = setting.Value;
        if (setting.Present && role is not (Isolated or Authoritative))
            return HostingDecision.Refuse("Hosting:Role must be exactly \"isolated\" or \"authoritative\".");
        HostingAuthority? supplied = role switch
        {
            Isolated => HostingAuthority.Isolated,
            Authoritative => HostingAuthority.Authoritative,
            _ => null
        };
        if (state.Retired)
            return supplied is null
                ? HostingDecision.Refuse("This database is retired. Set Hosting:Role explicitly; a retired host runs isolated.")
                : HostingDecision.Allow(HostingAuthority.Isolated);
        if (state.Restored)
            return supplied switch
            {
                null => HostingDecision.Refuse("This database is a restored copy. Set Hosting:Role explicitly."),
                HostingAuthority.Authoritative => HostingDecision.Refuse("This database is a restored copy. Clear its restored identity at cutover before running it as authoritative."),
                _ => HostingDecision.Allow(HostingAuthority.Isolated)
            };
        return HostingDecision.Allow(supplied ?? HostingAuthority.Authoritative);
    }
}

/// <summary>
/// E349-2: the raw shape of Hosting:Role. <see cref="Present"/> is true for any supplied form (a string, an explicit JSON null, an
/// empty or non-empty object or array); only true absence from every configuration provider counts as not present.
/// </summary>
public sealed record HostingRoleSetting(bool Present, string? Value)
{
    public static HostingRoleSetting Read(IConfiguration config)
    {
        var section = config.GetSection(HostingRoles.Key);
        if (section.GetChildren().Any()) return new(true, null);                 // an object or array is never a valid role
        var present = config is IConfigurationRoot root
            ? root.Providers.Any(p => p.TryGet(HostingRoles.Key, out _))          // a JSON null or empty object/array is a key with a null value
            : section.Value is not null;
        return new(present, section.Value);
    }
}

/// <summary>The decided authority, set once at startup before any hosted service or request runs.</summary>
public sealed class HostingMode
{
    private int _set;
    public HostingAuthority Authority { get; private set; } = HostingAuthority.Isolated;
    public bool IsAuthoritative => Volatile.Read(ref _set) == 1 && Authority == HostingAuthority.Authoritative;

    public void Set(HostingAuthority authority)
    {
        if (Interlocked.Exchange(ref _set, 1) == 1) throw new InvalidOperationException("The hosting authority is decided once at startup.");
        Authority = authority;
    }
}

/// <summary>
/// Wraps every Core hosted service. It is itself a <see cref="BackgroundService"/>, so the Generic Host keeps supervising it: an
/// inner worker's asynchronous fault surfaces through this ExecuteTask and the configured BackgroundServiceExceptionBehavior
/// (StopHost) still applies. In isolated mode (or before the decision) the inner service never starts. The wrapper owns the inner
/// instance it was given and disposes it exactly once.
/// </summary>
public sealed class GatedHostedService(IHostedService inner, HostingMode mode, ILogger<GatedHostedService> log) : BackgroundService, IAsyncDisposable
{
    private int _started, _disposed;
    internal IHostedService Inner => inner;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!mode.IsAuthoritative)
        {
            log.LogInformation("Isolated hosting: {Service} is not started.", inner.GetType().Name);
            return;
        }
        Volatile.Write(ref _started, 1);
        await inner.StartAsync(stoppingToken);
        // A BackgroundService's work runs after StartAsync returns; await it so its fault reaches the host's supervision.
        if (inner is BackgroundService { ExecuteTask: { } running }) await running;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { if (Volatile.Read(ref _started) == 1) await inner.StopAsync(cancellationToken); }
        finally { await base.StopAsync(cancellationToken); }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        base.Dispose();
        if (inner is IDisposable disposable) disposable.Dispose();
        else if (inner is IAsyncDisposable asyncDisposable) asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        base.Dispose();
        if (inner is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
        else if (inner is IDisposable disposable) disposable.Dispose();
    }

    /// <summary>Replaces each Jarvis hosted-service registration with a gated one. Call after every AddHostedService.</summary>
    public static void GateAll(IServiceCollection services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var d = services[i];
            if (d.ServiceType != typeof(IHostedService) || d.ImplementationType is not { } type ||
                type.Namespace?.StartsWith("Jarvis", StringComparison.Ordinal) != true) continue;
            services[i] = ServiceDescriptor.Singleton<IHostedService>(sp => new GatedHostedService(
                (IHostedService)ActivatorUtilities.CreateInstance(sp, type), sp.GetRequiredService<HostingMode>(),
                sp.GetRequiredService<ILogger<GatedHostedService>>()));
        }
    }
}

/// <summary>
/// Defence in depth for every <see cref="IHttpClientFactory"/> client (providers, push, FX, travel, Home Assistant): an isolated
/// or undecided host refuses the outbound request before any network I/O, so no paid or external call can leave it.
/// </summary>
public sealed class IsolatedOutboundHandler(HostingMode mode) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        mode.IsAuthoritative ? base.SendAsync(request, cancellationToken)
            : throw new InvalidOperationException("This JARVIS instance is isolated. Outbound calls are refused.");
}

/// <summary>In isolated mode every request except the two health reads is refused before authentication or any handler.</summary>
public sealed class IsolatedHostingMiddleware(RequestDelegate next, HostingMode mode)
{
    public static readonly string[] OpenPaths = ["/health", "/health/ready"];

    public async Task InvokeAsync(HttpContext context)
    {
        if (mode.IsAuthoritative || (HttpMethods.IsGet(context.Request.Method) && OpenPaths.Contains(context.Request.Path.Value, StringComparer.Ordinal)))
        {
            await next(context);
            return;
        }
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "This JARVIS instance is isolated. Only health reads are available." });
    }
}
