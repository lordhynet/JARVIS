using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Household;

/// <summary>ADR 0089: the rules for recipes. Pure; storage is in the core transaction.</summary>
public static class Recipes
{
    public const string OwnerScope = "owner";
    public static readonly TimeSpan CookingLife = TimeSpan.FromHours(RecipeLimits.CookingHours);

    /// <summary>The input as it is stored, with trimmed text, or a 400 that names the limit. Amounts stay as written.</summary>
    public static RecipeInput Normalise(RecipeInput? input)
    {
        Guard.Require(input is { Ingredients: not null, Steps: not null }, 400, "A recipe needs a title, how much it makes, ingredients and steps.");
        var title = HouseholdRoutines.Text(input!.Title, RecipeLimits.Title, "The title");
        var makes = HouseholdRoutines.Text(input.Makes, RecipeLimits.Makes, "How much it makes");
        Guard.Require(input.Ingredients.Count is >= 1 and <= RecipeLimits.Ingredients, 400, $"A recipe has 1 to {RecipeLimits.Ingredients} ingredients.");
        Guard.Require(input.Steps.Count is >= 1 and <= RecipeLimits.Steps, 400, $"A recipe has 1 to {RecipeLimits.Steps} steps.");
        var ingredients = input.Ingredients.Select(i => HouseholdRoutines.Text(i, RecipeLimits.Ingredient, "Each ingredient")).ToArray();
        var steps = input.Steps.Select(s =>
        {
            Guard.Require(s?.WaitMinutes is null or (>= 1 and <= RecipeLimits.WaitMinutes), 400, "A waiting time is from 1 minute to 24 hours.");
            return new RecipeStep(HouseholdRoutines.Text(s?.Text, RecipeLimits.Step, "Each step"), s!.WaitMinutes);
        }).ToArray();
        return input with { Title = title, Makes = makes, Ingredients = ingredients, Steps = steps };
    }

    public static Recipe Create(Guid id, Guid requestId, RecipeInput input, DateTimeOffset at) =>
        new(OwnerScope, id, requestId, input.Title, input.Makes, input.Ingredients, input.Steps, input.VoiceAllowed, null, 0, at, at, 1);

    /// <summary>The recipe still holds exactly this (normalised) input. Cooking it doesn't count: that isn't part of what was asked for.</summary>
    public static bool Holds(Recipe recipe, RecipeInput input) => recipe.Title == input.Title && recipe.Makes == input.Makes &&
        recipe.Ingredients.SequenceEqual(input.Ingredients) && recipe.Steps.SequenceEqual(input.Steps) && recipe.VoiceAllowed == input.VoiceAllowed;

    /// <summary>Changing the steps ends the cooking, because the place is a step number.</summary>
    public static Recipe Edit(Recipe current, RecipeInput input, DateTimeOffset at) => Changed(current, at) with
    {
        Title = input.Title, Makes = input.Makes, Ingredients = input.Ingredients, Steps = input.Steps, VoiceAllowed = input.VoiceAllowed,
        Cooking = current.Steps.SequenceEqual(input.Steps) ? current.Cooking : null,
    };

    /// <summary>The cooking that is open now. Twelve hours after the last real move it reads as not cooking.</summary>
    public static RecipeCooking? Cooking(Recipe recipe, DateTimeOffset at) =>
        recipe is { DeletedAt: null, Cooking: { } cooking } && at - cooking.MovedAt < CookingLife ? cooking : null;

    public static Recipe Start(Recipe current, Guid cookingId, DateTimeOffset at) => Changed(current, at) with { Cooking = new(cookingId, 1, at, at) };

    /// <summary>Moves to any step. Returns the same recipe when that step is already the place, so nothing is saved or extended.</summary>
    public static Recipe Move(Recipe current, int step, DateTimeOffset at)
    {
        var cooking = Open(current, at);
        Guard.Require(step >= 1 && step <= current.Steps.Count, 400, "That step isn't in this recipe.");
        return cooking.Step == step ? current : Changed(current, at) with { Cooking = cooking with { Step = step, MovedAt = at } };
    }

