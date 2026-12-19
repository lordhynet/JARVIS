using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0089 slice 1 on PostgreSQL: the shared exercises, a restart while cooking, and the rollback rules.
public sealed partial class PostgresSessionTests
{
    private const string BeforeRecipes = "20261217214500_JobApplicationInterviewDate";

    [PostgresFact]
    public async Task Recipes_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        await RecipeTests.Cook(host.Services); await RecipeTests.Store(host.Services);
        // The exercise ends by erasing: no row is left, not even the ids of deleted recipes.
        await using var db = SchemaContext(database.ConnectionString); Assert.Equal(0, await db.Recipes.CountAsync());
    }

    [PostgresFact]
    public async Task A_recipe_being_cooked_survives_other_writes_a_restart_and_an_older_build()
    {
        await using var database = await TestDatabase.CreateAsync(); RecipeView cooking; long number; CreateRecipeRequest gone = new(Guid.NewGuid(), RecipeTests.Input("Private words"));
        Task<long> Number(IServiceProvider s) => s.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadRecipeChangeNumberAsync(Recipes.OwnerScope));
        using (var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        {
            var recipes = host.Services.GetRequiredService<RecipeService>();
            var made = await recipes.CreateAsync(new(Guid.NewGuid(), RecipeTests.Input() with { VoiceAllowed = true }), default);
            cooking = await recipes.MoveAsync(made.Id, new((await recipes.StartAsync(made.Id, new(1), default)).Revision, 3), default);
            var deleted = await recipes.CreateAsync(gone, default); await recipes.DeleteAsync(deleted.Id, 1, default);
            // An unrelated change rewrites the runtime document.
            await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.AgentControls = s.AgentControls with { QuietStart = "21:00" }; return 0; });
            number = await Number(host.Services); Assert.Equal(5, number);                          // create, start, move, create, delete
        }
        using (var again = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        {
            var recipes = again.Services.GetRequiredService<RecipeService>(); var read = await recipes.GetAsync(cooking.Id, default);
            Assert.Equal((cooking.Cooking, cooking.Revision, true), (read.Cooking, read.Revision, read.VoiceAllowed)); Assert.Equal(3, read.Cooking!.Step);
            Assert.Equal(cooking.Steps, read.Steps); Assert.Equal(cooking.Ingredients, read.Ingredients);
            Assert.Equal(number, await Number(again.Services));
            Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => recipes.CreateAsync(gone, default))).StatusCode);       // stays deleted
        }

        async Task<(string Rows, string Runtime, int Migrations)> Snapshot()
        {
            await using var db = SchemaContext(database.ConnectionString);
            var rows = string.Concat(await db.Recipes.AsNoTracking().OrderBy(x => x.ChangeNumber).Select(x => x.Json).ToListAsync());
            return (rows, (await db.RuntimeDocuments.AsNoTracking().SingleAsync()).Json, (await db.Database.GetAppliedMigrationsAsync()).Count());
        }
        // Later migrations, if any, go down first. Then a build without this migration refuses to start and to migrate, and changes nothing.
        await using (var db = SchemaContext(database.ConnectionString)) await db.Database.GetService<IMigrator>().MigrateAsync("20261217223000_Recipes");
        var before = await Snapshot(); Assert.DoesNotContain("Private words", before.Rows);
        await using (var older = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(database.ConnectionString)
            .ReplaceService<IMigrationsAssembly, BuildWithoutRecipes>().Options))
        {
            var start = await Assert.ThrowsAsync<DomainException>(() => PostgresSchemaCompatibility.RequireCurrentAsync(older));
            var migrate = await Assert.ThrowsAsync<DomainException>(() => PostgresSchemaCompatibility.MigrateAsync(older));
            Assert.All(new[] { start, migrate }, e => Assert.Equal((503, "schema_unknown_migration"), (e.StatusCode, e.Code)));
        }
        Assert.Equal(before, await Snapshot());
        // Going down refuses while a row is stored, also when only a deleted one is left, and works on an empty table.
        await using (var db = SchemaContext(database.ConnectionString))
        {
            Assert.Contains("Recipes", (await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(BeforeRecipes))).MessageText);
            Assert.Equal(before, await Snapshot());
            Assert.Equal(1, await db.Recipes.Where(x => x.DeletedAt == null).ExecuteDeleteAsync());
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(BeforeRecipes));
            await db.Recipes.ExecuteDeleteAsync();
            await db.Database.GetService<IMigrator>().MigrateAsync(BeforeRecipes); Assert.Equal(BeforeRecipes, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await db.Database.GetService<IMigrator>().MigrateAsync(); Assert.Equal(0, await db.Recipes.CountAsync());
        }
    }

