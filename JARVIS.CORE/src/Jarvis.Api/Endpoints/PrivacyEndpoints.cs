using Jarvis.Api.Privacy;
using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Privacy;

namespace Jarvis.Api.Endpoints;

public static class PrivacyEndpoints
{
    public static void MapPrivacyEndpoints(this WebApplication app)
    {
        var group = app.MapGroup(CoreRoutes.Privacy).WithTags("Privacy").RequireAuthorization(CorePolicies.OwnerOrCompanion);
        group.MapGet(CoreRoutes.PrivacyStatusSuffix, (IQueryHandler<GetPrivacyStatus, PrivacyStatus> h, CancellationToken ct) => h.HandleAsync(new(), ct));
        group.MapGet("/export", async (HttpContext context, TimeProvider clock, IQueryHandler<ExportCore, CoreDataExport> h, CancellationToken ct) =>
        {
            context.Response.Headers.ContentDisposition = "attachment; filename=jarvis-core-export.json";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.Pragma = "no-cache";
            return await h.HandleAsync(new(clock.GetUtcNow()), ct);
        }).RequireAuthorization(Jarvis.Api.Security.CorePolicies.PrivacyManage);
        group.MapGet("/retention", (RetentionSettings settings) => settings.Read()).RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapGet("/retention/preview", (RetentionSettings settings, TimeProvider clock, IQueryHandler<PreviewRetention, RetentionPreview> h, CancellationToken ct) =>
            h.HandleAsync(new(settings.Read(), clock.GetUtcNow()), ct)).RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapGet("/jobs", (IQueryHandler<ListPrivacyJobs, IReadOnlyList<PrivacyJob>> h, CancellationToken ct) => h.HandleAsync(new(), ct)).RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapPost("/retention/apply", (ApplyRetentionRequest request, RetentionSettings settings, TimeProvider clock, ICommandHandler<ApplyRetention, PrivacyJob> h, CancellationToken ct) =>
            h.HandleAsync(new(request, settings.Read(), clock.GetUtcNow()), ct)).RequireAuthorization(Jarvis.Api.Security.CorePolicies.PrivacyManage);
        group.MapPost("/erase", async (EraseCoreRequest request, IConfiguration config, TimeProvider clock, ICommandHandler<EraseCore, PrivacyStatus> h,
            Jarvis.Orchestrator.Mail.MailRevocations mail, CancellationToken ct) =>
        {
            var status = await h.HandleAsync(new(request, Jarvis.Orchestrator.Runtime.PrivacyData.Hash(config[ConfigKeys.CoreApiKey]!), clock.GetUtcNow()), ct);
            // ADR 0094 §3: the erasure has committed; say how many deleted Gmail sign-ins Google didn't confirm as revoked.
            return await mail.UnconfirmedAfterErasureAsync(request.RequestId, ct) is > 0 and var unconfirmed ? status with { UnconfirmedMailRevocations = unconfirmed } : status;
        }).RequireAuthorization(Jarvis.Api.Security.CorePolicies.PrivacyManage);
        group.MapPost("/reopen", (ReopenCoreRequest request, IConfiguration config, ICommandHandler<ReopenCore, PrivacyStatus> h, CancellationToken ct) =>
            h.HandleAsync(new(request, Jarvis.Orchestrator.Runtime.PrivacyData.Hash(config[ConfigKeys.CoreApiKey]!)), ct)).RequireAuthorization(Jarvis.Api.Security.CorePolicies.PrivacyManage);
    }
}
