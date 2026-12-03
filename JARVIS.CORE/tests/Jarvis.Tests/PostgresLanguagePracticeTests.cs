using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Jarvis.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Jarvis.Tests;

// PF-04 on PostgreSQL (LFW-L2): language practice rows survive a restart unchanged, and removing them by scoped deletion,
// retention or the owner's hard removal behaves on PostgreSQL as it does in memory.
public sealed partial class PostgresSessionTests
{
    private static readonly DateTimeOffset LanguageAt = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    internal sealed record LanguageRows(TrainingAttempt Turn, TrainingOperation TurnReceipt, TrainingAttempt Interview, TrainingOperation InterviewReceipt, TrainingDrill Drill);

    internal static LanguageRows SeedLanguageRows(RuntimeState s)
    {
        var item = ForgeDrillCatalog.For("fr-FR")[0]; var session = Guid.NewGuid();
        var drill = new TrainingDrill(Guid.NewGuid(), session, TrainingMode.RapidDrill, null, 2, "Active", LanguageAt,
            [new(0, item.Id, item.Version, item.Key, item.Instruction, item.ModelAnswer, ""), new(1, item.Id, item.Version, item.Key, item.Instruction, item.ModelAnswer, "")], [],
            Forge: new(Guid.NewGuid(), "owner", 1), Language: new("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version));
        var turn = new TrainingAttempt(Guid.NewGuid(), session, item.Id, item.Version, TrainingMode.RapidDrill, 5, 1, false, LanguageAt,
            [new(1, "Bonjour, je m'appelle Paul et j'habite à Londres.", "text_only", LanguageAt)], [], DrillId: drill.Id, StepIndex: 0,
            Practice: new("language", "fr-FR", item.Key, item.Version, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version, "practice_only", Guid.NewGuid()));
        var interview = new TrainingAttempt(Guid.NewGuid(), session, QuestionBank.All[0].Id, QuestionBank.All[0].Version, TrainingMode.RapidDrill, 6, 1, false, LanguageAt,
            [new(1, "Use an idempotency key at the ledger.", "text_only", LanguageAt)], []);
        var turnReceipt = new TrainingOperation(LanguagePracticeTurns.SubmitKind, turn.Id, "practice-fingerprint");
        var interviewReceipt = new TrainingOperation("submit", interview.Id, "interview-fingerprint");
        s.TrainingDrills[drill.Id] = drill with { AttemptIds = [turn.Id] };
        s.TrainingAttempts[turn.Id] = turn; s.TrainingOperations[turn.Id] = turnReceipt;
        s.TrainingAttempts[interview.Id] = interview; s.TrainingOperations[interview.Id] = interviewReceipt;
        s.NextTrainingSequence = Math.Max(s.NextTrainingSequence, 7);
        return new(turn, turnReceipt, interview, interviewReceipt, drill with { AttemptIds = [turn.Id] });
    }

    private static WebApplicationFactory<Program> LanguageHost(PostgresApiFactory root) =>
        root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.RemoveAll<IHostedService>()));