    public static Recipe Finish(Recipe current, DateTimeOffset at) { Open(current, at); return Closed(current, at); }

    /// <summary>Clears a stored cooking, also one that has lapsed.</summary>
    public static Recipe Closed(Recipe current, DateTimeOffset at) => Changed(current, at) with { Cooking = null };

    /// <summary>What is kept after deletion: the ids, times and change number, none of the owner's words.</summary>
    public static Recipe Deleted(Recipe current, DateTimeOffset at) => Changed(current, at) with
    { Title = "", Makes = "", Ingredients = [], Steps = [], VoiceAllowed = false, Cooking = null, DeletedAt = at };

    private static RecipeCooking Open(Recipe recipe, DateTimeOffset at)
    {
        var cooking = Cooking(recipe, at);
        Guard.Require(cooking is not null, 409, "That recipe isn't being cooked. Start it again if you want to.");
        return cooking!;
    }

    private static Recipe Changed(Recipe current, DateTimeOffset at) => current with { UpdatedAt = at, Revision = current.Revision + 1 };

    private static RecipeCookingView? Place(Recipe r, DateTimeOffset at) =>
        Cooking(r, at) is { } c ? new(c.Id, c.Step, c.StartedAt, c.MovedAt + CookingLife) : null;
    public static RecipeSummary Summary(Recipe r, DateTimeOffset at) => new(r.Id, r.Title, r.Makes, r.Steps.Count, r.VoiceAllowed, Place(r, at), r.Revision, r.UpdatedAt);
    public static RecipeView View(Recipe r, DateTimeOffset at) => new(r.Id, r.Title, r.Makes, r.Ingredients, r.Steps, r.VoiceAllowed, Place(r, at), r.Revision, r.UpdatedAt);
}

/// <summary>ADR 0089 §8: the storage rules both stores share, so the memory store and PostgreSQL can't differ.</summary>
public static class RecipeStorage
{
    /// <summary>
    /// Returns the recipe to store, with the owner's next change number. <paramref name="existing"/> holds at least the live recipes and any
    /// row, live or deleted, with this id or request id; <paramref name="latest"/> is the highest change number on any row of the owner's.
    /// </summary>
    public static Recipe Savable(Recipe recipe, IReadOnlyCollection<Recipe> existing, long latest)
    {
        Guard.Require(!existing.Any(x => x.RequestId == recipe.RequestId && x.Id != recipe.Id), 409, "That request id already belongs to another recipe.");
        var current = existing.SingleOrDefault(x => x.Id == recipe.Id);
        Guard.Require(recipe.Revision == (current?.Revision ?? 0) + 1, 409, "The recipe changed. Reload it and try again.");
        Guard.Require(current?.DeletedAt is null, 404, "That recipe was deleted.");
        Guard.Require(current is not null || existing.Count(x => x.DeletedAt is null) < RecipeLimits.Recipes, 409,
            $"You have {RecipeLimits.Recipes} recipes. Delete one before adding another.");
        Guard.Require(recipe.Cooking is null || !existing.Any(x => x.Id != recipe.Id && x.Cooking is not null), 409, "Another recipe is open.");
        return recipe with { ChangeNumber = checked(latest + 1) };
    }
}

/// <summary>
/// ADR 0089: the owner's recipes. Every change runs in one core transaction. It depends on nothing that can act: no device command,
/// smart-home, timer or workflow service.
/// </summary>
public sealed partial class RecipeService(ICoreTransaction transaction, TimeProvider clock)
{
    private const string Owner = Recipes.OwnerScope;

    public Task<IReadOnlyList<RecipeSummary>> ListAsync(CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<RecipeSummary>>(async w =>
    {
        var at = clock.GetUtcNow();
        return (await w.ListRecipesAsync(Owner)).OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => Recipes.Summary(r, at)).ToArray();
    }, ct);

