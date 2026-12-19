using System.Security.Claims;
using System.Text.Encodings.Web;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Jarvis.Api.Security;

public static class CorePolicies
{
    public const string Scheme = "JarvisCore";
    public const string Owner = "CoreOwner";
    public const string Companion = "CoreCompanion";
    public const string OwnerOrCompanion = "CoreOwnerOrCompanion";
    public const string PrivacyManage = "CoreOwnerStepUp:privacy.manage";
    public const string DeviceManage = "CoreOwnerStepUp:device.manage";
    public const string DeviceVerify = "CoreOwnerStepUp:device.verify";
    public const string DeviceGrants = "CoreOwnerStepUp:" + DeviceGrantService.ManageScope;
    public const string DeviceCommandConfirm = "CoreOwnerStepUp:" + DeviceCommandService.ConfirmScope;
    public const string ToolConfirm = "CoreOwnerStepUp:" + ToolService.ConfirmScope;
    public const string DomainManage = "CoreOwnerStepUp:domain.manage";
    public const string IntelligenceEvaluate = "CoreOwnerStepUp:" + Jarvis.Orchestrator.Intelligence.IntelligenceEvaluation.ManageScope;
    public const string BudgetManage = "CoreOwnerStepUp:budget.manage";
    // Personal Engineering Lab: the owner, or an Android device with a current Lab grant for its presented credential (ADR 0042).
    public const string LabDevice = "CoreLabDevice";
    // Fetching a Lab source page (ADR 0047): owner step-up, because it causes outbound network use and storage.
    public const string LabIngestionFetch = "CoreOwnerStepUp:" + Jarvis.Api.Ingestion.LabIngestionService.FetchScope;
    // Asking for a lesson from a stored page (ADR 0048): owner step-up with its own scope, because it spends money.
    public const string LabDerive = "CoreOwnerStepUp:" + Jarvis.Api.Ingestion.LabDerivationService.DeriveScope;
    // Setting, replacing, disabling, re-enabling or removing the Lab-sources PIN (ADR 0046): owner step-up in the browser only.
    public const string LabSourcePinManage = "CoreOwnerStepUp:" + Jarvis.Orchestrator.Lab.LabSourcePin.ManageScope;
    // Connecting, checking and disconnecting Gmail accounts (ADR 0094 §2): owner step-up with its own scope.
    public const string MailManage = "CoreOwnerStepUp:" + Jarvis.Orchestrator.Mail.MailAccountService.ManageScope;
}

/// <summary>Turns the identity validated by ApiKeyMiddleware into the principal used by endpoint policies.</summary>
public sealed class JarvisItemAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.Items[ApiKeyMiddleware.ActorItem] is not CoreActor actor)
            return Task.FromResult(AuthenticateResult.NoResult());

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, actor.SubjectId),
            new("jarvis_actor", actor.DeviceId is null || actor.IsOwnerBrowser ? "owner" : "companion")
        };
        if (actor.DeviceId is not null) claims.Add(new("jarvis_device_id", actor.DeviceId));
        if (Context.Items[ApiKeyMiddleware.FingerprintItem] is string fingerprint)
            claims.Add(new("jarvis_credential_fingerprint", fingerprint));
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

public sealed record JarvisActorRequirement(string Actor) : IAuthorizationRequirement;
public sealed record OwnerStepUpRequirement(string Scope) : IAuthorizationRequirement;
public sealed class UndeclaredEndpointRequirement : IAuthorizationRequirement;
public sealed class LabDeviceRequirement : IAuthorizationRequirement;

// Re-reads current device, credential and grant state on every request; the UI mode never grants or removes access.
public sealed class LabDeviceRequirementHandler(IRuntimeStore runtime, IDeviceGrantStore grants, TimeProvider clock, IHttpContextAccessor accessor)
    : AuthorizationHandler<LabDeviceRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, LabDeviceRequirement requirement)
    {
        var http = context.Resource as HttpContext ?? accessor.HttpContext;
        if (http?.Items[ApiKeyMiddleware.ActorItem] is not CoreActor actor) return;
        if (context.User.HasClaim("jarvis_actor", "owner")) { context.Succeed(requirement); return; }
        var reported = http.Request.Headers[Jarvis.Contracts.LabProtocol.DeviceLockHeader];
        var entitlement = await LabAccess.EvaluateAsync(runtime, grants, actor.DeviceId, actor.CredentialHash,
            reported.Count == 1 ? reported[0] : null, clock.GetUtcNow(), http.RequestAborted);
        if (entitlement == LabEntitlement.Entitled) context.Succeed(requirement);
        // The reason travels to the 403 body (LabRefusalResultHandler), so the phone can tell a lock from a lost grant.
        else context.Fail(new AuthorizationFailureReason(this, entitlement == LabEntitlement.Locked
            ? Jarvis.Contracts.LabProtocol.RefusalLocked : Jarvis.Contracts.LabProtocol.RefusalNotGranted));
    }
}

