using Jarvis.Contracts;
using Jarvis.Orchestrator.Shifts;

namespace Jarvis.Api.Endpoints;

// ADR 0091 slice 1: the owner's work shifts, for the owner only. No AI call, and nothing here can act, book or send.
public static class ShiftEndpoints
{
    public static void MapShiftEndpoints(this IEndpointRouteBuilder app)
    {
        var shifts = app.MapGroup("/api/shifts").WithTags("Shifts").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        shifts.MapGet("", (ShiftService service, CancellationToken ct) => service.ListAsync(ct));
        shifts.MapGet("/{id:guid}", (Guid id, ShiftService service, CancellationToken ct) => service.GetAsync(id, ct));
        shifts.MapPost("", (CreateShiftRequest request, ShiftService service, CancellationToken ct) => service.CreateAsync(request, ct));
        shifts.MapPut("/{id:guid}", (Guid id, UpdateShiftRequest request, ShiftService service, CancellationToken ct) => service.UpdateAsync(id, request, ct));
        shifts.MapDelete("/{id:guid}", async (Guid id, int expectedRevision, ShiftService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(id, expectedRevision, ct);
            return Results.NoContent();
        });
    }
}
