using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Runtime;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0071: context pace guides, the exhaustive mapping, and labels on the delivery read model.</summary>
public sealed class PaceTargetTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_mapping_covers_every_scenario_exercise_and_mode_and_language_drills_have_none()
    {
        Assert.All(CoachingScenarios.All, s => Assert.True(PaceTargets.Scenarios.ContainsKey(s.Key), s.Key));
        Assert.All(CoachingCatalog.Exercises, e => Assert.True(PaceTargets.Exercises.ContainsKey(e.Id) || PaceTargets.Scenarios.ContainsKey(e.Id), e.Id));
        Assert.All(Enum.GetValues<TrainingMode>(), m => Assert.True(PaceTargets.Modes.ContainsKey(m), m.ToString()));
        Assert.Equal(PaceTargets.SystemDesign, PaceTargets.Modes[TrainingMode.ArchitectureChallenge]);
        Assert.Equal(PaceTargets.Social, PaceTargets.Exercises["small-talk"]);
        var drill = new TrainingDrill(Guid.NewGuid(), Guid.NewGuid(), TrainingMode.RapidDrill, null, 1, "Active", At, [], []);
        Assert.Equal(PaceTargets.Technical, PaceTargets.ForDrill(drill));
        Assert.Null(PaceTargets.ForDrill(drill with { Language = new TrainingDrillLanguage("fr-FR", "c", "p") }));
        Assert.All(PaceTargets.Scenarios.Values.Concat(PaceTargets.Exercises.Values).OfType<string>(), c => Assert.True(PaceTargets.Guides.ContainsKey(c)));
    }

    [Theory]
    [InlineData(120, PaceTargets.Within)] [InlineData(150, PaceTargets.Within)]
    [InlineData(119.9, PaceTargets.Slower)] [InlineData(150.1, PaceTargets.Faster)]
    public void Boundaries_are_inclusive(double wpm, string label) => Assert.Equal(label, PaceTargets.Compare(wpm, 120, 150));

    private static VoiceTurn Turn(Guid session, string text, double? seconds, int minute, double? quiet = null) =>
        new(Guid.NewGuid(), session, ChatRoles.User, text, seconds, At.AddMinutes(minute),
            Timing: quiet is double q && seconds is double secs ? new SpeechTiming(secs, q, SpeechDelivery.PcmQuietMethod) : null);

    // CPT-M2: quiet-share comparisons, inclusive, and only with Core PCM timing.
    [Theory]
    [InlineData(.10, "pauses within the guide")] [InlineData(.25, "pauses within the guide")]
    [InlineData(.09, "fewer pauses than the guide")] [InlineData(.26, "more pauses than the guide")]
    public void Quiet_share_boundaries_are_inclusive(double quiet, string label) => Assert.Equal(label, PaceTargets.CompareQuiet(quiet, .10, .25));

    [Fact]
    public void A_quiet_label_needs_core_pcm_timing()
    {
        var s = new RuntimeState(); var session = Guid.NewGuid(); var words = string.Join(' ', Enumerable.Repeat("word", 80));
        var timed = Turn(session, words, 30, 0, quiet: 6); var vadOnly = Turn(session, words, 30, 1);
        s.VoiceTurns[timed.Id] = timed; s.VoiceTurns[vadOnly.Id] = vadOnly;
        var p = Practice(session, "scenario-recruiter", timed.Id, "scenario-recruiter") with { ScenarioAnswers = [timed.Id, vadOnly.Id] };
        s.VoiceCoachings[p.Id] = p;
        var delivery = Assert.Single(SpeechDelivery.Sessions(s, session)); var byId = delivery.Trend.ToDictionary(t => t.TurnId);
        Assert.Equal("pauses within the guide", byId[timed.Id].QuietLabel);   // 6 / 30 = 0.20
        Assert.Null(byId[vadOnly.Id].QuietLabel);
        Assert.Equal(PaceTargets.Recruiter, delivery.PaceContext); Assert.Equal("pauses within the guide", delivery.QuietLabel);
    }

    // CPT-M2: through GET /api/coaching/delivery, linked turns carry their labels; unlinked and recorded-interview ones don't.
    [Fact]
    public async Task The_delivery_route_serialises_labels_only_for_linked_authored_practice()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var session = Guid.NewGuid(); var words = string.Join(' ', Enumerable.Repeat("word", 80));
        var linked = Turn(session, words, 30, 0); var unlinked = Turn(session, words, 30, 1);
        var recording = Turn(session, words, 30, 2); var remembered = Turn(session, words, 30, 3);
        await store.UpdateAsync(st => {
            foreach (var t in new[] { linked, unlinked, recording, remembered }) st.VoiceTurns[t.Id] = t;
            foreach (var pr in new[] { Practice(session, "recruiter", linked.Id), Practice(session, "recruiter", recording.Id, recording: Guid.NewGuid()),
                Practice(session, "recruiter", remembered.Id) with { InterviewRecordId = Guid.NewGuid() } }) st.VoiceCoachings[pr.Id] = pr;
            return true; });
        var json = await owner.GetFromJsonAsync<JsonElement>($"/api/coaching/delivery?sessionId={session}");
        var turns = json[0].GetProperty("trend").EnumerateArray().ToDictionary(t => t.GetProperty("turnId").GetGuid());
        Assert.Equal("recruiter", turns[linked.Id].GetProperty("paceContext").GetString());
        Assert.Equal(PaceTargets.Version, turns[linked.Id].GetProperty("paceGuideVersion").GetString());
        foreach (var id in new[] { unlinked.Id, recording.Id, remembered.Id })
            Assert.Equal(JsonValueKind.Null, turns[id].GetProperty("paceContext").ValueKind);
        Assert.Equal(JsonValueKind.Null, json[0].GetProperty("paceContext").ValueKind);   // mixed: no session label
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/coaching/pace-guides")).StatusCode);
        var guides = await owner.GetFromJsonAsync<JsonElement>("/api/coaching/pace-guides");
        Assert.Equal(PaceTargets.Version, guides.GetProperty("version").GetString());
        Assert.Equal(5, guides.GetProperty("guides").GetArrayLength());
    }
    private static VoiceCoaching Practice(Guid session, string exercise, Guid answer, string? scenario = null, Guid? recording = null) =>
        new(Guid.NewGuid(), session, exercise, null, null, null, Guid.NewGuid(), At, AnswerUtteranceId: answer, ScenarioKey: scenario, SourceRecordingId: recording);

    [Fact]
    public void Linked_turns_are_labelled_unlinked_and_recorded_ones_are_not_and_mixed_sessions_have_no_session_label()
    {
        var s = new RuntimeState(); var session = Guid.NewGuid();
        var words = string.Join(' ', Enumerable.Repeat("word", 80));   // 80 words in 30 s = 160 wpm
        var recruiter = Turn(session, words, 30, 0); var technical = Turn(session, words, 30, 1);
        var unlinked = Turn(session, words, 30, 2); var recorded = Turn(session, words, 30, 3); var untimed = Turn(session, words, null, 4);
        foreach (var t in new[] { recruiter, technical, unlinked, recorded, untimed }) s.VoiceTurns[t.Id] = t;
        foreach (var p in new[] { Practice(session, "recruiter", recruiter.Id), Practice(session, "payments", technical.Id),
            Practice(session, "scenario-recruiter", recorded.Id, "scenario-recruiter", Guid.NewGuid()), Practice(session, "recruiter", untimed.Id) })
            s.VoiceCoachings[p.Id] = p;
        var delivery = Assert.Single(SpeechDelivery.Sessions(s, session));
        var byId = delivery.Trend.ToDictionary(t => t.TurnId);
        Assert.Equal((PaceTargets.Recruiter, PaceTargets.Within), (byId[recruiter.Id].PaceContext, byId[recruiter.Id].PaceLabel));
        Assert.Equal((PaceTargets.Technical, PaceTargets.Faster), (byId[technical.Id].PaceContext, byId[technical.Id].PaceLabel));
        Assert.Null(byId[unlinked.Id].PaceContext); Assert.Null(byId[recorded.Id].PaceContext);
        Assert.Equal("pace unknown", byId[untimed.Id].PaceLabel);
        Assert.Null(delivery.PaceContext); Assert.Null(delivery.PaceLabel);   // mixed contexts: no blended session label
        Assert.All(delivery.Trend.Where(t => t.PaceContext is not null), t => Assert.Equal(PaceTargets.Version, t.PaceGuideVersion));
    }

    [Fact]
    public void A_single_context_session_gets_a_session_label()
    {
        var s = new RuntimeState(); var session = Guid.NewGuid();
        var a = Turn(session, string.Join(' ', Enumerable.Repeat("word", 50)), 30, 0); var b = Turn(session, string.Join(' ', Enumerable.Repeat("word", 50)), 30, 1);
        s.VoiceTurns[a.Id] = a; s.VoiceTurns[b.Id] = b;
        var p = Practice(session, "scenario-presentation", a.Id, "scenario-presentation") with { ScenarioAnswers = [a.Id, b.Id] };
        s.VoiceCoachings[p.Id] = p;
        var delivery = Assert.Single(SpeechDelivery.Sessions(s, session));
        Assert.Equal((PaceTargets.Presentation, PaceTargets.Slower), (delivery.PaceContext, delivery.PaceLabel));   // 100 wpm < 110
    }
}
