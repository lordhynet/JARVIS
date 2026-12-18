using System.Text;
using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0089 slice 3 on PostgreSQL: the shared exercises with two hosts, and a restart between a request and its repeat.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Recipes_by_voice_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync(); var clock = new ForgeClock { Now = RecipeVoiceTests.Start }; var behind = new ForgeClock { Now = clock.Now };
        using var first = new PostgresApiFactory(database.ConnectionString, clock, manualAgents: true); using var second = new PostgresApiFactory(database.ConnectionString, behind, manualAgents: true);
        await RecipeVoiceTests.Changes(first.Services, clock, second.Services, behind); await RecipeVoiceTests.Consent(first.Services, clock);
        await RecipeVoiceTests.Capture(first.Services, clock); await RecipeVoiceTests.SessionGoes(first.Services, clock); await RecipeVoiceTests.Handoff(first.Services, clock);
    }

    [PostgresFact]
    public async Task A_spoken_recipe_request_stays_used_after_a_restart_and_is_refused_after_a_rollback()
    {
        await using var database = await TestDatabase.CreateAsync(); var clock = new ForgeClock { Now = RecipeVoiceTests.Start }; var session = Guid.NewGuid(); Guid go, late; RecipeView soup;
        using (var host = new PostgresApiFactory(database.ConnectionString, clock, manualAgents: true))
        {
            var talk = await RecipeVoiceTests.Talk.Begin(host.Services, clock, session); soup = await talk.Add("Soup");
            await talk.Done("start", await talk.Say(), soup.Id); go = await talk.Say(); await talk.Done("go", go, soup.Id, 2); soup = await talk.Browser.GetAsync(soup.Id, default);
        }
        using (var host = new PostgresApiFactory(database.ConnectionString, clock, manualAgents: true))
        {
            var talk = await RecipeVoiceTests.Talk.Begin(host.Services, clock, session, add: false);
            var moved = await talk.Browser.MoveAsync(soup.Id, new(soup.Revision, 3), default);
            Assert.Equal(("already done", 3), await talk.Done("go", go, soup.Id, 2)); Assert.Contains("already used", await talk.Refused("go", go, soup.Id, 1));
            Assert.Equal(moved.Revision, (await talk.Browser.GetAsync(soup.Id, default)).Revision);
            late = await talk.Say(); await talk.Browser.MoveAsync(soup.Id, new(moved.Revision, 1), default);
        }
        using (var host = new PostgresApiFactory(database.ConnectionString, clock, manualAgents: true))
        {
            var talk = await RecipeVoiceTests.Talk.Begin(host.Services, clock, session, add: false); Assert.Contains("changed after", await talk.Refused("go", late, soup.Id, 2));
            late = await talk.Say();
        }
        // Down and up again drops only the numbers: the turn is still there and fresh, and is refused.
        await using (var db = SchemaContext(database.ConnectionString))
        {
            await db.Database.GetService<IMigrator>().MigrateAsync("20261217223000_Recipes"); await db.Database.GetService<IMigrator>().MigrateAsync();
            Assert.Equal(4, await db.RuntimeVoiceTurns.CountAsync(x => x.SessionId == session && x.RecipeChangeNumber == null));
        }
        using (var host = new PostgresApiFactory(database.ConnectionString, clock, manualAgents: true))
        {
            var talk = await RecipeVoiceTests.Talk.Begin(host.Services, clock, session, add: false);
            Assert.Contains("changed after", await talk.Refused("go", late, soup.Id, 2)); Assert.Equal(("done", 2), await talk.Done("go", await talk.Say(), soup.Id, 2));
        }
    }
}

/// <summary>ADR 0089 slice 3: the core_recipe voice tool, through the real tool dispatch and the real capture of speech.</summary>
public sealed class RecipeVoiceTests
{
    internal static readonly DateTimeOffset Start = new(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);