    public Task<RecipeView> GetAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
        Recipes.View(Live(await w.ReadRecipeAsync(Owner, id)), clock.GetUtcNow()), ct);

    /// <summary>Creates a recipe. A repeat of the same request returns it while it still holds what was asked; anything else is a 409.</summary>
    public Task<RecipeView> CreateAsync(CreateRecipeRequest request, CancellationToken ct)
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        var input = Recipes.Normalise(request.Recipe);
        return transaction.ExecuteAsync(async w =>
        {
            var at = clock.GetUtcNow();
            if (await w.ReadRecipeByRequestAsync(Owner, request.RequestId) is { } previous)
            {
                Guard.Require(previous.DeletedAt is null && Recipes.Holds(previous, input), 409, "That request was used for a different recipe, or the recipe has changed since.");
                return Recipes.View(previous, at);
            }
            return Recipes.View(await w.SaveRecipeAsync(Recipes.Create(Guid.NewGuid(), request.RequestId, input, at)), at);
        }, ct);
    }

    public Task<RecipeView> UpdateAsync(Guid id, UpdateRecipeRequest request, CancellationToken ct)
    {
        var input = Recipes.Normalise(request.Recipe);
        return ChangeAsync(id, request.ExpectedRevision, (current, at) => Recipes.Edit(current, input, at), ct);
    }

    /// <summary>
    /// Starts cooking at step 1. Starting the recipe that is already open changes nothing. Another open recipe refuses it, and only this
    /// owner route names it. A cooking that has lapsed is cleared first, so at most one is ever stored.
    /// </summary>
    public Task<RecipeView> StartAsync(Guid id, RecipeCookingRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow(); var current = Current(await w.ReadRecipeAsync(Owner, id), request.ExpectedRevision);
        if (Recipes.Cooking(current, at) is not null) return Recipes.View(current, at);
        var others = (await w.ListRecipesAsync(Owner)).Where(r => r.Id != id && r.Cooking is not null).ToArray();
        var open = others.FirstOrDefault(r => Recipes.Cooking(r, at) is not null);
        Guard.Require(open is null, 409, $"\u201c{open?.Title}\u201d is still open. Finish it first.");
        foreach (var lapsed in others) await w.SaveRecipeAsync(Recipes.Closed(lapsed, at));
        return Recipes.View(await w.SaveRecipeAsync(Recipes.Start(current, Guid.NewGuid(), at)), at);
    }, ct);

    public Task<RecipeView> MoveAsync(Guid id, MoveRecipeRequest request, CancellationToken ct) =>
        ChangeAsync(id, request.ExpectedRevision, (current, at) => Recipes.Move(current, request.Step, at), ct);

    public Task<RecipeView> FinishAsync(Guid id, RecipeCookingRequest request, CancellationToken ct) =>
        ChangeAsync(id, request.ExpectedRevision, Recipes.Finish, ct);

    /// <summary>Deletes at the expected revision, keeping none of the words. Deleting it again does nothing.</summary>
    public Task<bool> DeleteAsync(Guid id, int expectedRevision, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var found = await w.ReadRecipeAsync(Owner, id);
        Guard.Require(found is not null, 404, "There's no recipe with that id.");
        if (found!.DeletedAt is null) await w.SaveRecipeAsync(Recipes.Deleted(Current(found, expectedRevision), clock.GetUtcNow()));
        return true;
    }, ct);

    private Task<RecipeView> ChangeAsync(Guid id, int expectedRevision, Func<Recipe, DateTimeOffset, Recipe> change, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow(); var current = Current(await w.ReadRecipeAsync(Owner, id), expectedRevision);
        var changed = change(current, at);
        return Recipes.View(ReferenceEquals(changed, current) ? current : await w.SaveRecipeAsync(changed), at);
    }, ct);

    private static Recipe Live(Recipe? found)
    {
        Guard.Require(found is { DeletedAt: null }, 404, "There's no recipe with that id.");
        return found!;
    }

    private static Recipe Current(Recipe? found, int expectedRevision)
    {
        var live = Live(found);
        Guard.Require(live.Revision == expectedRevision, 409, "The recipe changed. Reload it and try again.");
        return live;
    }
}
