using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;

namespace Jarvis.Api.Endpoints;

// ADR 0057 §2: job applications and their due follow-ups, for the owner only. No AI call and nothing fetched from a link.
public static class CareerEndpoints
{
    public static void MapCareerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/career").WithTags("Career").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapGet("/applications", (Guid? goalId, JobApplicationService service, CancellationToken ct) => service.ListAsync(goalId, ct));
        group.MapGet("/applications/{id:guid}", (Guid id, JobApplicationService service, CancellationToken ct) => service.GetAsync(id, ct));
        group.MapPost("/applications", (CreateJobApplicationRequest request, JobApplicationService service, CancellationToken ct) => service.CreateAsync(request, ct));
        group.MapPut("/applications/{id:guid}", (Guid id, UpdateJobApplicationRequest request, JobApplicationService service, CancellationToken ct) =>
            service.UpdateAsync(id, request, ct));
        group.MapPost("/applications/{id:guid}/status", (Guid id, MoveJobApplicationRequest request, JobApplicationService service, CancellationToken ct) =>
            service.MoveAsync(id, request, ct));
        // ADR 0090: its own route, because an edit replaces every field it carries and would clear the date from an older page.
        group.MapPost("/applications/{id:guid}/interview-date", (Guid id, SetInterviewDateRequest request, JobApplicationService service, CancellationToken ct) =>
            service.SetInterviewDateAsync(id, request, ct));
        group.MapDelete("/applications/{id:guid}", async (Guid id, int expectedRevision, JobApplicationService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(id, expectedRevision, ct);
            return Results.NoContent();
        });
        group.MapGet("/follow-ups", (string? timeZone, JobApplicationService service, CancellationToken ct) => service.FollowUpsAsync(timeZone ?? "Europe/London", ct));
        // ADR 0090 §2: computed when read; no model call, notice or job.
        group.MapGet("/interview-preparation", (JobApplicationService service, CancellationToken ct) => service.InterviewPreparationAsync(ct));
        // ADR 0077 slice 3: application material drafts (read-only; never fetches the link; nothing is submitted).
        group.MapPost("/applications/{id:guid}/material", async (Guid id, CareerMaterialRequest request, JobApplicationService service,
            Jarvis.Orchestrator.Cqrs.ICommandHandler<Jarvis.Orchestrator.Cqrs.Agents.StartAgentRun, AgentRunView> runs, CancellationToken ct) =>
            await runs.HandleAsync(new(CareerMaterial.Start(await service.GetAsync(id, ct), request)), ct));
        group.MapGet("/applications/{id:guid}/material", async (Guid id, JobApplicationService service, Jarvis.Orchestrator.Runtime.IRuntimeReader reader, CancellationToken ct) =>
        {
            var application = await service.GetAsync(id, ct);   // 404 when deleted
            var view = await reader.ReadAsync(s => CareerMaterial.Latest(s, application), ct);
            return view is null ? Results.NotFound(new { error = "There's no draft for that application." }) : Results.Ok(view);
        });
        // ADR 0077 slice 2: role research through the existing research-review workflow (public sources, no device actions).
        group.MapPost("/role-research", (RoleResearchRequest request, Jarvis.Orchestrator.Cqrs.ICommandHandler<Jarvis.Orchestrator.Cqrs.Agents.StartAgentRun, AgentRunView> runs,
            CancellationToken ct) => runs.HandleAsync(new(RoleResearch.Start(request)), ct));
    }
}