    private static async Task<string?> RawTrainingRow(IServiceProvider services, string kind, Guid id)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<SessionDbContext>>().CreateDbContextAsync();
        return (await db.RuntimeTrainingRows.AsNoTracking().SingleOrDefaultAsync(r => r.Kind == kind && r.Id == id))?.Json;
    }

    [PostgresFact]
    public async Task Language_rows_round_trip_and_scoped_deletion_clears_only_a_practice_receipt()
    {
        await using var database = await TestDatabase.CreateAsync();
        LanguageRows rows;
        using (var firstRoot = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        using (var first = LanguageHost(firstRoot))
            rows = await first.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(SeedLanguageRows);

        // A fresh host reads every row back unchanged, practice and language fields included.
        using var root = new PostgresApiFactory(database.ConnectionString, manualAgents: true); using var host = LanguageHost(root);
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var read = await store.ReadAsync(s => (s.TrainingAttempts[rows.Turn.Id], s.TrainingOperations[rows.Turn.Id], s.TrainingAttempts[rows.Interview.Id],
            s.TrainingOperations[rows.Interview.Id], s.TrainingDrills[rows.Drill.Id]));
        Assert.Equal(JsonSerializer.Serialize(rows.Turn), JsonSerializer.Serialize(read.Item1));
        Assert.Equal(rows.TurnReceipt, read.Item2);
        Assert.Equal(JsonSerializer.Serialize(rows.Interview), JsonSerializer.Serialize(read.Item3));
        Assert.Equal(rows.InterviewReceipt, read.Item4);
        Assert.Equal(JsonSerializer.Serialize(rows.Drill), JsonSerializer.Serialize(read.Item5));
        Assert.Contains("\"Practice\"", await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingAttempts), rows.Turn.Id));
        Assert.DoesNotContain("\"Practice\"", await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingAttempts), rows.Interview.Id));

        var training = new TrainingService(store, host.Services.GetRequiredService<Jarvis.Orchestrator.Sessions.ISessionStore>(), TimeProvider.System);
        // Correction on PostgreSQL refuses a practice turn before any baseline read (a French turn has no baseline), and writes nothing.
        var turnRow = await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingAttempts), rows.Turn.Id);
        var correction = await Assert.ThrowsAsync<DomainException>(() => training.CorrectAsync(rows.Turn.Id, new(Guid.NewGuid(), rows.Turn.Revision, "Changed."), default));
        Assert.Equal((409, PracticeTurns.Code), (correction.StatusCode, correction.Code));
        Assert.Equal(turnRow, await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingAttempts), rows.Turn.Id));
        // Scoped deletion on PostgreSQL (its own write path) clears the practice receipt in the same transaction.
        Assert.True(await training.DeleteAsync(rows.Turn.Id, rows.Turn.Revision, default));
        var receiptJson = await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingOperations), rows.Turn.Id);
        Assert.Equal(rows.TurnReceipt with { Fingerprint = "" }, JsonSerializer.Deserialize<TrainingOperation>(receiptJson!));
        Assert.NotNull(await store.ReadAsync(s => s.TrainingAttempts[rows.Turn.Id].DeletedAt));
        // An ordinary answer's receipt is left exactly as it was.
        Assert.True(await training.DeleteAsync(rows.Interview.Id, rows.Interview.Revision, default));
        Assert.Equal(rows.InterviewReceipt, JsonSerializer.Deserialize<TrainingOperation>((await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingOperations), rows.Interview.Id))!));

        // The cleared receipt survives a restart, so a replay of the capture is refused as purged.
        using var againRoot = new PostgresApiFactory(database.ConnectionString, manualAgents: true); using var again = LanguageHost(againRoot);
        var restarted = again.Services.GetRequiredService<IRuntimeStore>();
        var refused = await restarted.ReadAsync(s => Assert.Throws<DomainException>(() =>
            LanguagePracticeTurns.Apply(s, rows.Turn.Id, rows.Drill, rows.Turn.Practice!.CaptureId, rows.Turn.Answers[0].Text, LanguageAt)));
        Assert.Equal((409, CapturedAnswerReplay.Purged), (refused.StatusCode, refused.Code));
    }

    [PostgresFact]
    public async Task Retention_on_postgres_clears_a_retired_practice_receipt()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var root = new PostgresApiFactory(database.ConnectionString, manualAgents: true); using var host = LanguageHost(root);
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        using var epoch = PrivacyContext.Enter(0);
        var rows = await store.UpdateAsync(SeedLanguageRows);
        var policy = new RetentionPolicy(); var at = LanguageAt.AddDays(policy.AnswerDays + 1);
        var preview = await privacy.PreviewAsync(policy, at);
        Assert.True(preview.Eligible.TrainingAnswers >= 2, JsonSerializer.Serialize(preview.Eligible));
        await privacy.RetainAsync(new ApplyRetentionRequest(Guid.NewGuid(), at, preview.PolicyFingerprint, PrivacyData.RetentionPhrase), policy, at);

        var receipt = JsonSerializer.Deserialize<TrainingOperation>((await RawTrainingRow(host.Services, nameof(RuntimeState.TrainingOperations), rows.Turn.Id))!);
        Assert.Equal(rows.TurnReceipt with { Fingerprint = "" }, receipt);
        var turn = await store.ReadAsync(s => s.TrainingAttempts[rows.Turn.Id]);
        Assert.Equal((true, 0), (turn.DeletedAt is not null, turn.Answers.Count));
        Assert.NotNull(turn.Practice);                                                         // still a practice turn, so it stays out of interview history
    }

    [PostgresFact]
    public async Task Removing_language_history_on_postgres_deletes_the_rows_and_keeps_interview_history()
    {
        await using var database = await TestDatabase.CreateAsync();
        LanguageRows rows;
        using (var firstRoot = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        using (var first = LanguageHost(firstRoot))
        {
            var store = first.Services.GetRequiredService<IRuntimeStore>();
            rows = await store.UpdateAsync(SeedLanguageRows);
            // A tombstoned practice turn is removed too.
            await store.UpdateAsync(s => { var t = s.TrainingAttempts[rows.Turn.Id]; s.TrainingAttempts[t.Id] = t with { DeletedAt = LanguageAt, Answers = [], Revision = 2 }; return true; });
            Assert.Equal(new LanguagePracticeRemoved(1, 1, 1, 0, 0), await first.Services.GetRequiredService<LanguagePracticeHistory>().RemoveAsync(default));
            // No tombstone row is left behind.
            Assert.Null(await RawTrainingRow(first.Services, nameof(RuntimeState.TrainingAttempts), rows.Turn.Id));
            Assert.Null(await RawTrainingRow(first.Services, nameof(RuntimeState.TrainingOperations), rows.Turn.Id));
            Assert.NotNull(await RawTrainingRow(first.Services, nameof(RuntimeState.TrainingAttempts), rows.Interview.Id));
            Assert.NotNull(await RawTrainingRow(first.Services, nameof(RuntimeState.TrainingOperations), rows.Interview.Id));
        }

        // After a restart nothing language-shaped remains, and interview history is unchanged.
        using var root = new PostgresApiFactory(database.ConnectionString, manualAgents: true); using var host = LanguageHost(root);
        var after = await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (
            Turns: s.TrainingAttempts.Values.Count(a => a.Practice is not null), Receipts: s.TrainingOperations.Values.Count(o => o.Kind == LanguagePracticeTurns.SubmitKind),
            Drills: s.TrainingDrills.Values.Count(d => d.Language is not null), Interview: JsonSerializer.Serialize(s.TrainingAttempts[rows.Interview.Id]),
            InterviewReceipt: s.TrainingOperations[rows.Interview.Id]));
        Assert.Equal((0, 0, 0), (after.Turns, after.Receipts, after.Drills));
        Assert.Equal(JsonSerializer.Serialize(rows.Interview), after.Interview);
        Assert.Equal(rows.InterviewReceipt, after.InterviewReceipt);
    }

    [PostgresFact]
    public async Task Language_rows_survive_migrating_down_past_canonical_training_rows_and_up_again()
    {
        await using var database = await TestDatabase.CreateAsync();
        LanguageRows rows; string turn, receipt, drill, purgedTurn, purgedReceipt, interview; var purged = Guid.NewGuid();
        using (var root = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        using (var host = LanguageHost(root))
        {
            var store = host.Services.GetRequiredService<IRuntimeStore>();
            rows = await store.UpdateAsync(SeedLanguageRows);
            // A removed turn whose receipt was purged, beside the live one.
            await store.UpdateAsync(s =>
            {
                var removed = rows.Turn with { Id = purged, Revision = 2, Answers = [], DeletedAt = LanguageAt, StepIndex = 1 };
                s.TrainingAttempts[purged] = removed; s.TrainingOperations[purged] = new(LanguagePracticeTurns.SubmitKind, purged, "");
                return true;
            });
            (turn, receipt, drill) = await store.ReadAsync(s => (JsonSerializer.Serialize(s.TrainingAttempts[rows.Turn.Id]),
                JsonSerializer.Serialize(s.TrainingOperations[rows.Turn.Id]), JsonSerializer.Serialize(s.TrainingDrills[rows.Drill.Id])));
            (purgedTurn, purgedReceipt, interview) = await store.ReadAsync(s => (JsonSerializer.Serialize(s.TrainingAttempts[purged]),
                JsonSerializer.Serialize(s.TrainingOperations[purged]), JsonSerializer.Serialize(s.TrainingAttempts[rows.Interview.Id])));
        }
        await using var db = SchemaContext(database.ConnectionString); var migrator = db.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync(BeforeTrainingRows);
        // Down: the rows are back in the cold document with their practice and language fields.
        var cold = JsonSerializer.Deserialize<RuntimeState>((await db.RuntimeDocuments.AsNoTracking().SingleAsync()).Json)!;
        Assert.Equal(turn, JsonSerializer.Serialize(cold.TrainingAttempts[rows.Turn.Id]));
        Assert.Equal(receipt, JsonSerializer.Serialize(cold.TrainingOperations[rows.Turn.Id]));
        Assert.NotNull(cold.TrainingAttempts[rows.Turn.Id].Practice);
        Assert.Equal(purgedTurn, JsonSerializer.Serialize(cold.TrainingAttempts[purged]));
        Assert.Equal(purgedReceipt, JsonSerializer.Serialize(cold.TrainingOperations[purged]));
        Assert.Equal("", cold.TrainingOperations[purged].Fingerprint);
        Assert.Equal(interview, JsonSerializer.Serialize(cold.TrainingAttempts[rows.Interview.Id]));
        await db.Database.MigrateAsync();
        // Up again: a fresh host reads every language row unchanged.
        using var againRoot = new PostgresApiFactory(database.ConnectionString, manualAgents: true); using var again = LanguageHost(againRoot);
        var after = await again.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (JsonSerializer.Serialize(s.TrainingAttempts[rows.Turn.Id]),
            JsonSerializer.Serialize(s.TrainingOperations[rows.Turn.Id]), JsonSerializer.Serialize(s.TrainingDrills[rows.Drill.Id])));
        Assert.Equal((turn, receipt, drill), after);
        var others = await again.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (JsonSerializer.Serialize(s.TrainingAttempts[purged]),
            JsonSerializer.Serialize(s.TrainingOperations[purged]), JsonSerializer.Serialize(s.TrainingAttempts[rows.Interview.Id])));
        Assert.Equal((purgedTurn, purgedReceipt, interview), others);
        Assert.Equal(rows.Turn.Answers[0].Text, JsonSerializer.Deserialize<TrainingAttempt>(turn)!.Answers[0].Text);   // accented text unchanged
        Assert.Contains("\"Practice\"", await RawTrainingRow(again.Services, nameof(RuntimeState.TrainingAttempts), rows.Turn.Id));
    }
}

