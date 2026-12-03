using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Api;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// PF-04 "Remove language practice history": hard removal, no tombstone, nothing else touched.
public sealed class LanguagePracticeRemovalTests
{
    private const string Route = "/api/training/language-practice/remove";
    private static readonly DateTimeOffset At = new(2026, 12, 3, 7, 0, 0, TimeSpan.Zero);
    private static readonly ForgeDrillItem French = ForgeDrillCatalog.All[0];
    private static readonly Guid Programme = Guid.NewGuid();

    private static TrainingAttempt Turn(Guid session, bool removed = false) => new(Guid.NewGuid(), session, French.Id, French.Version, TrainingMode.RapidDrill, 1, 1, false, At,
        removed ? [] : [new(1, "Bonjour.", "text_only", At)], [], DeletedAt: removed ? At : null,
        Practice: new("language", "fr-FR", French.Key, French.Version, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version, "practice_only", Guid.NewGuid()));

    private static TrainingAttempt Interview(Guid session) => new(Guid.NewGuid(), session, QuestionBank.All[0].Id, 1, TrainingMode.RapidDrill, 2, 1, false, At,
        [new(1, "Use an idempotency key.", "text_only", At)], []);

    private static TrainingDrill Drill(Guid session, bool language, string status, bool forge = true) => new(Guid.NewGuid(), session, TrainingMode.RapidDrill, null, 1, status, At,
        [new(0, French.Id, French.Version, French.Key, French.Instruction, French.ModelAnswer, "")], [],
        Forge: forge ? new(Programme, "owner", 1) : null,
        Language: language ? new("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version) : null);

    private static ForgePendingStart Pending(Guid session, string? language) => new(session, Guid.NewGuid(), Guid.NewGuid(), TrainingMode.RapidDrill,
        language is null ? LearningDomain.SystemDesign : null, Programme, "owner", 1, "device", 1, 1, Guid.NewGuid(), 1, At, language);

    private static ForgeRealtimeBinding Binding(Guid session, Guid? pendingOperation = null) => new(session, Programme, "owner", 1, At, Guid.NewGuid(), 1, pendingOperation);

    private sealed record Seeded(Guid[] KeptAttempts, Guid[] KeptReceipts, Guid[] KeptDrills, Guid[] KeptPending, Guid[] KeptBindings);

    // Every kind of language row beside the technical rows that must survive.
    private static Seeded Seed(RuntimeState s)
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid(), e = Guid.NewGuid(), f = Guid.NewGuid();
        var interview = Interview(a); s.TrainingAttempts[interview.Id] = interview; s.TrainingOperations[interview.Id] = new("submit", interview.Id, "fingerprint");
        var generated = Interview(a); s.TrainingAttempts[generated.Id] = generated; s.TrainingOperations[generated.Id] = new(GeneratedPracticeService.SubmitKind, generated.Id, "fingerprint");
        foreach (var turn in new[] { Turn(a), Turn(c), Turn(c, removed: true) })
        {
            s.TrainingAttempts[turn.Id] = turn;
            s.TrainingOperations[turn.Id] = new(LanguagePracticeTurns.SubmitKind, turn.Id, turn.DeletedAt is null ? "fingerprint" : "");
        }
        var orphanReceipt = Guid.NewGuid(); s.TrainingOperations[orphanReceipt] = new(LanguagePracticeTurns.SubmitKind, Guid.NewGuid(), "");   // its turn already gone

        var technical = Drill(d, language: false, "Active"); var plain = Drill(a, language: false, "Completed", forge: false);
        foreach (var drill in new[] { technical, plain, Drill(c, language: true, "Active"), Drill(a, language: true, "Completed"), Drill(e, language: true, "Active"),
                     Drill(f, language: true, "Cancelled") }) s.TrainingDrills[drill.Id] = drill;

        // a: a pending language start that owns its binding. b: a pending technical start that owns its binding.
        var languageStart = Pending(a, "fr-FR"); s.ForgePendingStarts[a] = languageStart; s.ForgeRealtimeBindings[a] = Binding(a, languageStart.OperationId);
        var technicalStart = Pending(b, null); s.ForgePendingStarts[b] = technicalStart; s.ForgeRealtimeBindings[b] = Binding(b, technicalStart.OperationId);
        // c: the binding of an active language Forge drill. d: the binding of an active technical Forge drill.
        s.ForgeRealtimeBindings[c] = Binding(c); s.ForgeRealtimeBindings[d] = Binding(d);
        // e: an active language drill, but a newer technical request has taken the binding over. It stays.
        var newer = Pending(e, null); s.ForgePendingStarts[e] = newer; s.ForgeRealtimeBindings[e] = Binding(e, newer.OperationId);
        // f: a language drill that already ended; its session's binding now belongs to something else. It stays.
        s.ForgeRealtimeBindings[f] = Binding(f);
        return new([interview.Id, generated.Id], [interview.Id, generated.Id], [technical.Id, plain.Id], [b, e], [b, d, e, f]);
    }

    private static void AssertOnlyKept(RuntimeState s, Seeded kept)
    {
        Assert.Equal(kept.KeptAttempts.Order(), s.TrainingAttempts.Keys.Order());
        Assert.Equal(kept.KeptReceipts.Order(), s.TrainingOperations.Keys.Order());
        Assert.Equal(kept.KeptDrills.Order(), s.TrainingDrills.Keys.Order());
        Assert.Equal(kept.KeptPending.Order(), s.ForgePendingStarts.Keys.Order());
        Assert.Equal(kept.KeptBindings.Order(), s.ForgeRealtimeBindings.Keys.Order());
    }

    [Fact]
    public void Removal_takes_every_language_row_and_nothing_else()
    {
        var state = new RuntimeState { NextTrainingSequence = 9 };
        var kept = Seed(state);
        static string Json(object value) => JsonSerializer.Serialize(value);
        var before = (Attempts: kept.KeptAttempts.Select(id => Json(state.TrainingAttempts[id])).ToArray(), Receipts: kept.KeptReceipts.Select(id => Json(state.TrainingOperations[id])).ToArray(),
            Drills: kept.KeptDrills.Select(id => Json(state.TrainingDrills[id])).ToArray(), Pending: kept.KeptPending.Select(id => Json(state.ForgePendingStarts[id])).ToArray(),
            Bindings: kept.KeptBindings.Select(id => Json(state.ForgeRealtimeBindings[id])).ToArray(),
            Other: Json(new { state.Learning, state.TrainingBaselines, state.TrainingBaselineReviews, state.Reviews, state.NextTrainingSequence }));

        Assert.Equal(new LanguagePracticeRemoved(Turns: 3, Receipts: 4, Drills: 4, PendingStarts: 1, Bindings: 2), LanguagePracticeRemoval.Apply(state));
        AssertOnlyKept(state, kept);
        // What stayed is unchanged, byte for byte.
        Assert.Equal(before.Attempts, kept.KeptAttempts.Select(id => Json(state.TrainingAttempts[id])));
        Assert.Equal(before.Receipts, kept.KeptReceipts.Select(id => Json(state.TrainingOperations[id])));
        Assert.Equal(before.Drills, kept.KeptDrills.Select(id => Json(state.TrainingDrills[id])));
        Assert.Equal(before.Pending, kept.KeptPending.Select(id => Json(state.ForgePendingStarts[id])));
        Assert.Equal(before.Bindings, kept.KeptBindings.Select(id => Json(state.ForgeRealtimeBindings[id])));
        Assert.Equal(before.Other, Json(new { state.Learning, state.TrainingBaselines, state.TrainingBaselineReviews, state.Reviews, state.NextTrainingSequence }));

        // Nothing an older Core wouldn't understand remains: no stored row carries a practice, language or pending-language value.
        foreach (var json in state.TrainingAttempts.Values.Select(Json).Concat(state.TrainingDrills.Values.Select(Json)).Concat(state.ForgePendingStarts.Values.Select(Json)))
        {
            using var document = JsonDocument.Parse(json);
            foreach (var name in new[] { "Practice", "Language" })
                Assert.True(!document.RootElement.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null, name);
        }
        Assert.DoesNotContain(state.TrainingOperations.Values, o => o.Kind == LanguagePracticeTurns.SubmitKind);

        // The removed rows no longer count towards the practice cap, and a second run removes nothing.
        Assert.Equal(0, state.TrainingAttempts.Values.Count(x => x.Practice is not null));
        Assert.Equal(new LanguagePracticeRemoved(0, 0, 0, 0, 0), LanguagePracticeRemoval.Apply(state));
        AssertOnlyKept(state, kept);
    }

    [Fact]
    public void A_state_with_no_language_rows_is_left_exactly_as_it_was()
    {
        var state = new RuntimeState();
        var session = Guid.NewGuid(); var interview = Interview(session); state.TrainingAttempts[interview.Id] = interview;
        state.TrainingOperations[interview.Id] = new("submit", interview.Id, "fingerprint");
        var drill = Drill(session, language: false, "Active"); state.TrainingDrills[drill.Id] = drill; state.ForgeRealtimeBindings[session] = Binding(session);
        Assert.Equal(new LanguagePracticeRemoved(0, 0, 0, 0, 0), LanguagePracticeRemoval.Apply(state));
        Assert.Equal((1, 1, 1, 1), (state.TrainingAttempts.Count, state.TrainingOperations.Count, state.TrainingDrills.Count, state.ForgeRealtimeBindings.Count));
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host(JarvisApiFactory root, bool languagePractice) => root.WithWebHostBuilder(b =>
    {
        b.UseSetting(ConfigKeys.ForgeEnabled, "true");
        if (languagePractice) b.UseSetting(ConfigKeys.ForgeLanguagePracticeEnabled, "true");
    });

    [Fact]
    public async Task The_owner_action_is_refused_while_the_switch_is_on_and_removes_once_it_is_off()
    {
        using var root = new JarvisApiFactory(); using var host = Host(root, languagePractice: true);
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var history = host.Services.GetRequiredService<LanguagePracticeHistory>();
        var kept = await store.UpdateAsync(Seed);
        var counts = await store.ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.TrainingDrills.Count, s.ForgePendingStarts.Count, s.ForgeRealtimeBindings.Count));

        var refused = await Assert.ThrowsAsync<DomainException>(() => history.RemoveAsync(default));
        Assert.Equal((409, LanguagePracticeRemoval.SwitchOn), (refused.StatusCode, refused.Code));
        Assert.Equal(counts, await store.ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.TrainingDrills.Count, s.ForgePendingStarts.Count, s.ForgeRealtimeBindings.Count)));

        host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()[ConfigKeys.ForgeLanguagePracticeEnabled] = "false";
        Assert.Equal(new LanguagePracticeRemoved(3, 4, 4, 1, 2), await history.RemoveAsync(default));
        await store.ReadAsync(s => { AssertOnlyKept(s, kept); return true; });
    }

    [Fact]
    public async Task The_route_needs_the_owner_step_up_for_privacy()
    {
        using var root = new JarvisApiFactory(); using var host = Host(root, languagePractice: false);
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(Seed);
        var epoch = (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using (var stranger = host.CreateClient())
        {
            using var anonymous = await stranger.PostAsync(Route, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }
        // An enrolled browser with no elevation, then with an elevation that lacks the privacy scope: both refused, nothing removed.
        using var narrow = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host)); narrow.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        using (var plain = await narrow.PostAsync(Route, null)) Assert.Equal(HttpStatusCode.Forbidden, plain.StatusCode);
        var without = await BrowserEnrollmentTests.Elevate(narrow, [.. Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes.Where(s => s != "privacy.manage")]);
        narrow.DefaultRequestHeaders.Add(Jarvis.Api.Security.BrowserOwnerAccess.ElevationHeader, without.Token);
        using (var wrongScope = await narrow.PostAsync(Route, null)) Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
        Assert.Equal(3, await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.TrainingAttempts.Values.Count(a => a.Practice is not null)));

        using var browser = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host)); browser.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var elevation = await BrowserEnrollmentTests.Elevate(browser, "privacy.manage");
        browser.DefaultRequestHeaders.Add(Jarvis.Api.Security.BrowserOwnerAccess.ElevationHeader, elevation.Token);
        using var removed = await browser.PostAsync(Route, null);
        removed.EnsureSuccessStatusCode();
        Assert.Equal(new LanguagePracticeRemoved(3, 4, 4, 1, 2), await removed.Content.ReadFromJsonAsync<LanguagePracticeRemoved>(LifeScenarioTests.Json));
        Assert.Equal(0, await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.TrainingAttempts.Values.Count(a => a.Practice is not null)));
    }
}
