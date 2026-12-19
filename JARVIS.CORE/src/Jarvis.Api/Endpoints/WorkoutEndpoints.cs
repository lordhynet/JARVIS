using Jarvis.Contracts;
using Jarvis.Orchestrator.Shifts;

namespace Jarvis.Api.Endpoints;

// ADR 0091 slice 2: training preferences and the plan made from them, for the owner only. No AI call, and nothing here can book or send.
public static class WorkoutEndpoints
{
    public static void MapWorkoutEndpoints(this IEndpointRouteBuilder app)
    {
        var workouts = app.MapGroup("/api/workouts").WithTags("Workouts").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        workouts.MapGet("/preferences", (WorkoutService service, CancellationToken ct) => service.GetPreferencesAsync(ct));
        workouts.MapPut("/preferences", (SaveWorkoutPreferencesRequest request, WorkoutService service, CancellationToken ct) =>
            service.SavePreferencesAsync(request, ct));
        workouts.MapGet("/plan", (DateOnly? from, int? days, WorkoutService service, CancellationToken ct) => service.PlanAsync(from, days, ct));
        workouts.MapGet("/log", (WorkoutService service, CancellationToken ct) => service.ListEntriesAsync(ct));
        workouts.MapPost("/log", (RecordWorkoutRequest request, WorkoutService service, CancellationToken ct) => service.RecordAsync(request, ct));
        workouts.MapDelete("/log/{id:guid}", async (Guid id, WorkoutService service, CancellationToken ct) =>
        {
            await service.RemoveEntryAsync(id, ct);
            return Results.NoContent();
        });
    }
}