// PF-04: language turns and drills are the owner's data like any other practice: exported, and removed by erasure.
public sealed class LanguagePracticePrivacyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Export_includes_language_turns_and_drills_and_erasure_removes_them()
    {
        using var factory = new JarvisApiFactory(); using var client = factory.CreateAuthorisedClient();
        var privacy = factory.Services.GetRequiredService<IPrivacyStore>();
        var rows = await factory.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(PostgresSessionTests.SeedLanguageRows);

        var export = await privacy.ExportAsync(Now);
        var turn = Assert.Single(export.Training, a => a.Id == rows.Turn.Id);
        Assert.Equal(JsonSerializer.Serialize(rows.Turn), JsonSerializer.Serialize(turn));
        Assert.Equal(rows.Turn.Practice, turn.Practice);
        Assert.Contains(export.Training, a => a.Id == rows.Interview.Id);
        var drill = Assert.Single(export.Drills, d => d.Id == rows.Drill.Id);
        Assert.Equal(rows.Drill.Language, drill.Language);
        Assert.Equal(rows.Turn.Answers[0].Text, turn.Answers[0].Text);   // accents and apostrophes unchanged

        var status = await privacy.StatusAsync();
        var erased = await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), PrivacyData.Hash("old-key"), Now);
        // Erasure removes every language row with the rest of the owner's data.
        var after = await privacy.ExportAsync(Now.AddMinutes(1));
        Assert.Empty(after.Training); Assert.Empty(after.Drills);
        var reopened = await privacy.ReopenAsync(new(erased.Revision, PrivacyData.ReopenPhrase), PrivacyData.Hash("new-key"));
        using (PrivacyContext.Enter(reopened.Epoch))
        {
            var left = await factory.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.TrainingDrills.Count));
            Assert.Equal((0, 0, 0), left);
        }
    }
}
