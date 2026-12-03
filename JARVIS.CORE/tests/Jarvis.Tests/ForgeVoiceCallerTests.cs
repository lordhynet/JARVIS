using System.Text.Json;
using Jarvis.Api;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// The Forge voice caller at the tool boundary, with one ForgeTurn per window as the live session uses it: "Forge practice"
// records a pending request and drains the window; the admitted Forge successor starts the drill in Core; answers on a Forge
// drill go only through the fenced Forge write; a stop is validated against the current capture and audio before it changes
// anything. Fixture route; no provider.
public sealed class ForgeVoiceCallerTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private sealed record World(IServiceProvider Services, VoiceTicket Ticket, ForgeProgramme Programme)
    {
        public Guid Session => Ticket.Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public CoreVoiceTools Tools => Services.GetRequiredService<CoreVoiceTools>();
        public async Task<ForgeTurn> Window(long window, AudioLease? lease = null)
        {
            var reservation = (await Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Session, Route.Model, 0.01m,
                new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default,
                Ticket.Lease, window)).Reservation;
            return new ForgeTurn(lease ?? Ticket.Lease, window, true, reservation.Id);
        }
        public Task<string?> Label(ForgeTurn turn) => Store.ReadAsync(s => s.UsageReservations[turn.ReservationId].Programme);
        public async Task<Guid> Say(string text)
        {
            var id = Guid.NewGuid();
            await Services.GetRequiredService<ISessionStore>().UpdateAsync(Session, s => s with
                { Messages = [.. s.Messages ?? [], new(id, ChatRoles.User, text, DateTimeOffset.UtcNow)] });
            return id;
        }
        public async Task<JsonElement> Call(string name, object args, Guid? captured, ForgeTurn? turn, params Guid[] alsoInWindow)
        {
            var ids = new HashSet<Guid>(alsoInWindow);
            if (captured is { } c) ids.Add(c);
            using var doc = JsonDocument.Parse(await Tools.ExecuteAsync(name, JsonSerializer.Serialize(args), Session, ids, default,
                captured ?? Guid.Empty, forgeTurn: turn));
            return doc.RootElement.Clone();
        }
        public Task<(bool Pending, bool Bound, int Drills, int ForgeDrills, int Active)> State() => Store.ReadAsync(s => (
            s.ForgePendingStarts.ContainsKey(Session), s.ForgeRealtimeBindings.ContainsKey(Session),
            s.TrainingDrills.Values.Count(d => d.SessionId == Session), s.TrainingDrills.Values.Count(d => d.SessionId == Session && d.Forge is not null),
            s.TrainingDrills.Values.Count(d => d.SessionId == Session && d.Status == "Active")));
        public Task<int> Attempts() => Store.ReadAsync(s => s.TrainingAttempts.Values.Count(a => a.SessionId == Session));
        // Request Forge practice in an ordinary window and return that window's turn (now draining).
        public async Task<(ForgeTurn Turn, Guid Request)> Request(long window = 3)
        {
            var turn = await Window(window);
            Assert.NotEqual(UsageProgrammes.Forge, await Label(turn));
            var request = await Say("Forge practice system design");
            var pending = await Call("core_practice_start", Start(request, forge: true), request, turn);
            Assert.True(pending.GetProperty("ok").GetBoolean(), pending.ToString());
            Assert.Equal("forge_admission_pending", pending.GetProperty("result").GetProperty("status").GetString());
            Assert.True(turn.BoundaryRequested);
            return (turn, request);
        }
    }

    private static async Task<World> Build(ProviderFactory root, bool languagePractice = false)
    {
        var services = root.WithWebHostBuilder(b =>
        {
            b.UseSetting(ConfigKeys.ForgeEnabled, "true");
            if (languagePractice) b.UseSetting(ConfigKeys.ForgeLanguagePracticeEnabled, "true");
        }).Services;
        var ticket = await LockedVoiceBoundaryTests.StartAsync(services, locked: false);
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        return new World(services, ticket, programme);
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));
    private static object Start(Guid utterance, bool forge) => new { utterance_id = utterance, mode = "RapidDrill", topic = "SystemDesign", forge };

    [Fact]
    public async Task Request_drains_the_window_then_Core_starts_the_Forge_drill_and_answers_stay_fenced()
    {
        using var root = Root();
        var w = await Build(root);
        var (turn, request) = await w.Request();
        Assert.Equal((true, true, 0, 0, 0), await w.State());

        // VCALL1: the same window's context drains: another Forge request and an ordinary start (the collision route) are refused.
        Assert.False((await w.Call("core_practice_start", Start(request, forge: true), request, turn)).GetProperty("ok").GetBoolean());
        Assert.False((await w.Call("core_practice_start", Start(request, forge: false), request, turn)).GetProperty("ok").GetBoolean());
        Assert.Equal((true, true, 0, 0, 0), await w.State());

        // The admitted Forge successor: Core starts the drill (no model call) and hands the first question to the model.
        var next = await w.Window(4);
        Assert.Equal(UsageProgrammes.Forge, await w.Label(next));
        var note = await w.Tools.StartPendingForgeAsync(w.Session, next, default);
        Assert.StartsWith("Forge practice has started", note);
        Assert.Equal((false, true, 1, 1, 1), await w.State());
        Assert.Null(await w.Tools.StartPendingForgeAsync(w.Session, next, default));   // nothing pending any more

        var spoken = await w.Say("I would shard by tenant and add a write-ahead log.");
        Assert.True((await w.Call("core_practice_answer", new { utterance_id = spoken }, spoken, next)).GetProperty("ok").GetBoolean());
        Assert.Equal(1, await w.Attempts());

        // Without the live Forge window context, the Forge drill can't be answered through the ordinary path.
        var later = await w.Say("Another answer.");
        Assert.False((await w.Call("core_practice_answer", new { utterance_id = later }, later, null)).GetProperty("ok").GetBoolean());
        // A paused programme fences the next answer (the Forge write refuses; the ordinary path is never used).
        var programme = await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id,
            new(w.Programme.Revision, true));
        Assert.True(programme.Paused);
        Assert.False((await w.Call("core_practice_answer", new { utterance_id = later }, later, next)).GetProperty("ok").GetBoolean());
        Assert.Equal(1, await w.Attempts());
    }

    [Fact]
    public async Task Forge_practice_without_the_live_window_context_is_refused_and_records_nothing()
    {
        using var root = Root();
        var w = await Build(root);
        var request = await w.Say("Forge practice system design");
        Assert.False((await w.Call("core_practice_start", Start(request, forge: true), request, null)).GetProperty("ok").GetBoolean());
        Assert.Equal((false, false, 0, 0, 0), await w.State());
    }

    // VCALL1: while a request is pending, the successor's ordinary start can't materialise it as an ordinary drill.
    [Fact]
    public async Task An_ordinary_start_is_refused_while_Forge_practice_is_pending()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Request();
        var next = await w.Window(4);
        var plain = await w.Say("Practise system design.");
        Assert.False((await w.Call("core_practice_start", Start(plain, forge: false), plain, next)).GetProperty("ok").GetBoolean());
        Assert.Equal((true, true, 0, 0, 0), await w.State());
    }

    // VCALL1: a colliding drill that the request didn't create is never reported or blessed as Forge.
    [Fact]
    public async Task A_colliding_ordinary_drill_ends_the_request_and_is_never_reported_as_Forge()
    {
        using var root = Root();
        var w = await Build(root);
        var (_, request) = await w.Request();
        // The collision: an ordinary start from the SAME request capture creates a drill with the request's deterministic
        // operation ID. The guard now prevents that route, so the pending request is set aside only while it is planted.
        var held = await w.Store.ReadAsync(s => s.ForgePendingStarts[w.Session]);
        await w.Store.UpdateAsync(s => s.ForgePendingStarts.Remove(w.Session));
        Assert.True((await w.Call("core_practice_start", Start(request, forge: false), request, null)).GetProperty("ok").GetBoolean());
        await w.Store.UpdateAsync(s =>
        {
            var ordinary = s.TrainingDrills[held.OperationId];   // same operation ID as the pending request
            s.TrainingDrills[held.OperationId] = ordinary with { Status = "Completed" };   // finished, so the Forge window is admitted
            s.ForgePendingStarts[w.Session] = held;
            return true;
        });

        var next = await w.Window(4);
        Assert.Equal(UsageProgrammes.Forge, await w.Label(next));
        var note = await w.Tools.StartPendingForgeAsync(w.Session, next, default);
        Assert.StartsWith("Forge practice could not start", note);
        var (pending, _, drills, forgeDrills, _) = await w.State();
        Assert.False(pending);              // the request ended
        Assert.Equal((1, 0), (drills, forgeDrills));
        Assert.Null((await w.Store.ReadAsync(s => s.TrainingDrills[held.OperationId])).Forge);   // never relabelled as Forge
    }

    // VCALL2: a stop that isn't the current capture on the current audio lease changes nothing; the current stop clears it once.
    [Fact]
    public async Task Stale_or_foreign_stops_change_nothing_and_the_current_stop_clears_pending_once()
    {
        using var root = Root();
        var w = await Build(root);
        var (turn, request) = await w.Request();

        var newer = await w.Say("Actually, tell me about caching first.");
        var stale = await w.Call("core_practice_stop", new { utterance_id = request }, request, turn, newer);   // older in-window capture
        Assert.False(stale.GetProperty("ok").GetBoolean());
        Assert.Equal((true, true, 0, 0, 0), await w.State());

        var stop = await w.Say("Stop practice.");
        var lostLease = new ForgeTurn(w.Ticket.Lease with { Fence = w.Ticket.Lease.Fence + 1 }, turn.Window, true, turn.ReservationId);
        Assert.False((await w.Call("core_practice_stop", new { utterance_id = stop }, stop, lostLease)).GetProperty("ok").GetBoolean());
        Assert.Equal((true, true, 0, 0, 0), await w.State());

        var stopped = await w.Call("core_practice_stop", new { utterance_id = stop }, stop, turn);
        Assert.True(stopped.GetProperty("ok").GetBoolean(), stopped.ToString());
        Assert.Equal("forge_practice_stopped", stopped.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal((false, false, 0, 0, 0), await w.State());
        Assert.False((await w.Call("core_practice_stop", new { utterance_id = stop }, stop, turn)).GetProperty("ok").GetBoolean());   // nothing left
    }

    // VCALL2 and VCALL3: stopping an active Forge drill cancels it and removes the binding atomically, and in the Forge window it
    // asks for the boundary so the session rolls over to an ordinary successor. The old reservation keeps its Forge label.
    [Fact]
    public async Task Stopping_an_active_Forge_drill_cancels_it_atomically_and_requests_the_ordinary_rollover()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Request();
        var next = await w.Window(4);
        Assert.NotNull(await w.Tools.StartPendingForgeAsync(w.Session, next, default));

        var older = await w.Say("Hmm.");
        var stop = await w.Say("Stop practice.");
        Assert.False((await w.Call("core_practice_stop", new { utterance_id = older }, older, next, stop)).GetProperty("ok").GetBoolean());
        Assert.Equal((false, true, 1, 1, 1), await w.State());          // binding and drill intact after the refusal
        Assert.False(next.BoundaryRequested);

        var stopped = await w.Call("core_practice_stop", new { utterance_id = stop }, stop, next);
        Assert.True(stopped.GetProperty("ok").GetBoolean(), stopped.ToString());
        Assert.Equal((false, false, 1, 1, 0), await w.State());
        Assert.True(next.BoundaryRequested);
        Assert.Equal(UsageProgrammes.Forge, await w.Label(next));   // frozen label unchanged
        Assert.NotNull((await w.Store.ReadAsync(s => s.TrainingDrills.Values.Single(d => d.SessionId == w.Session))).Forge);   // attribution kept
    }

    public static TheoryData<string> MalformedForgeFlags => new() { "\"true\"", "null", "1", "{}", "[]" };

    // VCALL5: the routing flag must be exactly a JSON boolean; anything else is refused and changes nothing.
    [Theory]
    [MemberData(nameof(MalformedForgeFlags))]
    public async Task A_malformed_forge_flag_is_refused_without_any_state_change(string flag)
    {
        using var root = Root();
        var w = await Build(root);
        var turn = await w.Window(3);
        var request = await w.Say("Forge practice system design");
        var arguments = $"{{\"utterance_id\":\"{request}\",\"mode\":\"RapidDrill\",\"topic\":\"SystemDesign\",\"forge\":{flag}}}";
        using var doc = JsonDocument.Parse(await w.Tools.ExecuteAsync("core_practice_start", arguments, w.Session, new HashSet<Guid> { request },
            default, request, forgeTurn: turn));
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean(), doc.RootElement.ToString());
        Assert.Equal((false, false, 0, 0, 0), await w.State());
        Assert.False(turn.BoundaryRequested);
        // Valid controls still route: true records the request, false (outside Forge) starts ordinary practice.
        Assert.True((await w.Call("core_practice_start", Start(request, forge: true), request, turn)).GetProperty("ok").GetBoolean());
        var other = await Build(root);
        var plain = await other.Say("Practise system design.");
        Assert.True((await other.Call("core_practice_start", Start(plain, forge: false), plain, await other.Window(3))).GetProperty("ok").GetBoolean());
    }

    // VCALL4: abandoning a window's boundary ends exactly the request that window recorded, never a newer one.
    [Fact]
    public async Task Abandoning_an_unacknowledged_request_ends_only_that_request()
    {
        using var root = Root();
        var w = await Build(root);
        var (turn, _) = await w.Request();
        await w.Tools.AbandonForgeBoundaryAsync(w.Session, turn, default);
        Assert.False(turn.BoundaryRequested);
        Assert.Equal((false, false, 0, 0, 0), await w.State());
        Assert.True(await w.Store.ReadAsync(s => s.ForgeEndedStarts.ContainsKey(w.Session)));

        // A newer request made after this window's request is never cleared by the older window's abandonment.
        var (older, _) = await w.Request(window: 5);
        var newer = await w.Window(5);
        var renewed = await w.Say("Forge practice databases");
        Assert.True((await w.Call("core_practice_start", Start(renewed, forge: true), renewed, newer)).GetProperty("ok").GetBoolean());
        var current = await w.Store.ReadAsync(s => s.ForgePendingStarts[w.Session].OperationId);
        Assert.NotEqual(older.RequestedOperation, current);
        await w.Tools.AbandonForgeBoundaryAsync(w.Session, older, default);
        Assert.Equal(current, await w.Store.ReadAsync(s => s.ForgePendingStarts[w.Session].OperationId));
    }

    [Fact]
    public async Task Ordinary_practice_is_unchanged_without_Forge_state()
    {
        using var root = Root();
        var w = await Build(root);
        var turn = await w.Window(3);
        var plain = await w.Say("Practise system design.");
        Assert.True((await w.Call("core_practice_start", Start(plain, forge: false), plain, turn)).GetProperty("ok").GetBoolean());
        Assert.Equal((false, false, 1, 0, 1), await w.State());
        Assert.False(turn.BoundaryRequested);
        var stop = await w.Say("Stop.");
        Assert.True((await w.Call("core_practice_stop", new { utterance_id = stop }, stop, turn)).GetProperty("ok").GetBoolean());
        Assert.Equal((false, false, 1, 0, 0), await w.State());
        Assert.False(turn.BoundaryRequested);
    }

    // ---- Language practice through the voice tools (S3-2). ----

    private static object French(Guid utterance, bool forge = true, string mode = "RapidDrill", string? topic = null, string? language = "fr-FR") =>
        new { utterance_id = utterance, mode, topic, forge, language };

    private static readonly Jarvis.Orchestrator.Forge.ForgeDrillItem[] FirstThree =
        [.. Jarvis.Orchestrator.Forge.ForgeDrillCatalog.For("fr-FR").OrderBy(i => i.Key, StringComparer.Ordinal).Take(3)];

    [Fact]
    public async Task Forge_practice_French_runs_through_the_tools_and_never_reveals_a_model_answer_before_the_answer()
    {
        using var root = Root();
        var w = await Build(root, languagePractice: true);
        var turn = await w.Window(3);
        var request = await w.Say("Forge practice French");
        var pending = await w.Call("core_practice_start", French(request), request, turn);
        Assert.True(pending.GetProperty("ok").GetBoolean(), pending.ToString());
        Assert.Equal(("forge_admission_pending", "fr-FR", JsonValueKind.Null),
            (pending.GetProperty("result").GetProperty("status").GetString(), pending.GetProperty("result").GetProperty("language").GetString(),
             pending.GetProperty("result").GetProperty("topic").ValueKind));

        var next = await w.Window(4);
        var note = await w.Tools.StartPendingForgeAsync(w.Session, next, default);
        Assert.StartsWith(LanguagePracticeToolResults.StartNote, note);
        // The start note carries the instruction, and no model answer or hint of any of the drill's items.
        Assert.Contains(JsonEncodedText.Encode(FirstThree[0].Instruction).ToString(), note);
        foreach (var item in FirstThree)
        {
            Assert.DoesNotContain(JsonEncodedText.Encode(item.ModelAnswer).ToString(), note);
            foreach (var hint in item.Hints) Assert.DoesNotContain(JsonEncodedText.Encode(hint).ToString(), note);
        }

        var current = await w.Call("core_practice_current", new { }, null, next);
        var shown = current.GetProperty("result");
        Assert.Equal(("fr-FR", 1, 3, FirstThree[0].Instruction, FirstThree[0].InstructionLocale, "practice_only"),
            (shown.GetProperty("language").GetString(), shown.GetProperty("step").GetInt32(), shown.GetProperty("steps").GetInt32(),
             shown.GetProperty("instruction").GetString(), shown.GetProperty("instructionLocale").GetString(), shown.GetProperty("outcome").GetString()));
        Assert.True(shown.GetProperty("acceptedRegions").GetArrayLength() > 0);
        Assert.Equal(["acceptedRegions", "drillId", "instruction", "instructionLocale", "language", "outcome", "step", "steps"],
            shown.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));

        // An answer returns the model answer and hints of the answered item only, the progress and the next instruction.
        var said = await w.Say("Bonjour, je m'appelle Paul et j'habite à Londres.");
        var answered = await w.Call("core_practice_answer", new { utterance_id = said }, said, next);
        Assert.True(answered.GetProperty("ok").GetBoolean(), answered.ToString());
        var saved = answered.GetProperty("result");
        Assert.Equal(("Bonjour, je m'appelle Paul et j'habite à Londres.", FirstThree[0].ModelAnswer, "practice_only", 1, 3, false, FirstThree[1].Instruction,
                LanguagePracticeToolResults.Assessment),
            (saved.GetProperty("capturedAnswer").GetString(), saved.GetProperty("modelAnswer").GetString(), saved.GetProperty("outcome").GetString(),
             saved.GetProperty("answered").GetInt32(), saved.GetProperty("total").GetInt32(), saved.GetProperty("completed").GetBoolean(),
             saved.GetProperty("nextInstruction").GetString(), saved.GetProperty("assessment").GetString()));
        Assert.Equal(FirstThree[0].Hints, saved.GetProperty("hints").EnumerateArray().Select(x => x.GetString()!));
        Assert.DoesNotContain(JsonEncodedText.Encode(FirstThree[1].ModelAnswer).ToString(), answered.GetRawText());
        Assert.False(saved.TryGetProperty("reference", out _));

        foreach (var words in new[] { "Je travaille comme ingénieur logiciel.", "J'habite ici depuis cinq ans." })
        {
            var id = await w.Say(words);
            saved = (await w.Call("core_practice_answer", new { utterance_id = id }, id, next)).GetProperty("result");
        }
        Assert.Equal((3, true, JsonValueKind.Null), (saved.GetProperty("answered").GetInt32(), saved.GetProperty("completed").GetBoolean(), saved.GetProperty("nextInstruction").ValueKind));
        Assert.Equal(JsonValueKind.Null, (await w.Call("core_practice_current", new { }, null, next)).GetProperty("result").ValueKind);
        Assert.Equal((3, 0), await w.Store.ReadAsync(s => (s.TrainingAttempts.Values.Count(a => a.Practice is not null), s.Learning.Count)));
    }

    [Fact]
    public async Task A_language_is_refused_without_Forge_with_a_topic_another_mode_an_unknown_locale_or_the_switch_off()
    {
        using var root = Root();
        var w = await Build(root, languagePractice: true);
        var turn = await w.Window(3);
        var request = await w.Say("Forge practice French");
        var refusals = new object[]
        {
            French(request, forge: false),                       // language practice is Forge practice
            French(request, topic: "SystemDesign"),
            French(request, mode: "DeepDive"),
            French(request, language: "es-ES"),
            French(request, language: "fr-fr"),
            new { utterance_id = request, mode = "RapidDrill", topic = (string?)null, forge = true, language = 7 },
            new { utterance_id = request, mode = "RapidDrill", topic = (string?)null, forge = true, language = "fr-FR", extra = 1 },
        };
        foreach (var args in refusals)
        {
            var refused = await w.Call("core_practice_start", args, request, turn);
            Assert.False(refused.GetProperty("ok").GetBoolean(), JsonSerializer.Serialize(args));
        }
        Assert.Equal((false, false, 0, 0, 0), await w.State());
        Assert.False(turn.BoundaryRequested);
        // A call with a null language, or without the argument at all, is technical practice as before.
        var technical = await w.Call("core_practice_start", new { utterance_id = request, mode = "RapidDrill", topic = "SystemDesign", forge = true, language = (string?)null }, request, turn);
        Assert.True(technical.GetProperty("ok").GetBoolean(), technical.ToString());
        Assert.Equal(JsonValueKind.Null, technical.GetProperty("result").GetProperty("language").ValueKind);

        using var offRoot = Root();
        var off = await Build(offRoot);
        var offTurn = await off.Window(3);
        var offRequest = await off.Say("Forge practice French");
        Assert.False((await off.Call("core_practice_start", French(offRequest), offRequest, offTurn)).GetProperty("ok").GetBoolean());
        Assert.Equal((false, false, 0, 0, 0), await off.State());
        Assert.False(offTurn.BoundaryRequested);
    }

    [Fact]
    public void The_start_tool_offers_exactly_the_practisable_locales()
    {
        var start = CoreVoiceTools.Definitions.Select(d => JsonSerializer.SerializeToElement(d)).Single(d => d.GetProperty("name").GetString() == "core_practice_start");
        var language = start.GetProperty("parameters").GetProperty("properties").GetProperty("language");
        Assert.Equal(["fr-FR", null], language.GetProperty("enum").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("language", start.GetProperty("parameters").GetProperty("required").EnumerateArray().Select(x => x.GetString()));
    }

    // Starts a French drill through the tools: the request in window `request`, consumption in the next window. Returns that window.
    private static async Task<(ForgeTurn Turn, Guid DrillId)> StartFrench(World w, long request)
    {
        var turn = await w.Window(request);
        var said = await w.Say("Forge practice French");
        var pending = await w.Call("core_practice_start", French(said), said, turn);
        Assert.True(pending.GetProperty("ok").GetBoolean(), pending.ToString());
        var next = await w.Window(request + 1);
        Assert.StartsWith(LanguagePracticeToolResults.StartNote, await w.Tools.StartPendingForgeAsync(w.Session, next, default));
        var drill = await w.Store.ReadAsync(s => s.TrainingDrills.Values.Single(d => d.SessionId == w.Session && d.Status == "Active").Id);
        return (next, drill);
    }

    [Fact]
    public async Task Resuming_a_language_drill_whose_content_changed_ends_it_so_French_can_start_again()
    {
        using var root = Root();
        var w = await Build(root, languagePractice: true);
        var (turn, stale) = await StartFrench(w, 3);
        // A valid drill: resuming it changes nothing.
        var revision = await w.Store.ReadAsync(s => s.TrainingDrills[stale].Revision);
        Assert.True((await w.Call("core_practice_current", new { }, null, turn)).GetProperty("ok").GetBoolean());
        Assert.Equal((revision, "Active"), await w.Store.ReadAsync(s => (s.TrainingDrills[stale].Revision, s.TrainingDrills[stale].Status)));

        // The build's catalogue no longer matches the drill.
        await w.Store.UpdateAsync(s => { var d = s.TrainingDrills[stale]; s.TrainingDrills[stale] = d with { Language = d.Language! with { CatalogueVersion = "forge-drill-catalog-v0" } }; return true; });
        var resumed = await w.Call("core_practice_current", new { }, null, turn);
        Assert.False(resumed.GetProperty("ok").GetBoolean());
        Assert.Contains("this practice has ended", resumed.GetProperty("error").GetString());
        Assert.Equal(("Cancelled", LanguagePracticeTurns.ContentChanged), await w.Store.ReadAsync(s => (s.TrainingDrills[stale].Status, s.TrainingDrills[stale].Forge!.EndedReason)));

        // Doing what Core said works: a fresh three-step French drill starts.
        var (_, fresh) = await StartFrench(w, 5);
        Assert.NotEqual(stale, fresh);
        Assert.Equal((3, "Active", ForgeDrillCatalog.Version), await w.Store.ReadAsync(s => (s.TrainingDrills[fresh].Steps.Count, s.TrainingDrills[fresh].Status, s.TrainingDrills[fresh].Language!.CatalogueVersion)));
    }

    [Fact]
    public async Task Ending_a_changed_drill_never_touches_a_drill_that_can_still_run_or_another_conversation()
    {
        using var root = Root();
        var w = await Build(root, languagePractice: true);
        var (_, drill) = await StartFrench(w, 3);
        var writes = w.Services.GetRequiredService<ForgeDrillWrites>();
        var before = await w.Store.ReadAsync(s => System.Text.Json.JsonSerializer.Serialize(s.TrainingDrills[drill]));
        Assert.False(await writes.EndChangedLanguageDrillAsync(w.Session, drill));              // its content is current
        await w.Store.UpdateAsync(s => { var d = s.TrainingDrills[drill]; s.TrainingDrills[drill] = d with { Language = d.Language! with { ProfilesVersion = "old" } }; return true; });
        var changed = await w.Store.ReadAsync(s => System.Text.Json.JsonSerializer.Serialize(s.TrainingDrills[drill]));
        Assert.NotEqual(before, changed);
        Assert.False(await writes.EndChangedLanguageDrillAsync(Guid.NewGuid(), drill));         // another conversation
        Assert.False(await writes.EndChangedLanguageDrillAsync(w.Session, Guid.NewGuid()));     // no such drill
        Assert.Equal(changed, await w.Store.ReadAsync(s => System.Text.Json.JsonSerializer.Serialize(s.TrainingDrills[drill])));
        Assert.True(await writes.EndChangedLanguageDrillAsync(w.Session, drill));
        Assert.False(await writes.EndChangedLanguageDrillAsync(w.Session, drill));              // already ended
    }

    [Fact]
    public void An_answer_result_for_a_locale_that_is_no_longer_a_starter_is_changed_content_not_a_fault()
    {
        var item = ForgeDrillCatalog.For("fr-FR")[0];
        var drill = new TrainingDrill(Guid.NewGuid(), Guid.NewGuid(), TrainingMode.RapidDrill, null, 2, "Active", DateTimeOffset.UtcNow, [], []);
        var saved = new TrainingAttempt(Guid.NewGuid(), drill.SessionId, item.Id, item.Version, TrainingMode.RapidDrill, 1, 1, false, DateTimeOffset.UtcNow,
            [new(1, "Hola.", "text_only", DateTimeOffset.UtcNow)], [],
            Practice: new("language", "xx-XX", item.Key, item.Version, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version, "practice_only", Guid.NewGuid()));
        var refused = Assert.Throws<DomainException>(() => LanguagePracticeToolResults.Answered(drill, saved, 1200));
        Assert.Equal((409, LanguagePracticeTurns.ContentChanged), (refused.StatusCode, refused.Code));
    }
}
