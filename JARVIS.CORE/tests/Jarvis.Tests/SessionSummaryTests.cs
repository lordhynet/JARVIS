using System.Net;
using System.Net.Http.Json;
using Jarvis.Api;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0074 slice 1: the post-session summary and its companion-only, lease-bound route.</summary>
public sealed class SessionSummaryTests
{
    private static SessionReview Review(int technical = 3, int coaching = 1, params WeakDomain[] rated) => new(Guid.NewGuid(), "Fixture", "fp",
        technical, 0, coaching, 4, ["Explain idempotency keys.", new string('q', 400)], rated, [], ["Revisit databases: current session self-rating 1.5/4.", "Second"], "self");
    private static SpeechDeliverySession Speech(double? wpm, string? label) => new(Guid.NewGuid(), DateTimeOffset.UtcNow, 3, 300, wpm is null ? 0 : 3,
        wpm, 0, 0, 0, null, 0, [], label is null ? null : "interview-answer", label, null, label is null ? null : PaceTargets.Version);

    [Fact]
    public void A_summary_has_attempts_weak_topics_pacing_and_the_next_drill()
    {
        var summary = SessionSummaries.Build(Review(3, 1, new(LearningDomain.Databases, 1.5, 2), new(LearningDomain.ApiSecurity, 2.5, 1),
            new(LearningDomain.SystemDesign, 3.5, 2)), Speech(151.4, PaceTargets.Within), isPrivate: false);
        Assert.Equal(4, summary.QuestionsAttempted);
        Assert.Equal(["databases", "API security"], summary.WeakTopics);   // below 3 of 4, weakest first
        Assert.Equal(SessionSummaries.MaximumQuestionLength, summary.Questions[1].Length);
        Assert.Equal($"151 words per minute, {PaceTargets.Within}", summary.Pacing);
        Assert.StartsWith("Revisit databases", summary.NextDrill);
        Assert.Equal($"Session summary. You attempted 4 questions. Weak topics: databases, API security. 151 words per minute, {PaceTargets.Within}. " +
            "Next: Revisit databases: current session self-rating 1.5/4.", summary.Spoken);
    }

    [Fact]
    public void Without_timing_pacing_is_unavailable_and_a_private_session_gives_counts_only()
    {
        var plain = SessionSummaries.Build(Review(1, 0), null, isPrivate: false);
        Assert.Equal(SessionSummaries.PacingUnavailable, plain.Pacing); Assert.Null(plain.WordsPerMinute);
        Assert.Equal("Session summary. You attempted 1 question. Pacing unavailable. Next: Revisit databases: current session self-rating 1.5/4.", plain.Spoken);

        var secret = SessionSummaries.Build(Review(2, 0, new WeakDomain(LearningDomain.Databases, 1, 1)), Speech(120, null), isPrivate: true);
        Assert.True(secret.Private); Assert.Equal(2, secret.QuestionsAttempted);
        Assert.Empty(secret.Questions); Assert.Empty(secret.WeakTopics); Assert.Null(secret.NextDrill);
        Assert.DoesNotContain("databases", secret.Spoken, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("idempotency", secret.Spoken, StringComparison.OrdinalIgnoreCase);

        Assert.Null(SessionSummaries.Build(Review(0, 0), null, false).NextDrill);   // nothing attempted, no drill advice
    }

    private static async Task<(HttpClient Client, string DeviceId)> Pair(JarvisApiFactory host, HttpClient owner, string deviceId)
    {
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(deviceId, "Summary fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(deviceId);
        using var issued = await owner.PostAsJsonAsync($"/api/devices/{deviceId}/credential", new { });
        issued.EnsureSuccessStatusCode();
        var secret = (await issued.Content.ReadFromJsonAsync<IssuedDeviceCredential>(LifeScenarioTests.Json))!.Secret;
        var client = host.CreateClient(); client.DefaultRequestHeaders.Add("X-Jarvis-Key", secret);
        return (client, deviceId);
    }

    [Fact]
    public async Task Only_the_paired_device_holding_the_sessions_unlocked_lease_can_read_it()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        using var created = await owner.PostAsJsonAsync("/api/sessions", new { activity = "General", title = "Summary", deviceId = (string?)null }, LifeScenarioTests.Json);
        created.EnsureSuccessStatusCode();
        var session = (await created.Content.ReadFromJsonAsync<ConversationSession>(LifeScenarioTests.Json))!.Id;
        var other = Guid.NewGuid();
        var (phone, phoneId) = await Pair(host, owner, "summary-phone");
        var (second, _) = await Pair(host, owner, "summary-other-phone");
        using (phone) using (second)
        {
            var path = CoreRoutes.DeviceSessionSummary.Replace("{id:guid}", session.ToString());
            async Task<HttpStatusCode> Status(HttpClient client, string? at = null) { using var r = await client.GetAsync(at ?? path); return r.StatusCode; }
            async Task Lease(AudioLease? lease) => await store.UpdateAsync(s => { s.AudioLease = lease; return true; });
            var soon = DateTimeOffset.UtcNow.AddMinutes(5);

            await Lease(null);
            Assert.Equal(HttpStatusCode.NotFound, await Status(phone));                       // no lease: released or never held

            await Lease(new(session, phoneId, 1, soon));
            using (var ok = await phone.GetAsync(path))
            {
                Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
                Assert.Contains("no-store", ok.Headers.CacheControl!.ToString());
                var summary = (await ok.Content.ReadFromJsonAsync<SessionSummary>(LifeScenarioTests.Json))!;
                Assert.Equal(session, summary.SessionId); Assert.Equal(0, summary.QuestionsAttempted);
                Assert.Equal(SessionSummaries.PacingUnavailable, summary.Pacing);
            }
            Assert.Equal(HttpStatusCode.NotFound, await Status(second));                      // another paired device
            Assert.Equal(HttpStatusCode.Forbidden, await Status(owner));                      // the owner key is not a companion
            Assert.Equal(HttpStatusCode.NotFound, await Status(phone, CoreRoutes.DeviceSessionSummary.Replace("{id:guid}", other.ToString())));

            await Lease(new(other, phoneId, 2, soon));
            Assert.Equal(HttpStatusCode.NotFound, await Status(phone));                       // the lease is for another session
            await Lease(new(session, phoneId, 3, soon, Locked: true));
            Assert.Equal(HttpStatusCode.NotFound, await Status(phone));                       // locked
            await Lease(new(session, phoneId, 4, DateTimeOffset.UtcNow.AddSeconds(-1)));
            Assert.Equal(HttpStatusCode.NotFound, await Status(phone));                       // expired
            await Lease(new(session, phoneId, 5, soon));
            await store.UpdateAsync(s => s.RetiredSessions.Add(session));
            Assert.Equal(HttpStatusCode.NotFound, await Status(phone));                       // retired
        }
    }
}
