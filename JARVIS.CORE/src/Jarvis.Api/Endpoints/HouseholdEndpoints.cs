using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;

namespace Jarvis.Api.Endpoints;

// ADR 0086: household routines, for the owner only. No AI call, and nothing here can act on a device.
public static class HouseholdEndpoints
{
    public static void MapHouseholdEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/household/routines").WithTags("Household").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        group.MapGet("", (HouseholdRoutineService service, CancellationToken ct) => service.ListAsync(ct));
        group.MapPost("", (CreateHouseholdRoutineRequest request, HouseholdRoutineService service, CancellationToken ct) => service.CreateAsync(request, ct));
        group.MapPut("/{id:guid}", (Guid id, UpdateHouseholdRoutineRequest request, HouseholdRoutineService service, CancellationToken ct) =>
            service.UpdateAsync(id, request, ct));
        group.MapPost("/{id:guid}/ticks", (Guid id, TickHouseholdStepRequest request, HouseholdRoutineService service, CancellationToken ct) =>
            service.TickAsync(id, request, ct));
        group.MapDelete("/{id:guid}", async (Guid id, int expectedRevision, HouseholdRoutineService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(id, expectedRevision, ct);
            return Results.NoContent();
        });
    }
}
