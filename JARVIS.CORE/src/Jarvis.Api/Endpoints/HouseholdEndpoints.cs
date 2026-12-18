using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;

namespace Jarvis.Api.Endpoints;

// ADR 0086 and 0089: household routines and recipes, for the owner only. No AI call, and nothing here can act on a device.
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

        // ADR 0089: recipes and the place in the one being cooked, for the owner only. Every change names the revision it was made from.
        var recipes = app.MapGroup("/api/household/recipes").WithTags("Household").RequireAuthorization(Jarvis.Api.Security.CorePolicies.Owner);
        recipes.MapGet("", (RecipeService service, CancellationToken ct) => service.ListAsync(ct));
        recipes.MapGet("/safety", () => RecipeSafety.Lines);
        recipes.MapGet("/{id:guid}", (Guid id, RecipeService service, CancellationToken ct) => service.GetAsync(id, ct));
        recipes.MapPost("", (CreateRecipeRequest request, RecipeService service, CancellationToken ct) => service.CreateAsync(request, ct));
        recipes.MapPut("/{id:guid}", (Guid id, UpdateRecipeRequest request, RecipeService service, CancellationToken ct) => service.UpdateAsync(id, request, ct));
        recipes.MapPost("/{id:guid}/cooking/start", (Guid id, RecipeCookingRequest request, RecipeService service, CancellationToken ct) => service.StartAsync(id, request, ct));
        recipes.MapPost("/{id:guid}/cooking/step", (Guid id, MoveRecipeRequest request, RecipeService service, CancellationToken ct) => service.MoveAsync(id, request, ct));
        recipes.MapPost("/{id:guid}/cooking/finish", (Guid id, RecipeCookingRequest request, RecipeService service, CancellationToken ct) => service.FinishAsync(id, request, ct));
        recipes.MapDelete("/{id:guid}", async (Guid id, int expectedRevision, RecipeService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(id, expectedRevision, ct);
            return Results.NoContent();
        });
    }
}
