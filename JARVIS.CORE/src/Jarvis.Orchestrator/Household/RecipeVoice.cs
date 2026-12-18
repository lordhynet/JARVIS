using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Household;

/// <summary>
/// ADR 0089 §7: recipes by voice. Only recipes the owner lets voice read exist here: any other gives the same answer as an unknown id, and
/// consent is read in the transaction that answers. A spoken request makes at most one change, to the recipes as they were when Core
/// captured it. It can't set a timer or act on a device.
/// </summary>
public sealed partial class RecipeService
{
    public const string VoiceToolName = "core_recipe";
    /// <summary>How old a spoken request may be when it first makes a change.</summary>
    public static readonly TimeSpan SpeechLife = TimeSpan.FromSeconds(90);
    /// <summary>The same words whether or not voice may read the open recipe, and nothing about it.</summary>
    public const string AnotherOpen = "Another recipe is open. Finish it in the browser first.";
    private const string NotFound = "There's no recipe with that id.", Speak = "Use the latest captured spoken request.";

    /// <summary>The actions that change nothing and need no spoken request of their own.</summary>
    public static bool VoiceReads(string? action) => action is "list" or "ingredients" or "step" or "safety";

    /// <summary>
    /// <paramref name="number"/> is an ingredient line for "ingredients" and a step for "step" and "go". Each page takes whole entries while
    /// <paramref name="fits"/> accepts the real result.
    /// </summary>
    public async Task<object> VoiceAsync(string action, Guid session, Guid source, Guid? recipeId, int? number, Func<object, bool> fits,
        Func<CancellationToken, Task<bool>>? audio, AudioLease? window, CancellationToken ct)
    {
        Guard.Require(VoiceReads(action) || action is "start" or "go" or "finish", 400, "Unsupported recipe action.");
        Guard.Require(action switch
        {
            "list" => number is null, "safety" => recipeId is null && number is null, "ingredients" or "step" => recipeId is not null,
            "go" => recipeId is not null && number is not null, _ => recipeId is not null && number is null,
        }, 400, "Those arguments don't fit that recipe action.");
        Guard.Require(CoreInvocationContext.Origin == InvocationOrigin.Voice && audio is not null && await audio(ct), 403, "A live audio window is required.");
        return await transaction.ExecuteAsync<object>(async w =>
        {
            var at = clock.GetUtcNow();
            // The audio must still be this window's (device and fence), not only this conversation's: after a handoff the old window commits nothing.
            Guard.Require(!VoiceAccessRules.ToolRestricted(w.Runtime, session) && w.Runtime.AudioLease is { } lease && window is not null &&
                AudioFenceChanges.Matches(window, lease) && lease.ExpiresAt > at &&
                !w.Runtime.RetiredSessions.Contains(session), 403, "Recipes by voice need current unlocked audio.");
            if (action == "safety") return new { lines = RecipeSafety.Lines.Select(l => new { l.Text, l.Source, l.CheckedOn }).ToArray() };
            if (action == "list") return VoiceList((await w.ListRecipesAsync(Owner)).Where(r => r is { DeletedAt: null, VoiceAllowed: true })
                .OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id).ToArray(), recipeId, at, fits);
            var recipe = await w.ReadRecipeAsync(Owner, recipeId!.Value);
            Guard.Require(recipe is { DeletedAt: null, VoiceAllowed: true }, 404, NotFound);
            return action switch
            {
                "ingredients" => VoiceIngredients(recipe!, number ?? 1, fits),
                "step" => VoiceStep(recipe!, number ?? Recipes.Cooking(recipe!, at)?.Step ?? 1, at),
                _ => await VoiceChangeAsync(w, action, session, source, recipe!, number, at),
            };
        }, ct);
    }

    // The four checks of §7, in the transaction that makes the change. A refusal throws, so it writes nothing and uses nothing up.
    private static async Task<VoiceRecipeChange> VoiceChangeAsync(ICoreTransactionWrites w, string action, Guid session, Guid source, Recipe recipe, int? step, DateTimeOffset at)
    {
        Guard.Require(source != Guid.Empty && w.Runtime.VoiceTurns.TryGetValue(source, out var turn) && turn.SessionId == session &&
            turn.Role == ChatRoles.User && !turn.Restricted, 409, Speak);
        // 1. Already used? The same request with the same arguments is a repeat; with any other argument it is refused.
        if (w.Runtime.RecipeVoiceRequests.GetValueOrDefault(session) is { } used && used.UtteranceId == source)
        {
            Guard.Require(used.Action == action && used.RecipeId == recipe.Id && used.Step == step, 409, "That spoken request was already used for something else. Ask the owner again.");
            return Result("already done", recipe, at);
        }
        // 2. Still the latest? The conversation holds what was captured in order, so no clock decides this. Time decides only the 90 seconds.
        var spoken = w.Runtime.VoiceTurns[source]; var conversation = await w.UpdateSessionAsync(session, s => s);
        Guard.Require(spoken.At >= at - SpeechLife && conversation?.Messages?.LastOrDefault(m => m.IsVoice && m.Role == ChatRoles.User)?.RequestId == source, 409, Speak);
        // 3. Has any recipe changed since it was said? This doesn't say which.
        Guard.Require(spoken.RecipeChangeNumber is { } number && number == await w.ReadRecipeChangeNumberAsync(Owner), 409,
            "A recipe changed after the owner spoke. Nothing was done. Say so, and ask whether they still want it.");
        // 4. Does it fit?
        var open = Recipes.Cooking(recipe, at); var changed = recipe;
        if (action == "start")
        {
            if (open is null)
            {
                var others = (await w.ListRecipesAsync(Owner)).Where(r => r.Id != recipe.Id && r.Cooking is not null).ToArray();
                Guard.Require(!others.Any(r => Recipes.Cooking(r, at) is not null), 409, AnotherOpen);
                foreach (var lapsed in others) await w.SaveRecipeAsync(Recipes.Closed(lapsed, at));
                changed = Recipes.Start(recipe, Guid.NewGuid(), at);
            }
        }
        else changed = action == "go" ? Recipes.Move(recipe, step!.Value, at) : Recipes.Finish(recipe, at);
        if (!ReferenceEquals(changed, recipe)) changed = await w.SaveRecipeAsync(changed);
        w.Runtime.RecipeVoiceRequests[session] = new(source, action, recipe.Id, step, (changed.Cooking ?? open)!.Id, changed.Revision);
        return Result(ReferenceEquals(changed, recipe) ? "no change needed" : "done", changed, at);
    }

    private static VoiceRecipeChange Result(string status, Recipe r, DateTimeOffset at) =>
        new(status, r.Id, r.Title, Recipes.Cooking(r, at) is { } c ? VoiceStep(r, c.Step, at) : null);

    private static VoiceRecipeList VoiceList(Recipe[] allowed, Guid? after, DateTimeOffset at, Func<object, bool> fits)
    {
        var start = after is null ? 0 : Array.FindIndex(allowed, r => r.Id == after) + 1;
        Guard.Require(after is null || start > 0, 409, "The list has changed. List the recipes again from the start.");
        VoiceRecipeList Page(int count) => new(allowed.Skip(start).Take(count).Select(r => new VoiceRecipeSummary(r.Id, r.Title, r.Makes, r.Steps.Count, Recipes.Cooking(r, at)?.Step)).ToArray(),
            allowed.Length, allowed.Length - start - count, start + count < allowed.Length ? allowed[start + count - 1].Id : null);
        return VoicePages.Largest(allowed.Length - start, Page, fits);
    }

    private static VoiceRecipeIngredients VoiceIngredients(Recipe r, int from, Func<object, bool> fits)
    {
        Guard.Require(from >= 1 && from <= r.Ingredients.Count, 400, "That line isn't in this recipe.");
        VoiceRecipeIngredients Page(int count) => new(r.Id, r.Title, r.Makes, Enumerable.Range(from, count).Select(n => new VoiceRecipeLine(n, r.Ingredients[n - 1])).ToArray(),
            r.Ingredients.Count, from + count <= r.Ingredients.Count ? from + count : null);
        return VoicePages.Largest(r.Ingredients.Count - from + 1, Page, fits);
    }

    private static VoiceRecipeStep VoiceStep(Recipe r, int number, DateTimeOffset at)
    {
        Guard.Require(number >= 1 && number <= r.Steps.Count, 400, "That step isn't in this recipe.");
        return new(r.Id, r.Title, number, r.Steps[number - 1].Text, r.Steps[number - 1].WaitMinutes, r.Steps.Count, Recipes.Cooking(r, at)?.Step == number);
    }
}

/// <summary>Paging shared by the household voice tools.</summary>
internal static class VoicePages
{
    /// <summary>The most whole entries that fit. One always does, within the length limits, so every page moves on.</summary>
    public static T Largest<T>(int available, Func<int, T> page, Func<object, bool> fits) where T : class
    {
        if (available == 0) return page(0);
        var count = 1; while (count < available && fits(page(count + 1))) count++;
        return page(count);
    }
}
