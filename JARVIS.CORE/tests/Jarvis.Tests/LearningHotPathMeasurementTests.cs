using System.Diagnostics;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0063 slice 5 evidence (opt-in, like the other measurement harnesses): the moved hot paths on PostgreSQL at 1,000/2,000/10,000
// cards, target p95 below 250 ms at 10,000. Paths: core_context due (paged general due cards), voice recall's next card (the same paged
// read, one card) and rating (the one-card store operation), and a spaced-review drill start over due question cards (selection
// through the ports, then the write).
// Every card is due; every 100th is Lab and every 50th (not Lab) private, so paging must skip them. Synthetic data only.
public sealed partial class PostgresSessionTests
{
    [RuntimeMeasurementFact]
    public async Task Measure_learning_hot_paths()
    {
        var reports = new List<object>(); var at = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero); var now = at.AddDays(2);
        var questions = Enumerable.Range(1, 65).Select(n => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}")).ToArray();
        foreach (var count in new[] { 1_000, 2_000, 10_000 }) {
            await using var database = await TestDatabase.CreateAsync();
            var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ConnectionString;
            try {
                using var original = new PostgresApiFactory(connection, manualAgents: true);
                using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
                using var client = host.CreateClient();
                var contexts = host.Services.GetRequiredService<IDbContextFactory<SessionDbContext>>(); Guid[] general;
                await using (var db = await contexts.CreateDbContextAsync()) {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeLearningRows" ("Kind","Id","Json","DueAt")
                        SELECT 'Learning',id,jsonb_build_object('Id',id,'Domain',2,'Prompt','Synthetic hot-path fixture','Answer','Synthetic answer',
                            'Stability',0,'Difficulty',5,'DueAt',{at.AddMinutes(1)}::timestamptz + n * interval '1 second','CreatedAt',{at.AddDays(-2)})
                            || CASE WHEN n % 100 = 0 THEN jsonb_build_object('LabProvenance',jsonb_build_object('ItemId',id,'SourceName','Synthetic',
                                'Attribution','Synthetic','Licence','CC BY 4.0','PrivateUseOnly',false))
                               WHEN n % 50 = 0 THEN jsonb_build_object('InterviewRecordId',md5('hot-private-'||n::text)::uuid)
                               ELSE jsonb_build_object() END,
                            {at.AddMinutes(1)}::timestamptz + n * interval '1 second'
                        FROM (SELECT n,md5('hot-card-'||n::text)::uuid AS id FROM generate_series(1,{count}) n) fixture
                        """);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeLearningRows" ("Kind","Id","Json","DueAt")
                        SELECT 'Reviews',md5('hot-review-'||n::text)::uuid,
                            jsonb_build_object('RequestId',md5('hot-review-'||n::text)::uuid,
                                'Event',jsonb_build_object('Id',md5('hot-event-'||n::text)::uuid,'LearningItemId',md5('hot-card-'||n::text)::uuid,
                                    'Rating',3,'ResponseTime','00:00:04','ReviewedAt',{at}),
                                'Result',(SELECT "Json" FROM "RuntimeLearningRows" WHERE "Kind"='Learning' AND "Id"=md5('hot-card-'||n::text)::uuid)),NULL
                        FROM generate_series(1,{count}) n
                        """);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeTrainingRows" ("Kind","Id","Json")
                        SELECT 'TrainingAttempts',md5('hot-attempt-'||n::text)::uuid,
                            jsonb_build_object('Id',md5('hot-attempt-'||n::text)::uuid,'QuestionId',({questions})[1 + (n % 65)],'Skipped',false,'DeletedAt','null'::jsonb)
                        FROM generate_series(1,{count}) n
                        """);
                    // LHPM-L1: a due card for each authored question, so a spaced-review drill start chooses among real due question cards.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeLearningRows" ("Kind","Id","Json","DueAt")
                        SELECT 'Learning',q,jsonb_build_object('Id',q,'Domain',2,'Prompt','Synthetic question card','Answer','Synthetic answer',
                            'Stability',0,'Difficulty',5,'DueAt',{at},'CreatedAt',{at.AddDays(-2)},'MasteryScore',(i % 5)),{at}
                        FROM unnest({questions}) WITH ORDINALITY AS fixture(q,i)
                        """);
                    await db.Database.ExecuteSqlRawAsync("ANALYZE \"RuntimeLearningRows\"; ANALYZE \"RuntimeTrainingRows\"");
                    general = await db.RuntimeLearningRows.Where(x => x.Kind == "Learning" && !questions.Contains(x.Id)).OrderBy(x => x.DueAt).Select(x => x.Id).ToArrayAsync();
                }
                var store = host.Services.GetRequiredService<IRuntimeStore>();
                var session = Guid.NewGuid();
                await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(session, ActivityType.General, "Hot-path fixture", SessionStatus.Active, null, null, now, now, []));
                var drills = host.Services.GetRequiredService<TrainingDrillService>();
                var cards = (await store.ReadLearningItemsByIdsAsync(general.Take(512).ToArray())).Where(LearningOverviewBuilder.General).Select(c => c.Id).ToArray();
                List<double> due = [], next = [], rate = [], drill = [];
                for (var i = 0; i < 55; i++) {
                    var timer = Stopwatch.StartNew();
                    var context = await LearningContextReads.DueGeneralAsync(store, now, LearningContextReads.ContextDueCount);
                    Assert.Equal(3, context.Count); Assert.All(context, c => Assert.True(LearningOverviewBuilder.General(c)));
                    if (i >= 5) due.Add(timer.Elapsed.TotalMilliseconds);
                    timer.Restart(); Assert.Single(await LearningContextReads.DueGeneralAsync(store, now, 1));
                    if (i >= 5) next.Add(timer.Elapsed.TotalMilliseconds);
                    var request = new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Good, 0); var card = cards[i];
                    timer.Restart();
                    await store.UpdateWithLearningCardAsync(card, request.RequestId, (s, unit) => unit.Review(request, now, "not_measured"));
                    if (i >= 5) rate.Add(timer.Elapsed.TotalMilliseconds);
                    timer.Restart();
                    var started = await drills.StartAsync(new(Guid.NewGuid(), session, TrainingMode.SpacedReview, Topic: LearningDomain.Databases), default);
                    Assert.Contains(started.Drill.Steps[0].QuestionId, questions);
                    if (i >= 5) drill.Add(timer.Elapsed.TotalMilliseconds);
                }
                double P95(List<double> values) => values.Order().ElementAt(47);
                reports.Add(new { cards = count, labCards = count / 100, privateCards = count / 50 - count / 100, reviews = count, trainingAttempts = count,
                    samples = 50, warmup = 5, coreContextDueP95Ms = P95(due), recallNextP95Ms = P95(next), recallRateP95Ms = P95(rate), drillStartP95Ms = P95(drill) });
                if (count == 10_000)
                    Assert.All(new[] { P95(due), P95(next), P95(rate), P95(drill) }, p95 => Assert.True(p95 < 250, $"p95 {p95:F1} ms is over the 250 ms target."));
            } finally { using var pool = new NpgsqlConnection(connection); NpgsqlConnection.ClearPool(pool); }
        }
        await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("JARVIS_PERF_OUTPUT")!, JsonSerializer.Serialize(new {
            generatedAt = DateTimeOffset.UtcNow, synthetic = true, backgroundWorkers = false, pooled = true,
            boundary = "ADR 0063 slice 5 hot paths on the PostgreSQL runtime store: core_context due, recall next card, recall rating (the one-card operation), technical drill start. No provider calls.", reports
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
