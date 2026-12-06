using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Stories;

namespace Jarvis.Api.Endpoints;

public static class StoryEndpoints
{
    public static void MapStoryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/stories").WithTags("Story Bank").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapGet("/", (IQueryHandler<ListStories, IReadOnlyList<Story>> handler, CancellationToken ct) =>
            handler.HandleAsync(new ListStories(), ct));
        group.MapGet("/{id:guid}", (Guid id, IQueryHandler<GetStory, Story> handler, CancellationToken ct) =>
            handler.HandleAsync(new GetStory(id), ct));
        // Deterministic interview-readiness checklist (no AI, read-only); the list is least-ready first.
        group.MapGet("/readiness", (IQueryHandler<ListStoryReadiness, IReadOnlyList<StoryReadiness>> handler, CancellationToken ct) =>
            handler.HandleAsync(new ListStoryReadiness(), ct));
        group.MapGet("/{id:guid}/readiness", (Guid id, IQueryHandler<GetStoryReadiness, StoryReadiness> handler, CancellationToken ct) =>
            handler.HandleAsync(new GetStoryReadiness(id), ct));
        group.MapPost("/", (CreateStoryRequest request, ICommandHandler<CreateStory, Story> handler, CancellationToken ct) =>
            handler.HandleAsync(new CreateStory(request), ct));
        group.MapPut("/{id:guid}", (Guid id, UpdateStoryRequest request, ICommandHandler<UpdateStory, Story> handler, CancellationToken ct) =>
            handler.HandleAsync(new UpdateStory(id, request), ct));
        // ADR 0057 §1a: the story's CV claims, the owner's marks on them and needs-work practice cards. Owner only, like the Story Bank.
        // ADR 0057 §1: the CV Attack session plan: up to five saved claims in order, each with its fixed ladder. Owner only; no model.
        group.MapGet("/cv-attack", (int? limit, Jarvis.Orchestrator.Runtime.IRuntimeReader reader, CancellationToken ct) =>
            reader.ReadAsync(s => Jarvis.Orchestrator.Coaching.CvAttackPlanner.Plan(s, limit ?? Jarvis.Orchestrator.Coaching.CvAttackPlanner.MaxClaims), ct));
        group.MapGet("/{id:guid}/claims", (Guid id, Jarvis.Orchestrator.Runtime.IRuntimeReader reader, CancellationToken ct) =>
            reader.ReadAsync(s => Jarvis.Orchestrator.Coaching.CvClaims.Views(s, id), ct));
        group.MapPost("/{id:guid}/claims/{hash}/status", (Guid id, string hash, MarkCvClaimRequest request, Jarvis.Orchestrator.Runtime.IRuntimeStore store,
            TimeProvider clock, CancellationToken ct) =>
            store.UpdateAsync(s => Jarvis.Orchestrator.Coaching.CvClaims.Mark(s, id, Jarvis.Orchestrator.Coaching.CvClaims.RequireHash(hash), request, clock.GetUtcNow()), ct));
        group.MapPost("/{id:guid}/claims/{hash}/card", (Guid id, string hash, CvClaimCardRequest request, Jarvis.Orchestrator.Runtime.IRuntimeStore store,
            TimeProvider clock, CancellationToken ct) =>
            store.UpdateAsync(s => Jarvis.Orchestrator.Coaching.CvClaims.NeedsWorkCard(s, id, Jarvis.Orchestrator.Coaching.CvClaims.RequireHash(hash), request, clock.GetUtcNow()), ct));
        group.MapDelete("/{id:guid}", async (Guid id, int expectedVersion, ICommandHandler<DeleteStory, CommandCompleted> handler, CancellationToken ct) =>
        {
            await handler.HandleAsync(new DeleteStory(id, expectedVersion), ct);
            return Results.NoContent();
        });
    }
}