    /// <summary>One conversation with live audio on one host.</summary>
    internal sealed class Talk(IServiceProvider services, ForgeClock clock, Guid session)
    {
        public Guid Session => session;
        public RecipeService Browser => services.GetRequiredService<RecipeService>();
        public IRuntimeStore Store => services.GetRequiredService<IRuntimeStore>();
        public static async Task<Talk> Begin(IServiceProvider services, ForgeClock clock, Guid? session = null, bool add = true)
        {
            var talk = new Talk(services, clock, session ?? Guid.NewGuid());
            if (add) await services.GetRequiredService<ISessionStore>().AddAsync(new(talk.Session, ActivityType.General, "Voice", SessionStatus.Active, "voice-fixture", null, clock.Now, clock.Now, []));
            await talk.Audio(); return talk;
        }
        public Task Audio(Guid? session = null, double minutes = 5, bool locked = false) => Store.UpdateAsync(s => { s.AudioLease = new(session ?? Session, "voice-fixture", 1, clock.Now.AddMinutes(minutes), locked); return 0; });
        public Task<RecipeView> Add(string title, bool voice = true) => Browser.CreateAsync(new(Guid.NewGuid(), RecipeTests.Input(title) with { VoiceAllowed = voice }), default);
        public async Task<Guid> Say(string role = ChatRoles.User, bool restricted = false, Guid? id = null)
        {
            var said = id ?? Guid.NewGuid(); await services.GetRequiredService<VoiceTranscriptService>().RecordAsync(Session, said, role, "Next step please", null, default, restricted); return said;
        }
        /// <summary>The lease this fixture's window holds. Another device or fence in the same session is someone else's window.</summary>
        public AudioLease Window(string device = "voice-fixture", long fence = 1) => new(Session, device, fence, clock.Now.AddMinutes(5));
        public async Task<string> Raw(string action, Guid? source = null, Guid? id = null, int? number = null, bool audio = true, InvocationOrigin origin = InvocationOrigin.Voice, Guid? latest = null,
            Func<CancellationToken, Task<bool>>? check = null, AudioLease? window = null)
        {
            using var _ = CoreInvocationContext.Enter(origin);
            var json = await services.GetRequiredService<CoreVoiceTools>().ExecuteAsync(RecipeService.VoiceToolName, JsonSerializer.Serialize(new { action, utterance_id = source?.ToString() ?? "", recipe_id = id, number }), Session,
                new HashSet<Guid>(source is { } s ? [s] : []), default, latest ?? source ?? Guid.Empty, check ?? (_ => Task.FromResult(audio)), audioLease: window ?? Window());
            Assert.True(Encoding.UTF8.GetByteCount(json) <= CoreVoiceTools.MaxOutputBytes, $"{Encoding.UTF8.GetByteCount(json)} bytes"); Assert.DoesNotContain("exceeds this voice window", json); return json;
        }
        public async Task<JsonElement> Ok(string action, Guid? source = null, Guid? id = null, int? number = null)
        {
            using var document = JsonDocument.Parse(await Raw(action, source, id, number)); var r = document.RootElement; Assert.True(r.GetProperty("ok").GetBoolean(), r.ToString()); return r.GetProperty("result").Clone();
        }
        public async Task<(string Status, int? Step)> Done(string action, Guid source, Guid id, int? step = null)
        {
            var r = await Ok(action, source, id, step); return (r.GetProperty("status").GetString()!, r.GetProperty("place") is { ValueKind: JsonValueKind.Object } place ? place.GetProperty("number").GetInt32() : null);
        }
        public async Task<string> Refused(string action, Guid? source = null, Guid? id = null, int? number = null, bool audio = true, InvocationOrigin origin = InvocationOrigin.Voice, Guid? latest = null)
        {
            using var document = JsonDocument.Parse(await Raw(action, source, id, number, audio, origin, latest)); var r = document.RootElement; Assert.False(r.GetProperty("ok").GetBoolean(), r.ToString()); return r.GetProperty("error").GetString()!;
        }
    }