#pragma warning disable EF1001 // The test stands in for an older build: the same assembly without this migration.
    private sealed class BuildWithoutRecipes(ICurrentDbContext context, IDbContextOptions options, IMigrationsIdGenerator ids,
        IDiagnosticsLogger<DbLoggerCategory.Migrations> logger)
        : Microsoft.EntityFrameworkCore.Migrations.Internal.MigrationsAssembly(context, options, ids, logger)
    {
        public override IReadOnlyDictionary<string, System.Reflection.TypeInfo> Migrations =>
            base.Migrations.Where(m => string.CompareOrdinal(m.Key, BeforeRecipes) <= 0).ToDictionary(m => m.Key, m => m.Value);
    }
#pragma warning restore EF1001
}

/// <summary>ADR 0089 slice 1: the recipe rules, the cooking place, the owner's change number, storage, routes, export and erasure.</summary>
public sealed class RecipeTests
{
    private const string Routes = "/api/household/recipes", Owner = Recipes.OwnerScope;
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);
    internal static RecipeInput Input(string title = "Tomato soup") => new(title, "Serves 4", ["2 tbsp oil", "1½ onions", "800 g tomatoes"],
        [new("Soften the onions"), new("Add the tomatoes and simmer", 20), new("Blend")]);
    private static Recipe New(string title = "Tomato soup", Guid? request = null) => Recipes.Create(Guid.NewGuid(), request ?? Guid.NewGuid(), Recipes.Normalise(Input(title)), Now);
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Recipes_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Cook(host.Services); await Store(host.Services);
    }

    /// <summary>Cooking through the service with a set clock. Leaves the recipes stored.</summary>
    internal static async Task Cook(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>(); var clock = new ForgeClock { Now = Now }; var recipes = new RecipeService(tx, clock);
        Task<long> Number() => tx.ExecuteAsync(w => w.ReadRecipeChangeNumberAsync(Owner));
        var first = await Number();
        async Task Changed(long by) { var now = await Number(); Assert.Equal(first + by, now); first = now; }

        var request = new CreateRecipeRequest(Guid.NewGuid(), Input());
        var soup = await recipes.CreateAsync(request, default); await Changed(1);
        Assert.Equal(soup.Id, (await recipes.CreateAsync(request, default)).Id); await Changed(0);       // a repeat changes nothing
        var bread = await recipes.CreateAsync(new(Guid.NewGuid(), Input("Bread")), default); await Changed(1);
        Assert.Null(soup.Cooking); Assert.Equal(409, await Status(() => recipes.MoveAsync(soup.Id, new(1, 2), default)));
        Assert.Equal(409, await Status(() => recipes.FinishAsync(soup.Id, new(1), default))); await Changed(0);

        // One at a time. The refusal names the open recipe; starting the open one again changes nothing.
        soup = await recipes.StartAsync(soup.Id, new(1), default); await Changed(1);
        Assert.Equal((1, Now, Now.AddHours(12)), (soup.Cooking!.Step, soup.Cooking.StartedAt, soup.Cooking.EndsAt));
        var refused = await Assert.ThrowsAsync<DomainException>(() => recipes.StartAsync(bread.Id, new(1), default)); Assert.Equal(409, refused.StatusCode); Assert.Contains("Tomato soup", refused.Message);
        clock.Now = Now.AddHours(1);
        Assert.Equal((soup.Cooking, soup.Revision), (await recipes.StartAsync(soup.Id, new(soup.Revision), default)) is var same ? (same.Cooking, same.Revision) : default);
        await Changed(0);

        // Any step, forwards or back. An older revision is refused, and a move to the current step neither saves nor extends.
        var moved = await recipes.MoveAsync(soup.Id, new(soup.Revision, 3), default); await Changed(1);
        Assert.Equal((3, Now, Now.AddHours(13)), (moved.Cooking!.Step, moved.Cooking.StartedAt, moved.Cooking.EndsAt)); Assert.Equal(soup.Cooking.Id, moved.Cooking.Id);
        Assert.Equal(409, await Status(() => recipes.MoveAsync(soup.Id, new(soup.Revision, 2), default)));
        Assert.Equal(400, await Status(() => recipes.MoveAsync(soup.Id, new(moved.Revision, 0), default))); Assert.Equal(400, await Status(() => recipes.MoveAsync(soup.Id, new(moved.Revision, 4), default)));
        clock.Now = Now.AddHours(2); var still = await recipes.MoveAsync(soup.Id, new(moved.Revision, 3), default);
        Assert.Equal((moved.Cooking, moved.Revision), (still.Cooking, still.Revision)); await Changed(0);
        soup = await recipes.MoveAsync(soup.Id, new(moved.Revision, 1), default); await Changed(1);

        // A new title keeps the place; a change to the steps, even only a waiting time, ends it.
        soup = await recipes.UpdateAsync(soup.Id, new(soup.Revision, Input("Red soup") with { VoiceAllowed = true }), default); await Changed(1);
        Assert.Equal((1, "Red soup", true), (soup.Cooking!.Step, soup.Title, soup.VoiceAllowed));
        soup = await recipes.UpdateAsync(soup.Id, new(soup.Revision, Input("Red soup") with { Steps = [new("Soften the onions"), new("Add the tomatoes and simmer", 25), new("Blend")] }), default);
        Assert.Null(soup.Cooking); await Changed(1);

        // Finishing ends it, and a new start has a new id.
        soup = await recipes.StartAsync(soup.Id, new(soup.Revision), default); var old = soup.Cooking!.Id;
        soup = await recipes.FinishAsync(soup.Id, new(soup.Revision), default); Assert.Null(soup.Cooking);
        soup = await recipes.StartAsync(soup.Id, new(soup.Revision), default); Assert.NotEqual(old, soup.Cooking!.Id); await Changed(3);

        // Twelve hours after the last real move it reads as not cooking, and can't be moved or finished. Nothing is written by that.
        clock.Now = clock.Now.AddHours(12).AddTicks(-1); Assert.NotNull((await recipes.GetAsync(soup.Id, default)).Cooking);
        clock.Now = clock.Now.AddTicks(1); Assert.All(await recipes.ListAsync(default), r => Assert.Null(r.Cooking)); await Changed(0);
        Assert.Equal(409, await Status(() => recipes.MoveAsync(soup.Id, new(soup.Revision, 2), default))); Assert.Equal(409, await Status(() => recipes.FinishAsync(soup.Id, new(soup.Revision), default)));
        // Another recipe can start now. The lapsed place is cleared with it, so turning the clock back can't leave two open.
        bread = await recipes.StartAsync(bread.Id, new(1), default); await Changed(2);
        clock.Now = clock.Now.AddHours(-3); var listed = await recipes.ListAsync(default);
        Assert.Equal([("Bread", true), ("Red soup", false)], listed.Select(r => (r.Title, r.Cooking is not null))); Assert.Equal(3, listed[1].Steps);
        await recipes.FinishAsync(bread.Id, new(bread.Revision), default); await Changed(1);

        // Two starts at once leave one open.
        soup = await recipes.GetAsync(soup.Id, default); bread = await recipes.GetAsync(bread.Id, default);
        async Task<bool> Try(RecipeView r) { try { await recipes.StartAsync(r.Id, new(r.Revision), default); return true; } catch (DomainException e) when (e.StatusCode == 409) { return false; } }
        Assert.Single(await Task.WhenAll(Try(soup), Try(bread)), x => x); Assert.Single(await recipes.ListAsync(default), r => r.Cooking is not null); await Changed(1);

        // Deleting the open recipe ends its cooking and raises the number; a refused or repeated delete doesn't.
        var open = (await recipes.ListAsync(default)).Single(r => r.Cooking is not null);
        Assert.Equal(409, await Status(() => recipes.DeleteAsync(open.Id, open.Revision - 1, default))); await Changed(0);
        await recipes.DeleteAsync(open.Id, open.Revision, default); await Changed(1); await recipes.DeleteAsync(open.Id, open.Revision, default); await Changed(0);
        Assert.Equal(404, await Status(() => recipes.GetAsync(open.Id, default))); Assert.Equal(404, await Status(() => recipes.StartAsync(open.Id, new(open.Revision), default)));
        Assert.Equal(404, await Status(() => recipes.GetAsync(Guid.NewGuid(), default)));
    }

    /// <summary>The storage rules both stores share, then export and full erasure.</summary>
    internal static async Task Store(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>();
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        Task<Recipe> Save(Recipe r) => Do(w => w.SaveRecipeAsync(r));
        foreach (var r in await Do(w => w.ListRecipesAsync(Owner))) await Save(Recipes.Deleted(r, Now));
        var start = await Do(w => w.ReadRecipeChangeNumberAsync(Owner));

        // The store sets the change number, whatever the caller passed.
        var first = await Save(New() with { ChangeNumber = 999_999 }); Assert.Equal(start + 1, first.ChangeNumber);
        Assert.Equal(first.Id, (await Do(w => w.ReadRecipeByRequestAsync(Owner, first.RequestId)))!.Id);
        Assert.Equal(409, await Status(() => Save(New(request: first.RequestId)))); Assert.Equal(409, await Status(() => Save(first)));
        Assert.Equal(409, await Status(() => Save(first with { Revision = 3 })));
        // At most one stored cooking, also for a caller that forgot to look.
        var second = await Save(New("Second")); await Save(Recipes.Start(first, Guid.NewGuid(), Now));
        Assert.Equal(409, await Status(() => Save(Recipes.Start(second, Guid.NewGuid(), Now))));

        // A failure after a staged save writes nothing, and the number goes back with it.
        var before = await Do(w => w.ReadRecipeChangeNumberAsync(Owner)); var staged = New("Staged");
        var seen = await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w =>
        {
            await w.SaveRecipeAsync(staged); await w.SaveRecipeAsync(New("Staged too"));
            throw new InvalidOperationException($"{(await w.ReadRecipeAsync(Owner, staged.Id))?.Title}:{await w.ReadRecipeChangeNumberAsync(Owner) - before}");
        }));
        Assert.Equal("Staged:2", seen.Message); Assert.Null(await Do(w => w.ReadRecipeAsync(Owner, staged.Id))); Assert.Equal(before, await Do(w => w.ReadRecipeChangeNumberAsync(Owner)));

        // A hundred live recipes; deleting one makes room. A deleted one stays deleted after 100 newer deletions, and keeps no words.
        await Do(async w => { for (var i = (await w.ListRecipesAsync(Owner)).Count; i < RecipeLimits.Recipes; i++) await w.SaveRecipeAsync(New($"Recipe {i}")); return 0; });
        Assert.Equal(409, await Status(() => Save(New("Over"))));
        var current = (await Do(w => w.ReadRecipeAsync(Owner, second.Id)))!; var gone = await Save(Recipes.Deleted(current, Now));
        await Do(async w =>
        {
            for (var i = 0; i < 100; i++) { var r = await w.SaveRecipeAsync(New($"Brief {i}")); await w.SaveRecipeAsync(Recipes.Deleted(r, Now.AddMinutes(1 + i))); }
            return 0;
        });
        Assert.Equal(404, await Status(() => Save(gone with { Revision = gone.Revision + 1, DeletedAt = null, Title = "Back" })));
        Assert.Equal(409, await Status(() => Save(New(request: second.RequestId))));
        var kept = (await Do(w => w.ReadRecipeByRequestAsync(Owner, second.RequestId)))!;
        Assert.Equal(("", "", 0, 0, false, true), (kept.Title, kept.Makes, kept.Ingredients.Count, kept.Steps.Count, kept.VoiceAllowed, kept.Cooking is null));
        var all = await Do(w => w.ListRecipesAsync(Owner)); Assert.Equal(RecipeLimits.Recipes - 1, all.Count); Assert.All(all, r => Assert.Null(r.DeletedAt));

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).Recipes!;
        Assert.Equal(all.Select(r => r.Id), exported.Select(r => r.Id)); Assert.Equal(1, exported.Count(r => r.Cooking is not null));
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).Recipes);
    }

    [Fact]
    public void The_limits_hold_at_and_just_past_each_boundary()
    {
        var ok = Recipes.Normalise(new(" " + new string('t', 80) + " ", new string('m', 80), Enumerable.Repeat(new string('i', 120), 40).ToArray(),
            [new(new string('s', 400), 1), new("x", 1_440), .. Enumerable.Repeat(new RecipeStep("s"), 28)]));
        Assert.Equal((80, 80, 40, 30, 1, 1_440, false), (ok.Title.Length, ok.Makes.Length, ok.Ingredients.Count, ok.Steps.Count, ok.Steps[0].WaitMinutes, ok.Steps[1].WaitMinutes, ok.VoiceAllowed));
        foreach (var bad in new RecipeInput?[]
        {
            null, Input() with { Title = new string('t', 81) }, Input() with { Title = " " }, Input() with { Title = "a\nb" }, Input() with { Makes = new string('m', 81) }, Input() with { Makes = "" },
            Input() with { Ingredients = [] }, Input() with { Ingredients = null! }, Input() with { Ingredients = Enumerable.Repeat("i", 41).ToArray() }, Input() with { Ingredients = [new string('i', 121)] },
            Input() with { Ingredients = ["a\u2028b"] }, Input() with { Ingredients = [null!] }, Input() with { Steps = [] }, Input() with { Steps = null! }, Input() with { Steps = [null!] },
            Input() with { Steps = Enumerable.Repeat(new RecipeStep("s"), 31).ToArray() }, Input() with { Steps = [new(new string('s', 401))] }, Input() with { Steps = [new("tab\there")] },
            Input() with { Steps = [new("s", 0)] }, Input() with { Steps = [new("s", -5)] }, Input() with { Steps = [new("s", 1_441)] },
        }) Assert.Equal(400, Assert.Throws<DomainException>(() => Recipes.Normalise(bad)).StatusCode);
    }

    [Fact]
    public async Task The_owner_writes_cooks_edits_and_deletes_a_recipe()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        async Task<HttpStatusCode> Code(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }
        Task<HttpResponseMessage> Post(string path, object body, HttpClient? client = null) => (client ?? owner).PostAsJsonAsync(Routes + path, body, LifeScenarioTests.Json);
        async Task<RecipeView> Ok(Task<HttpResponseMessage> call)
        {
            using var r = await call; Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<RecipeView>(LifeScenarioTests.Json))!;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.GetAsync(Routes)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(Post("", new CreateRecipeRequest(Guid.NewGuid(), Input()), anonymous)));

        var create = new CreateRecipeRequest(Guid.NewGuid(), Input(" Tomato soup "));
        var made = await Ok(Post("", create)); Assert.Equal(("Tomato soup", "1½ onions", 20, 1), (made.Title, made.Ingredients[1], made.Steps[1].WaitMinutes, made.Revision));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(Post("", create with { RequestId = Guid.Empty })));
        Assert.Equal(HttpStatusCode.Conflict, await Code(Post("", create with { Recipe = Input("Other") })));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(Post($"/{made.Id}/cooking/start", new RecipeCookingRequest(1), anonymous)));
        var started = await Ok(Post($"/{made.Id}/cooking/start", new RecipeCookingRequest(1))); Assert.Equal((2, 1), (started.Revision, started.Cooking!.Step));
        Assert.Equal((made.Id, 2), (await Ok(Post("", create))) is var replay ? (replay.Id, replay.Revision) : default);      // cooking it isn't a change to what was asked
        Assert.Equal(HttpStatusCode.Conflict, await Code(Post($"/{made.Id}/cooking/step", new MoveRecipeRequest(1, 2))));
        Assert.Equal(2, (await Ok(Post($"/{made.Id}/cooking/step", new MoveRecipeRequest(2, 2)))).Cooking!.Step);
        var listed = Assert.Single((await owner.GetFromJsonAsync<RecipeSummary[]>(Routes, LifeScenarioTests.Json))!); Assert.Equal((3, 2), (listed.Steps, listed.Cooking!.Step));
        Assert.DoesNotContain("onions", await owner.GetStringAsync(Routes));                                                  // the list has no ingredients or step text
        Assert.Null((await Ok(Post($"/{made.Id}/cooking/finish", new RecipeCookingRequest(3)))).Cooking);
        var edited = await Ok(owner.PutAsJsonAsync($"{Routes}/{made.Id}", new UpdateRecipeRequest(4, Input("Red soup")), LifeScenarioTests.Json)); Assert.Equal(("Red soup", 5), (edited.Title, edited.Revision));
        Assert.Equal(HttpStatusCode.Conflict, await Code(Post("", create)));
        Assert.Equal(HttpStatusCode.Conflict, await Code(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=4")));
        Assert.Equal(HttpStatusCode.NoContent, await Code(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=5"))); Assert.Equal(HttpStatusCode.NoContent, await Code(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=5")));
        Assert.Equal(HttpStatusCode.NotFound, await Code(owner.GetAsync($"{Routes}/{made.Id}"))); Assert.Equal(HttpStatusCode.Conflict, await Code(Post("", create)));
    }

    // ADR 0089 §6: the lines are fixed, need no recipe, and each names its own source and the day it was read.
    [Fact]
    public async Task The_safety_lines_name_their_sources()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        using (var refused = await anonymous.GetAsync(Routes + "/safety")) Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        var lines = (await owner.GetFromJsonAsync<RecipeSafetyLine[]>(Routes + "/safety", LifeScenarioTests.Json))!; Assert.Equal(RecipeSafety.Lines, lines);
        Assert.Equal(["cooking-your-food", "why-avoiding-cross-contamination-is-important", "how-to-chill-freeze-and-defrost-food-safely", "cooking-your-food", "cooking"],
            lines.Select(l => new Uri(l.Url).Segments[^1]));
        Assert.All(lines[..4], l => Assert.Equal(("Food Standards Agency", "www.gov.uk"), (l.Source, new Uri(l.Url).Host)));
        Assert.Equal(("London Fire Brigade", "www.london-fire.gov.uk"), (lines[4].Source, new Uri(lines[4].Url).Host));
        Assert.All(lines, l => { Assert.StartsWith("https://", l.Url); Assert.Equal(new DateOnly(2026, 12, 17), l.CheckedOn); });
        Assert.Contains("70°C for 2 minutes", lines[0].Text); Assert.Contains("within two hours", lines[2].Text); Assert.Contains("only once", lines[3].Text);
    }

    // ADR 0089 §4: a recipe never acts. The service takes only storage and a clock, and no part of a recipe could hold an action.
    [Fact]
    public void A_recipe_has_no_way_to_act()
    {
        Assert.Equal([typeof(ICoreTransaction), typeof(TimeProvider)], Assert.Single(typeof(RecipeService).GetConstructors()).GetParameters().Select(p => p.ParameterType));
        static string[] Names(Type t) => t.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["ChangeNumber", "Cooking", "CreatedAt", "DeletedAt", "Id", "Ingredients", "Makes", "OwnerScope", "RequestId", "Revision", "Steps", "Title", "UpdatedAt", "VoiceAllowed"], Names(typeof(Recipe)));
        Assert.Equal(["Text", "WaitMinutes"], Names(typeof(RecipeStep))); Assert.Equal(["Id", "MovedAt", "StartedAt", "Step"], Names(typeof(RecipeCooking)));
    }
}
