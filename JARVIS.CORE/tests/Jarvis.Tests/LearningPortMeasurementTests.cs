using System.Diagnostics;
using System.Text.Json;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0063 slice 1 evidence (opt-in, like the other measurement harnesses): timings and EXPLAIN (ANALYZE, BUFFERS) plans for the
// batched card read, the Lab-scoped read and the attempted-questions read on 1,000/2,000/10,000-card synthetic fixtures, 1% of them
// Lab cards with one review each, and one training attempt per card spread over 65 questions. Synthetic data only.
public sealed partial class PostgresSessionTests
{
    [RuntimeMeasurementFact]
    public async Task Measure_learning_ports_and_capture_plans()
    {
        var reports = new List<object>(); var at = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        var questions = Enumerable.Range(1, 65).Select(n => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}")).ToArray();
        foreach (var count in new[] { 1_000, 2_000, 10_000 }) {
            await using var database = await TestDatabase.CreateAsync();
            var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Pooling = true }.ConnectionString;
            try {
                using var original = new PostgresApiFactory(connection, manualAgents: true);
                using var host = original.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));
                using var client = host.CreateClient();
                var contexts = host.Services.GetRequiredService<IDbContextFactory<SessionDbContext>>(); Guid[] ids;
                await using (var db = await contexts.CreateDbContextAsync()) {
                    // Cards: every 100th is a Lab card (LabProvenance object present); the rest are general.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeLearningRows" ("Kind","Id","Json","DueAt")
                        SELECT 'Learning',id,jsonb_build_object('Id',id,'Domain',2,'Prompt','Synthetic port fixture','Answer','Synthetic answer',
                            'Stability',0,'Difficulty',5,'DueAt',{at.AddDays(1)},'CreatedAt',{at.AddDays(-2)})
                            || CASE WHEN n % 100 = 0 THEN jsonb_build_object('LabProvenance',jsonb_build_object('ItemId',id,'SourceName','Synthetic',
                                'Attribution','Synthetic','Licence','CC BY 4.0','PrivateUseOnly',false)) ELSE jsonb_build_object() END,{at.AddDays(1)}
                        FROM (SELECT n,md5('port-card-'||n::text)::uuid AS id FROM generate_series(1,{count}) n) fixture
                        """);
                    // One review per card, so the Lab read has to pick its reviews out of every review.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeLearningRows" ("Kind","Id","Json","DueAt")
                        SELECT 'Reviews',md5('port-review-'||n::text)::uuid,
                            jsonb_build_object('RequestId',md5('port-review-'||n::text)::uuid,
                                'Event',jsonb_build_object('Id',md5('port-event-'||n::text)::uuid,'LearningItemId',md5('port-card-'||n::text)::uuid,
                                    'Rating',3,'ResponseTime','00:00:04','ReviewedAt',{at}),
                                'Result',(SELECT "Json" FROM "RuntimeLearningRows" WHERE "Kind"='Learning' AND "Id"=md5('port-card-'||n::text)::uuid)),NULL
                        FROM generate_series(1,{count}) n
                        """);
                    // One training attempt per card over 65 questions; every tenth skipped, every twentieth deleted.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "RuntimeTrainingRows" ("Kind","Id","Json")
                        SELECT 'TrainingAttempts',md5('port-attempt-'||n::text)::uuid,
                            jsonb_build_object('Id',md5('port-attempt-'||n::text)::uuid,'QuestionId',({questions})[1 + (n % 65)],
                                'Skipped',(n % 10 = 0),'DeletedAt',CASE WHEN n % 20 = 0 THEN to_jsonb({at}) ELSE 'null'::jsonb END)
                        FROM generate_series(1,{count}) n
                        """);
                    await db.Database.ExecuteSqlRawAsync("ANALYZE \"RuntimeLearningRows\"; ANALYZE \"RuntimeTrainingRows\"");
                    ids = await db.RuntimeLearningRows.Where(x => x.Kind == "Learning").OrderBy(x => x.Id).Select(x => x.Id).Take(65).ToArrayAsync();
                }
                var reader = host.Services.GetRequiredService<IRuntimeReader>();
                List<double> batch = [], lab = [], attempted = [];
                for (var i = 0; i < 55; i++) {
                    var timer = Stopwatch.StartNew(); Assert.Equal(65, (await reader.ReadLearningItemsByIdsAsync(ids)).Count);
                    if (i >= 5) batch.Add(timer.Elapsed.TotalMilliseconds);
                    timer.Restart(); var labRead = await reader.ReadLabLearningAsync();
                    Assert.Equal(count / 100, labRead.Cards.Count); Assert.Equal(count / 100, labRead.Reviews.Count);
                    if (i >= 5) lab.Add(timer.Elapsed.TotalMilliseconds);
                    timer.Restart(); Assert.Equal(65, (await reader.ReadAttemptedQuestionIdsAsync(questions)).Count);
                    if (i >= 5) attempted.Add(timer.Elapsed.TotalMilliseconds);
                }
                await using var stats = new NpgsqlConnection(connection); await stats.OpenAsync();
                async Task<JsonElement> Plan(string sql, string? name, object? value)
                {
                    await using var command = new NpgsqlCommand(sql, stats); if (name is not null) command.Parameters.AddWithValue(name, value!);
                    var json = (string)(await command.ExecuteScalarAsync())!; using var parsed = JsonDocument.Parse(json); return parsed.RootElement.Clone();
                }
                var labIds = (await reader.ReadLabLearningAsync()).Cards.Select(c => c.Id).ToArray();
                var batchPlan = await Plan("EXPLAIN (ANALYZE,BUFFERS,FORMAT JSON) SELECT \"Kind\",\"Id\",\"Json\",\"DueAt\" FROM \"RuntimeLearningRows\" WHERE \"Kind\"='Learning' AND \"Id\" = ANY(@ids)", "ids", ids);
                var labCardPlan = await Plan("EXPLAIN (ANALYZE,BUFFERS,FORMAT JSON) SELECT \"Kind\",\"Id\",\"Json\",\"DueAt\" FROM \"RuntimeLearningRows\" WHERE \"Kind\"='Learning' AND jsonb_typeof(\"Json\"->'LabProvenance')='object'", null, null);
                var labReviewPlan = await Plan("EXPLAIN (ANALYZE,BUFFERS,FORMAT JSON) SELECT \"Kind\",\"Id\",\"Json\",\"DueAt\" FROM \"RuntimeLearningRows\" WHERE \"Kind\"='Reviews' AND lower(\"Json\"->'Event'->>'LearningItemId') = ANY(@ids)", "ids", labIds.Select(id => id.ToString("D").ToLowerInvariant()).ToArray());
                var attemptedPlan = await Plan("EXPLAIN (ANALYZE,BUFFERS,FORMAT JSON) SELECT DISTINCT (\"Json\"->>'QuestionId')::uuid FROM \"RuntimeTrainingRows\" WHERE \"Kind\"='TrainingAttempts' AND (\"Json\"->>'QuestionId')::uuid = ANY(@ids) AND jsonb_typeof(\"Json\"->'DeletedAt') IS DISTINCT FROM 'string' AND (\"Json\"->>'Skipped') IS DISTINCT FROM 'true'", "ids", questions);
                Assert.Contains("Index", batchPlan.GetRawText(), StringComparison.Ordinal);
                Assert.Contains("IX_RuntimeLearningRows_ReviewCard", labReviewPlan.GetRawText(), StringComparison.Ordinal);
                double P95(List<double> values) => values.Order().ElementAt(47);
                reports.Add(new { cards = count, labCards = count / 100, reviews = count, trainingAttempts = count, samples = 50, warmup = 5,
                    batchOf65P95Ms = P95(batch), labReadP95Ms = P95(lab), attemptedOf65P95Ms = P95(attempted), batchPlan, labCardPlan, labReviewPlan, attemptedPlan });
            } finally { using var pool = new NpgsqlConnection(connection); NpgsqlConnection.ClearPool(pool); }
        }
        await File.WriteAllTextAsync(Environment.GetEnvironmentVariable("JARVIS_PERF_OUTPUT")!, JsonSerializer.Serialize(new {
            generatedAt = DateTimeOffset.UtcNow, synthetic = true, backgroundWorkers = false, pooled = true,
            boundary = "ADR 0063 slice 1 ports on the PostgreSQL runtime reader. No provider/hardware calls; not a mutation benchmark.", reports
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