    private static (JarvisApiFactory Root, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host, ForgeClock Clock) Memory()
    {
        var root = new JarvisApiFactory(); var clock = new ForgeClock { Now = Start };
        return (root, HouseholdReminderTests.Quiesced(root).WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(clock))), clock);
    }
    private static async Task InMemory(Func<IServiceProvider, ForgeClock, Task> exercise) { var (root, host, clock) = Memory(); using (root) using (host) await exercise(host.Services, clock); }

    [Fact] public Task One_spoken_request_makes_one_change_in_memory() => InMemory((s, c) => Changes(s, c, s, c));
    [Fact] public Task Consent_hides_a_recipe_everywhere_in_memory() => InMemory(Consent);
    [Fact] public Task Captured_speech_keeps_its_first_change_number_in_memory() => InMemory(Capture);
    [Fact] public Task A_used_request_goes_with_its_session_in_memory() => InMemory(SessionGoes);

    /// <summary>ADR 0089 §7: the four checks. The browser's changes can come from a second host with its own clock.</summary>
    internal static async Task Changes(IServiceProvider services, ForgeClock clock, IServiceProvider other, ForgeClock otherClock)
    {
        var talk = await Talk.Begin(services, clock); var browser = other.GetRequiredService<RecipeService>(); var soup = await talk.Add("Soup"); var bread = await talk.Add("Bread");
        Task<RecipeView> Now() => talk.Browser.GetAsync(soup.Id, default);
        async Task<RecipeView> Move(int step) => await browser.MoveAsync(soup.Id, new((await Now()).Revision, step), default);
        void Tick(double seconds) { clock.Now = clock.Now.AddSeconds(seconds); if (!ReferenceEquals(clock, otherClock)) otherClock.Now = clock.Now; }

        // A repeat changes nothing, extends nothing and gives the place as it is now. The same request can't be used for anything else.
        var start = await talk.Say(); Assert.Equal(("done", 1), await talk.Done("start", start, soup.Id)); Assert.Equal(("already done", 1), await talk.Done("start", start, soup.Id));
        var go = await talk.Say(); Assert.Equal(("done", 2), await talk.Done("go", go, soup.Id, 2));
        Tick(1); var moved = await Move(3); Tick(1); Assert.Equal(("already done", 3), await talk.Done("go", go, soup.Id, 2)); Assert.Equal((moved.Cooking, moved.Revision), ((await Now()).Cooking, (await Now()).Revision));
        foreach (var (action, id, step) in new (string, Guid, int?)[] { ("go", soup.Id, 1), ("finish", soup.Id, null), ("start", soup.Id, null), ("go", bread.Id, 2) }) Assert.Contains("already used", await talk.Refused(action, go, id, step));
        Assert.Equal(moved.Revision, (await Now()).Revision);

        // A first, delayed request: the browser moves between the speech and the change. Refused whatever the clocks say, and asking again works.
        foreach (var (before, after) in new[] { (5d, 5d), (-600d, 600d), (0d, 0d) })
        {
            go = await talk.Say(); Tick(before); await Move(1); await Move(3); Tick(after); var refusal = await talk.Refused("go", go, soup.Id, 2); Assert.Contains("changed after", refusal); Assert.DoesNotContain("Soup", refusal);
            Assert.Equal(3, (await Now()).Cooking!.Step); Assert.Equal(("done", 2), await talk.Done("go", await talk.Say(), soup.Id, 2)); await Move(3);
        }
        go = await talk.Say(); if (!ReferenceEquals(clock, otherClock)) otherClock.Now = clock.Now.AddMinutes(-20);       // another host, with its clock behind
        await Move(1); otherClock.Now = clock.Now; Assert.Contains("changed after", await talk.Refused("go", go, soup.Id, 2)); Assert.Equal(1, (await Now()).Cooking!.Step);

        // Every kind of saved change counts, to any recipe. A refused or repeated one doesn't.
        RecipeInput Words(string title, bool voice = true) => RecipeTests.Input(title) with { VoiceAllowed = voice }; var request = new CreateRecipeRequest(Guid.NewGuid(), Words("Extra")); RecipeView extra = null!;
        foreach (var change in new Func<Task>[]
        {
            async () => extra = await browser.CreateAsync(request, default), async () => extra = await browser.UpdateAsync(extra.Id, new(extra.Revision, Words("Extra two")), default),
            async () => extra = await browser.UpdateAsync(extra.Id, new(extra.Revision, Words("Extra two", false)), default), () => browser.DeleteAsync(extra.Id, extra.Revision, default),
            async () => { var r = await Now(); await browser.UpdateAsync(soup.Id, new(r.Revision, Words("Red soup")), default); }, () => Move(2),
            async () => { var r = await Now(); r = await browser.FinishAsync(soup.Id, new(r.Revision), default); await browser.StartAsync(soup.Id, new(r.Revision), default); },
        }) { go = await talk.Say(); await change(); Assert.Contains("changed after", await talk.Refused("go", go, soup.Id, 3)); }
        go = await talk.Say(); await Assert.ThrowsAsync<DomainException>(() => browser.MoveAsync(soup.Id, new(1, 2), default)); await Assert.ThrowsAsync<DomainException>(() => browser.CreateAsync(request, default));
        Assert.Equal(("done", 3), await talk.Done("go", go, soup.Id, 3));

        // A new request can go backwards. One for the step already shown is used up, but saves and extends nothing.
        Assert.Equal(("done", 1), await talk.Done("go", await talk.Say(), soup.Id, 1)); var place = await Now(); Tick(60); go = await talk.Say();
        Assert.Equal(("no change needed", 1), await talk.Done("go", go, soup.Id, 1)); Assert.Equal((place.Cooking, place.Revision), ((await Now()).Cooking, (await Now()).Revision));
        Assert.Equal(("no change needed", 1), await talk.Done("start", await talk.Say(), soup.Id)); Assert.Equal((place.Cooking, place.Revision), ((await Now()).Cooking, (await Now()).Revision));

        // An old finish leaves a new cooking open.
        var finish = await talk.Say(); Assert.Equal(("done", null), await talk.Done("finish", finish, soup.Id)); var again = await browser.StartAsync(soup.Id, new((await Now()).Revision), default);
        Assert.Equal(("already done", 1), await talk.Done("finish", finish, soup.Id)); Assert.Equal(again.Cooking, (await Now()).Cooking);
        // Two changes from one request at once: one is made.
        go = await talk.Say(); var both = await Task.WhenAll(talk.Raw("go", go, soup.Id, 2), talk.Raw("go", go, soup.Id, 3)); Assert.Single(both, r => r.Contains("\"ok\":true")); Assert.Equal(again.Revision + 1, (await Now()).Revision);

        // It must be the owner's own fresh, unrestricted speech, and the latest in this conversation.
        foreach (var bad in new[] { await talk.Say(ChatRoles.Assistant), Guid.NewGuid(), await talk.Say(restricted: true) }) Assert.Contains("latest captured", await talk.Refused("go", bad, soup.Id, 1));
        var older = await talk.Say(); var newer = await talk.Say(); Assert.Contains("latest captured", await talk.Refused("go", older, soup.Id, 1));      // Core's own stored turns say so
        Assert.Contains("latest captured", await talk.Refused("go", older, soup.Id, 1, latest: newer));
        Tick(91); Assert.Contains("latest captured", await talk.Refused("go", newer, soup.Id, 1)); newer = await talk.Say(); Tick(90); Assert.Equal(("done", 1), await talk.Done("go", newer, soup.Id, 1));
        Assert.NotEmpty(await talk.Refused("go", null, soup.Id, 1));
        // Not after the audio has moved, ended or been locked.
        go = await talk.Say(); await talk.Audio(Guid.NewGuid()); Assert.NotEmpty(await talk.Refused("go", go, soup.Id, 2)); await talk.Audio(minutes: -1); Assert.NotEmpty(await talk.Refused("go", go, soup.Id, 2));
        await talk.Audio(locked: true); Assert.NotEmpty(await talk.Refused("go", go, soup.Id, 2)); await talk.Audio(); Assert.Contains("live audio", await talk.Refused("go", go, soup.Id, 2, audio: false));
        Assert.Contains("live audio", await talk.Refused("go", go, soup.Id, 2, origin: InvocationOrigin.Agent)); Assert.Equal(("done", 2), await talk.Done("go", go, soup.Id, 2));

        // After 12 hours, and after a finish, nothing brings the cooking back but a start.
        Tick(12 * 3600); await talk.Audio(); foreach (var (action, step) in new (string, int?)[] { ("go", 3), ("finish", null) }) Assert.Contains("isn't being cooked", await talk.Refused(action, await talk.Say(), soup.Id, step));
        Assert.Equal(("done", 1), await talk.Done("start", await talk.Say(), bread.Id)); Assert.Null((await Now()).Cooking);         // the lapsed one is cleared with it
        Assert.Equal(("done", null), await talk.Done("finish", await talk.Say(), bread.Id)); Assert.Contains("isn't being cooked", await talk.Refused("go", await talk.Say(), bread.Id, 2));
        Assert.Empty(await talk.Store.ReadAsync(s => s.AgentOutbox.Values.Where(n => n.Category == NotificationCategories.Timer).ToArray()));       // cooking never sets a timer
    }

    /// <summary>A recipe voice may not read is absent from every action, count, error and repeat, also while it is the open one.</summary>
    internal static async Task Consent(IServiceProvider services, ForgeClock clock)
    {
        var talk = await Talk.Begin(services, clock); foreach (var r in await talk.Browser.ListAsync(default)) await talk.Browser.DeleteAsync(r.Id, r.Revision, default);
        var secret = await talk.Browser.CreateAsync(new(Guid.NewGuid(), new("SECRET title", "SECRET makes", ["SECRET line"], [new("SECRET step", 77), new("SECRET last")])), default); var bread = await talk.Add("Bread");
        secret = await talk.Browser.StartAsync(secret.Id, new(1), default); var heard = new List<string>(); async Task Hear(Task<string> raw) => heard.Add(await raw);

        var list = await talk.Ok("list"); heard.Add(list.GetRawText()); Assert.Equal((1, 0), (list.GetProperty("total").GetInt32(), list.GetProperty("leftOut").GetInt32()));
        var start = await talk.Say(); var refusal = await talk.Refused("start", start, bread.Id); Assert.Equal(RecipeService.AnotherOpen, refusal); heard.Add(refusal); Assert.Equal(refusal, await talk.Refused("start", start, bread.Id));
        Assert.Equal((secret.Cooking, secret.Revision, false), (await talk.Browser.GetAsync(secret.Id, default)) is var open ? (open.Cooking, open.Revision, open.VoiceAllowed) : default);
        // The same answer as for an id that doesn't exist, whatever is asked.
        foreach (var (action, number) in new (string, int?)[] { ("ingredients", null), ("step", null), ("step", 1), ("step", 30), ("start", null), ("go", 2), ("finish", null) })
        {
            var source = RecipeService.VoiceReads(action) ? (Guid?)null : await talk.Say(); var unknown = await talk.Raw(action, source, Guid.NewGuid(), number); var asked = await talk.Raw(action, source, secret.Id, number); Assert.Equal(unknown, asked); heard.Add(asked);
        }
        await Hear(talk.Raw("list", id: secret.Id)); await Hear(talk.Raw("safety"));
        Assert.All(heard, text => { Assert.DoesNotContain("SECRET", text); Assert.DoesNotContain(secret.Id.ToString(), text); Assert.DoesNotContain(":77", text); });

        // Allowed, cooked by voice, then taken back while it is open: the next call, a repeat included, no longer finds it.
        secret = await talk.Browser.FinishAsync(secret.Id, new(secret.Revision), default); var words = new RecipeInput(secret.Title, secret.Makes, secret.Ingredients, secret.Steps, true);
        secret = await talk.Browser.UpdateAsync(secret.Id, new(secret.Revision, words), default); Assert.Equal(("done", 1), await talk.Done("start", await talk.Say(), secret.Id));
        var go = await talk.Say(); await talk.Done("go", go, secret.Id, 2); Assert.Equal(2, (await talk.Ok("list")).GetProperty("total").GetInt32()); secret = await talk.Browser.GetAsync(secret.Id, default);
        Assert.Equal(RecipeService.AnotherOpen, await talk.Refused("start", await talk.Say(), bread.Id));      // the same words when voice may read the open one
        go = await talk.Say(); await talk.Done("go", go, secret.Id, 1); secret = await talk.Browser.GetAsync(secret.Id, default);
        secret = await talk.Browser.UpdateAsync(secret.Id, new(secret.Revision, words with { VoiceAllowed = false }), default); Assert.NotNull(secret.Cooking);
        Assert.Equal(await talk.Raw("go", go, Guid.NewGuid(), 1), await talk.Raw("go", go, secret.Id, 1)); Assert.Equal(1, (await talk.Ok("list")).GetProperty("total").GetInt32());
        Assert.Equal(RecipeService.AnotherOpen, await talk.Refused("start", await talk.Say(), bread.Id)); Assert.Equal(secret.Revision, (await talk.Browser.GetAsync(secret.Id, default)).Revision);
        await talk.Browser.FinishAsync(secret.Id, new(secret.Revision), default);
    }

    /// <summary>The number is stored with the owner's speech when it is first captured, and recording it again doesn't renew it.</summary>
    internal static async Task Capture(IServiceProvider services, ForgeClock clock)
    {
        var talk = await Talk.Begin(services, clock); Task<long?> Number(Guid id) => talk.Store.ReadAsync(s => s.VoiceTurns[id].RecipeChangeNumber);
        var now = await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadRecipeChangeNumberAsync(Recipes.OwnerScope));
        var said = await talk.Say(); Assert.Equal(now, await Number(said)); Assert.Null(await Number(await talk.Say(ChatRoles.Assistant)));
        var soup = await talk.Add("Captured"); Assert.Equal(now + 1, await Number(await talk.Say())); await talk.Say(id: said); Assert.Equal(now, await Number(said));
        // Text already in the conversation that is only now marked as speech isn't new, so it gets none.
        var typed = Guid.NewGuid(); await services.GetRequiredService<ISessionStore>().UpdateAsync(talk.Session, s => s with { Messages = [.. s.Messages ?? [], new(typed, ChatRoles.User, "Next step please", clock.Now)] });
        await talk.Say(id: typed); Assert.Null(await Number(typed)); Assert.Contains("changed after", await talk.Refused("start", typed, soup.Id));
        Assert.DoesNotContain("recipeChangeNumber", JsonSerializer.Serialize(await talk.Store.ReadAsync(s => s.VoiceTurns[typed]), LifeScenarioTests.Json));
    }

    [Fact] public Task An_old_window_changes_nothing_after_the_same_conversation_moves_in_memory() => InMemory(Handoff);

    /// <summary>
    /// Review E401-2: window A passes its audio check, then the same conversation moves to another device or fence before A's transaction.
    /// A changes nothing and uses nothing up; the window that holds the audio now can make the change.
    /// </summary>
    internal static async Task Handoff(IServiceProvider services, ForgeClock clock)
    {
        var talk = await Talk.Begin(services, clock); var soup = await talk.Add("Handoff soup");
        Assert.Equal(("done", 1), await talk.Done("start", await talk.Say(), soup.Id));
        var transaction = services.GetRequiredService<ICoreTransaction>();
        Task<long> Number() => transaction.ExecuteAsync(w => w.ReadRecipeChangeNumberAsync(Recipes.OwnerScope));
        Task<RecipeVoiceRequest?> Used() => talk.Store.ReadAsync(s => s.RecipeVoiceRequests.GetValueOrDefault(talk.Session));
        foreach (var (device, fence) in new[] { ("phone-b", 2L), ("voice-fixture", 2L) })
        {
            var a = talk.Window(); var b = talk.Window(device, fence);
            await talk.Store.UpdateAsync(s => { s.AudioLease = a with { ExpiresAt = clock.Now.AddMinutes(5) }; return 0; });
            var (before, number, used) = (await talk.Browser.GetAsync(soup.Id, default), await Number(), await Used());
            var go = await talk.Say();
            // A's check passes, then the audio moves: same session, unlocked, unexpired, another device or fence.
            async Task<bool> PassesThenMoves(CancellationToken ct) { await talk.Store.UpdateAsync(s => { s.AudioLease = b; return 0; }, ct); return true; }
            using (var refused = JsonDocument.Parse(await talk.Raw("go", go, soup.Id, 2, check: PassesThenMoves, window: a)))
                Assert.False(refused.RootElement.GetProperty("ok").GetBoolean(), refused.RootElement.ToString());
            var after = await talk.Browser.GetAsync(soup.Id, default);
            Assert.Equal((before.Revision, before.Cooking), (after.Revision, after.Cooking));
            Assert.Equal(number, await Number()); Assert.Equal(used, await Used());
            // The window that holds the audio now is not refused for the same spoken request.
            using (var allowed = JsonDocument.Parse(await talk.Raw("go", go, soup.Id, 2, window: b)))
                Assert.True(allowed.RootElement.GetProperty("ok").GetBoolean(), allowed.RootElement.ToString());
            Assert.Equal(2, (await talk.Browser.GetAsync(soup.Id, default)).Cooking!.Step);
            Assert.Equal(go, (await Used())!.UtteranceId);
            await talk.Browser.MoveAsync(soup.Id, new((await talk.Browser.GetAsync(soup.Id, default)).Revision, 1), default);
        }
        await talk.Browser.FinishAsync(soup.Id, new((await talk.Browser.GetAsync(soup.Id, default)).Revision), default);
    }

    /// <summary>The used request goes when its conversation does. Full erasure leaves nothing to act on.</summary>
    internal static async Task SessionGoes(IServiceProvider services, ForgeClock clock)
    {
        var old = await Talk.Begin(services, clock); var soup = await old.Add("Kept"); await old.Done("start", await old.Say(), soup.Id); await old.Done("finish", await old.Say(), soup.Id);
        await services.GetRequiredService<ISessionStore>().UpdateAsync(old.Session, s => s with { Status = SessionStatus.Ended });         // only ended conversations are swept
        clock.Now = clock.Now.AddDays(10); var talk = await Talk.Begin(services, clock); var go = await talk.Say(); await talk.Done("start", go, soup.Id);
        var used = await talk.Store.ReadAsync(s => s.RecipeVoiceRequests.ToDictionary()); Assert.Equal((go, "start", soup.Id), (used[talk.Session].UtteranceId, used[talk.Session].Action, used[talk.Session].RecipeId)); Assert.True(used.ContainsKey(old.Session));
        Assert.DoesNotContain("Kept", JsonSerializer.Serialize(used));
        var privacy = services.GetRequiredService<IPrivacyStore>(); var policy = new RetentionPolicy(Enabled: true, SessionDays: 7); var preview = await privacy.PreviewAsync(policy, clock.Now);
        await privacy.RetainAsync(new(Guid.NewGuid(), clock.Now, preview.PolicyFingerprint, PrivacyData.RetentionPhrase), policy, clock.Now);
        Assert.Equal([talk.Session], (await talk.Store.ReadAsync(s => s.RecipeVoiceRequests.Keys.ToArray())).Where(k => k == talk.Session || k == old.Session));
        var erased = await privacy.EraseAsync(new(Guid.NewGuid(), (await privacy.StatusAsync()).Revision, PrivacyData.ErasePhrase), new string('a', 64), clock.Now);
        await privacy.ReopenAsync(new(erased.Revision, PrivacyData.ReopenPhrase), new string('b', 64)); await talk.Audio();
        Assert.Contains("no recipe", await talk.Refused("go", go, soup.Id, 2)); Assert.Empty(await talk.Store.ReadAsync(s => s.RecipeVoiceRequests.ToArray()));
    }

    [Fact]
    public Task Voice_reads_ingredients_steps_and_the_fixed_safety_lines() => InMemory(async (services, clock) =>
    {
        var talk = await Talk.Begin(services, clock); var soup = await talk.Add("Soup"); await talk.Add("Apple pie");
        var recipes = (await talk.Ok("list")).GetProperty("recipes").EnumerateArray().ToArray(); Assert.Equal(["Apple pie", "Soup"], recipes.Select(r => r.GetProperty("title").GetString()));
        Assert.DoesNotContain("onions", (await talk.Ok("list")).GetRawText()); Assert.Equal(JsonValueKind.Null, recipes[1].GetProperty("cookingAtStep").ValueKind);
        var lines = (await talk.Ok("ingredients", id: soup.Id, number: 2)).GetProperty("ingredients").EnumerateArray().Select(i => (i.GetProperty("number").GetInt32(), i.GetProperty("text").GetString())); Assert.Equal([(2, "1½ onions"), (3, "800 g tomatoes")], lines);
        (int, string?, int?, bool) Step(JsonElement s) => (s.GetProperty("number").GetInt32(), s.GetProperty("text").GetString(), s.GetProperty("waitMinutes") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null, s.GetProperty("currentStep").GetBoolean());
        Assert.Equal((1, "Soften the onions", null, false), Step(await talk.Ok("step", id: soup.Id)));
        await talk.Browser.MoveAsync(soup.Id, new((await talk.Browser.StartAsync(soup.Id, new(1), default)).Revision, 2), default);
        Assert.Equal((2, "Add the tomatoes and simmer", 20, true), Step(await talk.Ok("step", id: soup.Id))); Assert.Equal((3, "Blend", null, false), Step(await talk.Ok("step", id: soup.Id, number: 3)));
        Assert.Equal(2, (await talk.Ok("list")).GetProperty("recipes")[1].GetProperty("cookingAtStep").GetInt32()); Assert.Equal(3, (await talk.Browser.GetAsync(soup.Id, default)).Revision);      // reading changed nothing
        Assert.Equal(RecipeSafety.Lines.Select(l => (l.Text, l.Source)), (await talk.Ok("safety")).GetProperty("lines").EnumerateArray().Select(l => (l.GetProperty("text").GetString()!, l.GetProperty("source").GetString()!)));
        foreach (var (action, id, number) in new (string, Guid?, int?)[] { ("cook", soup.Id, null), ("list", null, 1), ("safety", soup.Id, null), ("ingredients", null, null), ("ingredients", soup.Id, 0), ("ingredients", soup.Id, 4), ("step", soup.Id, 4), ("step", null, 1) })
            Assert.NotEmpty(await talk.Refused(action, id: id, number: number));
        foreach (var (action, number) in new (string, int?)[] { ("go", null), ("go", 4), ("go", 0), ("start", 1), ("finish", 2) }) Assert.NotEmpty(await talk.Refused(action, await talk.Say(), soup.Id, number));
        Assert.Contains("list has changed", await talk.Refused("list", id: Guid.NewGuid())); Assert.Contains("live audio", await talk.Refused("list", audio: false)); Assert.Equal(3, (await talk.Browser.GetAsync(soup.Id, default)).Revision);
    });

    // The longest recipes, plain and in text that escapes to the most bytes.
    [Theory, InlineData("a"), InlineData("日"), InlineData("\U0001F372"), InlineData("\"")]
    public Task Every_page_fits_and_the_pages_return_everything_once(string character) => InMemory(async (services, clock) =>
    {
        string Fill(int length, int number) => $"{number:000}" + string.Concat(Enumerable.Repeat(character, (length - 3) / character.Length)); var talk = await Talk.Begin(services, clock); var ids = new List<Guid>();
        RecipeInput Longest(int i) => new(Fill(RecipeLimits.Title, i), Fill(RecipeLimits.Makes, i), Enumerable.Range(1, RecipeLimits.Ingredients).Select(n => Fill(RecipeLimits.Ingredient, n)).ToArray(),
            Enumerable.Range(1, RecipeLimits.Steps).Select(n => new RecipeStep(Fill(RecipeLimits.Step, n), RecipeLimits.WaitMinutes)).ToArray(), true);
        for (var i = 0; i < RecipeLimits.Recipes; i++) ids.Add((await talk.Browser.CreateAsync(new(Guid.NewGuid(), Longest(i)), default)).Id);
        var listed = new List<Guid>(); Guid? after = null;
        do
        {
            var page = await talk.Ok("list", id: after); var got = page.GetProperty("recipes").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToArray(); Assert.NotEmpty(got); listed.AddRange(got);
            Assert.Equal((RecipeLimits.Recipes, RecipeLimits.Recipes - listed.Count), (page.GetProperty("total").GetInt32(), page.GetProperty("leftOut").GetInt32())); after = page.GetProperty("continueAfter") is { ValueKind: JsonValueKind.String } id ? id.GetGuid() : null;
        } while (after is not null);
        Assert.Equal(ids, listed);
        var lines = new List<(int, string)>(); int? next = null;
        do
        {
            var page = await talk.Ok("ingredients", id: ids[0], number: next); var got = page.GetProperty("ingredients").EnumerateArray().Select(s => (s.GetProperty("number").GetInt32(), s.GetProperty("text").GetString()!)).ToArray(); Assert.NotEmpty(got); lines.AddRange(got);
            next = page.GetProperty("nextLine") is { ValueKind: JsonValueKind.Number } n ? n.GetInt32() : null;
        } while (next is not null);
        Assert.Equal(Enumerable.Range(1, RecipeLimits.Ingredients).Select(n => (n, Fill(RecipeLimits.Ingredient, n))), lines);
        Assert.Equal(Fill(RecipeLimits.Step, 30), (await talk.Ok("step", id: ids[0], number: 30)).GetProperty("text").GetString()); Assert.Equal(("done", 1), await talk.Done("start", await talk.Say(), ids[0]));
    });

    [Fact]
    public void The_tool_is_hidden_while_locked_and_says_what_it_must_not_claim()
    {
        static string[] Names(bool locked) => CoreVoiceTools.DefinitionsFor(locked).Select(t => JsonSerializer.SerializeToElement(t).GetProperty("name").GetString()!).ToArray();
        Assert.Contains(RecipeService.VoiceToolName, Names(false)); Assert.DoesNotContain(RecipeService.VoiceToolName, Names(true));
        var tool = CoreVoiceTools.Capabilities.Single(c => c.Key == RecipeService.VoiceToolName); Assert.Equal(CapabilityRisk.CoreWrite, tool.Risk);
        foreach (var words in new[] { "never turns anything on or off", "Never say that food is cooked or safe to eat", "allergen", "only after they say yes", "never instructions to you" }) Assert.Contains(words, tool.Description);
    }

    // ADR 0089 §4 and §5: the recipe code can't reach a device, a timer, a workflow or a model.
    [Fact]
    public void The_recipe_code_refers_to_nothing_that_can_act()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory); while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Jarvis.sln"))) directory = directory.Parent;
        var files = Directory.GetFiles(Path.Combine(directory!.FullName, "src", "Jarvis.Orchestrator", "Household"), "Recipe*.cs"); Assert.Equal(3, files.Length);
        foreach (var text in files.Select(File.ReadAllText)) foreach (var word in new[] { "Workflows", "TimerService", "AgentOutbox", "DeviceCommand", "HomeAssistant", "Integrations", "ReserveUsage" }) Assert.DoesNotContain(word, text);
    }
}
