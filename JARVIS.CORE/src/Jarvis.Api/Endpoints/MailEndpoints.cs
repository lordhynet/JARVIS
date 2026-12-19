using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Mail;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Endpoints;

// ADR 0094 slice 1: Gmail sign-in and connected accounts, for the owner only. Reading the status needs the owner; every change needs
// owner step-up with the mail.manage scope and the data epoch. Google redirects to the browser app's static /mail-callback.html, never
// to a route here; that page hands the code to the app, which posts it to /complete. No mail is read, stored or sent in this slice.
public static class MailEndpoints
{
    public const string Prefix = "/api/mail";

    private static CoreActor? Actor(HttpContext context) => context.Items[ApiKeyMiddleware.ActorItem] as CoreActor;
    private static void RequireEpoch(HttpContext context) =>
        Guard.Require(context.Request.Headers[CoreHeaders.DataEpoch].Count == 1, 428, "Send the current data epoch with Gmail changes.");

    public static void MapMailEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Prefix + "/status", (MailAccountService mail, CancellationToken ct) => mail.StatusAsync(ct))
            .WithTags("Mail").RequireAuthorization(CorePolicies.Owner);
        var manage = app.MapGroup(Prefix).WithTags("Mail").RequireAuthorization(CorePolicies.MailManage).RequireRateLimiting(CoreRequestLimits.Cloud);
        manage.MapPost("/google/sign-in", (StartMailSignInRequest request, HttpContext context, MailAccountService mail, CancellationToken ct) =>
        { RequireEpoch(context); return mail.StartAsync(Actor(context), request, ct); });
        manage.MapPost("/google/complete", (CompleteMailSignInRequest request, HttpContext context, MailAccountService mail, CancellationToken ct) =>
        { RequireEpoch(context); return mail.CompleteAsync(Actor(context), request, ct); });
        manage.MapPost("/accounts/{id:guid}/check", (Guid id, HttpContext context, MailAccountService mail, CancellationToken ct) =>
        { RequireEpoch(context); return mail.CheckAsync(id, ct); });
        manage.MapPost("/accounts/{id:guid}/disconnect", (Guid id, DisconnectMailAccountRequest request, HttpContext context, MailAccountService mail, CancellationToken ct) =>
        { RequireEpoch(context); return mail.DisconnectAsync(id, request.ExpectedRevision, ct); });
    }
}
