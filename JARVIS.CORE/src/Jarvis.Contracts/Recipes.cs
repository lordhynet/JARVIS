using System.Text.Json.Serialization;

namespace Jarvis.Contracts;

/// <summary>
/// ADR 0089: a recipe the owner writes, and the place they have reached while cooking it. It only holds words, waiting times and a step
/// number: it has no link to a device, a timer or a workflow, and no history. <c>ChangeNumber</c> is the owner's recipe change number at
/// this recipe's last saved change; storage sets it. After deletion the ids, times and change number remain until full erasure, so a late
/// repeat of the request that created it can't bring it back and the number can't go down.
/// </summary>
public sealed record Recipe(string OwnerScope, Guid Id, Guid RequestId, string Title, string Makes, IReadOnlyList<string> Ingredients,
    IReadOnlyList<RecipeStep> Steps, bool VoiceAllowed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecipeCooking? Cooking, long ChangeNumber,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null);

/// <summary>One step as written, with a waiting time in whole minutes when it has one.</summary>
public sealed record RecipeStep(string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WaitMinutes = null);

/// <summary>The place in a recipe being cooked. Each start has its own id. <c>MovedAt</c> is the start or the last real move.</summary>
public sealed record RecipeCooking(Guid Id, int Step, DateTimeOffset StartedAt, DateTimeOffset MovedAt);

public static class RecipeLimits
{
    public const int Recipes = 100, Title = 80, Makes = 80, Ingredients = 40, Ingredient = 120, Steps = 30, Step = 400, WaitMinutes = 1_440, CookingHours = 12;
}

/// <summary>What the owner writes. Voice reading is off unless it is turned on.</summary>
public sealed record RecipeInput(string Title, string Makes, IReadOnlyList<string> Ingredients, IReadOnlyList<RecipeStep> Steps, bool VoiceAllowed = false);

// A create is idempotent by request id; every other change names the revision it was made from.
public sealed record CreateRecipeRequest(Guid RequestId, RecipeInput Recipe);
public sealed record UpdateRecipeRequest(int ExpectedRevision, RecipeInput Recipe);
public sealed record RecipeCookingRequest(int ExpectedRevision);
public sealed record MoveRecipeRequest(int ExpectedRevision, int Step);

/// <summary>The current place, or null when the recipe isn't being cooked. <c>EndsAt</c> is when it lapses without another move.</summary>
public sealed record RecipeCookingView(Guid Id, int Step, DateTimeOffset StartedAt, DateTimeOffset EndsAt);
public sealed record RecipeSummary(Guid Id, string Title, string Makes, int Steps, bool VoiceAllowed, RecipeCookingView? Cooking, int Revision, DateTimeOffset UpdatedAt);
public sealed record RecipeView(Guid Id, string Title, string Makes, IReadOnlyList<string> Ingredients, IReadOnlyList<RecipeStep> Steps, bool VoiceAllowed,
    RecipeCookingView? Cooking, int Revision, DateTimeOffset UpdatedAt);

/// <summary>One fixed food-safety line, with the source it was checked against and the day that was read.</summary>
public sealed record RecipeSafetyLine(string Text, string Source, string Url, DateOnly CheckedOn);
