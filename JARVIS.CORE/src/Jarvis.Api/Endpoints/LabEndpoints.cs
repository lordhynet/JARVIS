using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Endpoints;

// Engineering Lab (ADR 0041-0044). Every route in the group requires CorePolicies.LabDevice (owner, or a device with a current
// Lab grant reporting itself unlocked). Notebook mutations also require the data-epoch header, so a Core erase fences them,
// and the notebook service re-reads the device's current credential and grant inside its transaction.
public static class LabEndpoints
{
    public const string Prefix = "/api/lab/v1";

    public sealed record LabAccessView(bool Granted, string Actor);

    private static LabActor Actor(HttpContext context)
    {
        var actor = context.Items[ApiKeyMiddleware.ActorItem] as CoreActor;
        var reported = context.Request.Headers[LabProtocol.DeviceLockHeader];
        return new(context.User.HasClaim("jarvis_actor", "owner"), actor?.DeviceId, actor?.CredentialHash, reported.Count == 1 ? reported[0] : null);
    }

    private static void RequireEpoch(HttpContext context) =>
        Guard.Require(context.Request.Headers[CoreHeaders.DataEpoch].Count == 1, 428, "Send the current data epoch with Lab changes.");

    public static void MapLabEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Prefix).WithTags("Engineering Lab").RequireAuthorization(CorePolicies.LabDevice);
        group.MapGet("/access", (HttpContext context) =>
            new LabAccessView(true, context.User.HasClaim("jarvis_actor", "owner") ? "owner" : "device"));
        group.MapGet("/notebooks", (HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
            notebooks.ListAsync(Actor(context), ct));
        group.MapGet("/notebooks/{id:guid}", (Guid id, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
            notebooks.GetAsync(Actor(context), id, ct));
        group.MapPost("/notebooks", (CreateLabNotebookRequest request, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
        { RequireEpoch(context); return notebooks.CreateAsync(Actor(context), request, ct); });
        group.MapPut("/notebooks/{id:guid}/canvas", (Guid id, SaveLabCanvasRequest request, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
        { RequireEpoch(context); return notebooks.SaveCanvasAsync(Actor(context), id, request, ct); });
        group.MapPost("/notebooks/{id:guid}/delete", (Guid id, DeleteLabNotebookRequest request, HttpContext context, LabNotebookService notebooks, CancellationToken ct) =>
        { RequireEpoch(context); return notebooks.DeleteAsync(Actor(context), id, request, ct); });

        // The source registry's owner controls (ADR 0045): the owner's authenticated session only. A Lab device grant is not owner
        // authority, and phone controls wait for their own step-up design. Changes carry the data epoch like notebook changes.
        var owner = app.MapGroup(Prefix + "/sources").WithTags("Engineering Lab sources").RequireAuthorization(CorePolicies.Owner);
        owner.MapGet("", (HttpContext context, LabSourceService sources, CancellationToken ct) => sources.ListAsync(Actor(context), ct));
        owner.MapPost("", (AddLabSourceRequest request, HttpContext context, LabSourceService sources, CancellationToken ct) =>
        {
            RequireEpoch(context);
            Guard.Require(Uri.TryCreate(request.Root, UriKind.Absolute, out var root), 400, "The root must be an absolute address.");
            return sources.AddAsync(Actor(context),
                new SourceEntry(request.Key, request.Name, root!, SourceState.Proposed, request.Requested, request.Terms), ct);
        });
        owner.MapPost("/{key}/actions", (string key, LabSourceCommand command, HttpContext context, LabSourceService sources, CancellationToken ct) =>
        { RequireEpoch(context); return sources.ApplyAsync(Actor(context), key, command, ct); });
    }

    /// <summary>A source the owner adds. It always starts proposed; the requested operations and an optional terms check come with it.</summary>
    public sealed record AddLabSourceRequest(string Key, string Name, string Root, SourceOperation Requested, TermsCheck? Terms = null);
}
