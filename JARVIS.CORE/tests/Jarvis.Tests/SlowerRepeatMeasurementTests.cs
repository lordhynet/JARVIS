using System.Diagnostics;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0085 evidence (opt-in, like the other measurement harnesses). A saved slower repeat also reads the training history, to see
// whether a technical answer came after the practice answer. This times saving it, and asking for it again, against the same save of
// an ordinary exercise, which never reads that history, at 0 to 10,000 attempts (10,000 is the limit). It reports; it sets no target.
public sealed partial class PostgresSessionTests
{
    // The delivery overview: 30 sessions, each with a slower repeat. "Full" loads the whole history first, which is what it did before
    // the times were read on their own.
    [RuntimeMeasurementFact]
    public async Task Measure_delivery_overview_with_training_history()
    {
        const int warmup = 5, samples = 50; var reports = new List<object>();
        foreach (var count in new[] { 0, 500, 2_000, 10_000 }) {
            await using var database = await TestDatabase.CreateAsync();
            var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ConnectionString;
            try {
                using var original = new PostgresApiFactory(connection, manualAgents: true);
                using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
                var store = host.Services.GetRequiredService<IRuntimeStore>(); var old = Guid.NewGuid(); var text = string.Join(' ', Enumerable.Repeat("words", 250)) + ".";
                for (var from = 0; from < count; from += 1_000) {
                    var batch = Enumerable.Range(from, Math.Min(1_000, count - from)).Select(i => new TrainingAttempt(Guid.NewGuid(), old,
                        Guid.Parse($"735a3100-44bf-4f9b-8db5-{1 + i % 65:000000000000}"), 1, TrainingMode.RapidDrill, i + 1, 1, false, DeliveryStart.AddDays(-30).AddMinutes(i),
                        [new(1, text, null, DeliveryStart.AddDays(-30).AddMinutes(i))], [])).ToArray();
                    await store.UpdateAsync(s => { foreach (var a in batch) s.TrainingAttempts.Add(a.Id, a); return true; });
                }
                await store.UpdateAsync(s => { AddSlowerRepeats(s, 30); s.TrainingAttempts.Keys.Except(s.TrainingAttempts.Where(x => x.Value.SessionId == old).Select(x => x.Key)).ToList().ForEach(k => s.TrainingAttempts.Remove(k)); return true; });
                var reader = host.Services.GetRequiredService<IRuntimeReader>(); List<double> overview = [], full = [];
                async Task<double> Time(bool load) {
                    var timer = Stopwatch.StartNew();
                    var sessions = await reader.ReadAsync(s => { if (load) s.LoadTrainingProperties(); return SpeechDelivery.Sessions(s); });
                    var ms = timer.Elapsed.TotalMilliseconds; Assert.Equal(30, sessions.Count(x => x.Trend.Any(t => t.Repeat?.SlowerByPercent == 20))); return ms;
                }
                for (var i = 0; i < warmup + samples; i++) { var a = await Time(false); var b = await Time(true); if (i >= warmup) { overview.Add(a); full.Add(b); } }
                object Report(List<double> values) { var sorted = values.Order().ToArray(); return new { p50 = (sorted[24] + sorted[25]) / 2, p95 = sorted[47], max = sorted[^1] }; }
                reports.Add(new { trainingAttempts = count, sessions = 30, samples, warmup, overviewMs = Report(overview), overviewWithFullHistoryMs = Report(full) });
            } finally { using var pool = new NpgsqlConnection(connection); NpgsqlConnection.ClearPool(pool); }
        }
        await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("JARVIS_PERF_OUTPUT")!, JsonSerializer.Serialize(new {
            generatedAt = DateTimeOffset.UtcNow, synthetic = true, backgroundWorkers = false, pooled = true,
            boundary = "ADR 0085 delivery overview of 30 sessions with slower repeats, on the PostgreSQL runtime store. No provider calls.", reports
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [RuntimeMeasurementFact]
    public async Task Measure_slower_repeat_with_training_history()
    {
        const int warmup = 5, samples = 50;
        var reports = new List<object>(); var at = DateTimeOffset.UtcNow.AddDays(-30);
        static string Words(int count, string word) => string.Join(' ', Enumerable.Repeat(word, count)) + ".";
        foreach (var count in new[] { 0, 500, 2_000, 10_000 }) {
            await using var database = await TestDatabase.CreateAsync();
            var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ConnectionString;
            try {
                using var original = new PostgresApiFactory(connection, manualAgents: true);
                using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
                using var client = host.CreateClient();
                var store = host.Services.GetRequiredService<IRuntimeStore>(); var old = Guid.NewGuid();
                // Real attempt objects through the canonical store, each with one answer of about 1,500 characters.
                for (var from = 0; from < count; from += 1_000) {
                    var batch = Enumerable.Range(from, Math.Min(1_000, count - from)).Select(i => new TrainingAttempt(Guid.NewGuid(), old,
                        Guid.Parse($"735a3100-44bf-4f9b-8db5-{1 + i % 65:000000000000}"), 1, TrainingMode.RapidDrill, i + 1, 1, false, at.AddMinutes(i),
                        [new(1, Words(250, "words"), null, at.AddMinutes(i))], [])).ToArray();
                    await store.UpdateAsync(s => { foreach (var a in batch) s.TrainingAttempts.Add(a.Id, a); return true; });
                }
                var session = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
                await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(session, ActivityType.General, "Slower repeat measurement",
                    SessionStatus.Active, null, null, now, now, []));
                await VoiceToolFixture.OpenAsync(host.Services, session);
                var transcripts = host.Services.GetRequiredService<VoiceTranscriptService>();
                var coaching = host.Services.GetRequiredService<VoiceCoachingService>();
                async Task<Guid> Say(string text, double seconds) {
                    var id = Guid.NewGuid(); await transcripts.RecordAsync(session, id, ChatRoles.User, text, seconds, default); return id;
                }
                async Task<(double Ms, VoiceCoachingView View)> Answer(string exercise, double seconds) {
                    await coaching.RunAsync(session, "start", await Say("Start", 1), exercise, null, null, null, default);
                    var answer = await Say(Words(100, "word"), seconds); var timer = Stopwatch.StartNew();
                    var view = await coaching.RunAsync(session, "answer", answer, null, null, null, null, default);
                    return (timer.Elapsed.TotalMilliseconds, view!);
                }
                List<double> ordinary = [], repeat = [], again = [], ordinaryAgain = [];
                for (var i = 0; i < warmup + samples; i++) {
                    var first = await Answer("point-first", 40); Assert.Null(first.View.Repeat);
                    var timer = Stopwatch.StartNew(); await coaching.RunAsync(session, "current", Guid.Empty, null, null, null, null, default);
                    var firstAgain = timer.Elapsed.TotalMilliseconds;
                    var second = await Answer(SlowerRepeat.Exercise, 50); Assert.Equal(20, second.View.Repeat!.SlowerByPercent);
                    timer.Restart(); var current = await coaching.RunAsync(session, "current", Guid.Empty, null, null, null, null, default);
                    var secondAgain = timer.Elapsed.TotalMilliseconds; Assert.Equal(20, current!.Repeat!.SlowerByPercent);
                    if (i < warmup) continue;
                    ordinary.Add(first.Ms); ordinaryAgain.Add(firstAgain); repeat.Add(second.Ms); again.Add(secondAgain);
                }
                object Report(List<double> values) { var sorted = values.Order().ToArray(); return new { p50 = (sorted[24] + sorted[25]) / 2, p95 = sorted[47], max = sorted[^1] }; }
                Assert.Equal(count, await store.ReadAsync(s => s.TrainingAttempts.Count));
                reports.Add(new { trainingAttempts = count, samples, warmup, saveOrdinaryMs = Report(ordinary), saveSlowerRepeatMs = Report(repeat),
                    askAgainOrdinaryMs = Report(ordinaryAgain), askAgainSlowerRepeatMs = Report(again) });
            } finally { using var pool = new NpgsqlConnection(connection); NpgsqlConnection.ClearPool(pool); }
        }
        await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("JARVIS_PERF_OUTPUT")!, JsonSerializer.Serialize(new {
            generatedAt = DateTimeOffset.UtcNow, synthetic = true, backgroundWorkers = false, pooled = true,
            boundary = "ADR 0085 coaching save and replay on the PostgreSQL runtime store, with and without the slower repeat comparison. No provider calls.", reports
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