// Writes the Lab refusal reason into the 403 body for Lab requests; every other authorization result is handled exactly as
// before by the default handler.
public sealed class LabRefusalResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler fallback = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden &&
            authorizeResult.AuthorizationFailure?.FailureReasons.FirstOrDefault(r => r.Handler is LabDeviceRequirementHandler) is { } reason)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            var locked = reason.Message == Jarvis.Contracts.LabProtocol.RefusalLocked;
            await context.Response.WriteAsJsonAsync(new Dictionary<string, string>
            {
                ["error"] = locked ? "Unlock this device to use the Lab." : "Lab access isn't on for this device.",
                [Jarvis.Contracts.LabProtocol.RefusalField] = reason.Message,
            }, context.RequestAborted);
            return;
        }
        await fallback.HandleAsync(next, context, policy, authorizeResult);
    }
}

public sealed class JarvisActorRequirementHandler : AuthorizationHandler<JarvisActorRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, JarvisActorRequirement requirement)
    {
        if (context.User.HasClaim("jarvis_actor", requirement.Actor)) context.Succeed(requirement);
        return Task.CompletedTask;
    }

}

public sealed class OwnerStepUpHandler(OwnerAuthorization owner, IHttpContextAccessor accessor) : AuthorizationHandler<OwnerStepUpRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, OwnerStepUpRequirement requirement)
    {
        var http = context.Resource as HttpContext ?? accessor.HttpContext;
        if (http is not null)
        {
            _ = owner.Require(http, requirement.Scope);
            context.Succeed(requirement);
        }
        return Task.CompletedTask;
    }
}

public sealed class CoreStepUpPolicyProvider(IOptions<AuthorizationOptions> options) : IAuthorizationPolicyProvider
{
    private readonly DefaultAuthorizationPolicyProvider _fallback = new(options);
    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => _fallback.GetDefaultPolicyAsync();
    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => _fallback.GetFallbackPolicyAsync();
    public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        const string prefix = "CoreOwnerStepUp:";
        if (!policyName.StartsWith(prefix, StringComparison.Ordinal) || policyName.Length == prefix.Length)
            return _fallback.GetPolicyAsync(policyName);
        var scope = policyName[prefix.Length..];
        return Task.FromResult<AuthorizationPolicy?>(new AuthorizationPolicyBuilder(CorePolicies.Scheme)
            .RequireAuthenticatedUser().AddRequirements(new JarvisActorRequirement("owner"), new OwnerStepUpRequirement(scope)).Build());
    }
}

public static class CoreAuthorizationRegistration
{
    public static IServiceCollection AddCoreAuthorization(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddAuthentication(CorePolicies.Scheme).AddScheme<AuthenticationSchemeOptions, JarvisItemAuthenticationHandler>(CorePolicies.Scheme, _ => { });
        // Core authenticates with keys and tickets. Keep framework protection in process memory and skip disk key-ring startup.
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var keyRingStartup = services.SingleOrDefault(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
            descriptor.ImplementationType?.FullName == "Microsoft.AspNetCore.DataProtection.Internal.DataProtectionHostedService");
        if (keyRingStartup is not null) services.Remove(keyRingStartup);
        services.AddAuthorization(options =>
        {
            options.AddPolicy(CorePolicies.Owner, p => p.RequireAuthenticatedUser().AddRequirements(new JarvisActorRequirement("owner")));
            options.AddPolicy(CorePolicies.Companion, p => p.RequireAuthenticatedUser().AddRequirements(new JarvisActorRequirement("companion")));
            options.AddPolicy(CorePolicies.OwnerOrCompanion, p => p.RequireAuthenticatedUser());
            options.AddPolicy(CorePolicies.LabDevice, p => p.RequireAuthenticatedUser().AddRequirements(new LabDeviceRequirement()));
            options.FallbackPolicy = new AuthorizationPolicyBuilder(CorePolicies.Scheme).RequireAuthenticatedUser()
                .AddRequirements(new UndeclaredEndpointRequirement()).Build();
        });
        services.AddSingleton<IAuthorizationPolicyProvider, CoreStepUpPolicyProvider>();
        services.AddSingleton<IAuthorizationHandler, JarvisActorRequirementHandler>();
        services.AddSingleton<IAuthorizationHandler, OwnerStepUpHandler>();
        services.AddSingleton<IAuthorizationHandler, LabDeviceRequirementHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, LabRefusalResultHandler>();
        services.AddSingleton<IAuthorizationHandler, UndeclaredEndpointHandler>();
        return services;
    }
}

public sealed class UndeclaredEndpointHandler : AuthorizationHandler<UndeclaredEndpointRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, UndeclaredEndpointRequirement requirement) => Task.CompletedTask;
}
