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

    /// <param name="role">The raw configured value; null means the key is absent.</param>
    public static HostingDecision Decide(string? role, HostingStateSnapshot state)
    {
        if (role is not null and not (Isolated or Authoritative))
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

/// <summary>Wraps every Core hosted service: in isolated mode (or before the decision) it never starts.</summary>
public sealed class GatedHostedService(IHostedService inner, HostingMode mode, ILogger<GatedHostedService> log) : IHostedService
{
    private bool _started;
    internal IHostedService Inner => inner;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!mode.IsAuthoritative)
        {
            log.LogInformation("Isolated hosting: {Service} is not started.", inner.GetType().Name);
            return Task.CompletedTask;
        }
        _started = true;
        return inner.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => _started ? inner.StopAsync(cancellationToken) : Task.CompletedTask;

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
