using System.Diagnostics;
using System.Globalization;
using Jarvis.Orchestrator.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// Same complete-unit callbacks and D2/root writer transaction, one canonical training authority.
internal sealed class PostgresRuntimeTrainingState
{
    private readonly SessionDbContext db;
    private RuntimeTrainingSnapshot? before;
    public static bool IsProperty(string name) => name is nameof(RuntimeState.TrainingAttempts) or nameof(RuntimeState.TrainingOperations);
    public PostgresRuntimeTrainingState(SessionDbContext db, RuntimeState state)
    {
        this.db = db;
        state.DeferTrainingProperties(() => before = Load(state), AnswerTimes);
    }
    // One session's times only, as text so no precision is lost. Same transaction and canonical rows as the full load.
    private IReadOnlyList<DateTimeOffset> AnswerTimes(Guid sessionId)
    {
        var phase = Stopwatch.GetTimestamp();
        var times = db.Database.SqlQuery<string>($"""
            SELECT "Json"->>'SubmittedAt' AS "Value" FROM "RuntimeTrainingRows"
            WHERE "Kind"='TrainingAttempts' AND ("Json"->>'SessionId')::uuid = {sessionId} AND ("Json"->>'Skipped') IS DISTINCT FROM 'true'
            """).ToArray().Select(x => DateTimeOffset.Parse(x, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)).ToArray();
        CoreTelemetry.RecordStoragePhase(phase, "runtime.training.answer_times");
        return times;
    }
    private RuntimeTrainingSnapshot Load(RuntimeState state)
    {
        var phase = Stopwatch.GetTimestamp();
        var snapshot = RuntimeTrainingSnapshot.Read(db.RuntimeTrainingRows.AsNoTracking().ToArray());
        state.TrainingAttempts = snapshot.TrainingAttempts.ToDictionary();
        state.TrainingOperations = snapshot.TrainingOperations.ToDictionary();
        CoreTelemetry.RecordStoragePhase(phase, "runtime.training.hydrate");
        return snapshot;
    }
    public void Apply(RuntimeState state)
    {
        if (!state.AreTrainingPropertiesLoaded) return;
        var phase = Stopwatch.GetTimestamp();
        // Erasure/new empty state is complete: old rows must never overwrite its after-image.
        before ??= Load(new RuntimeState());
        var changes = before.Prepare(state.TrainingAttempts, state.TrainingOperations);
        foreach (var key in changes.Removed) db.RuntimeTrainingRows.Remove(new() { Kind = key.Kind, Id = key.Id });
        foreach (var row in changes.Upserts)
        {
            var existed = row.Kind == nameof(RuntimeState.TrainingAttempts)
                ? before.TrainingAttempts.ContainsKey(row.Id) : before.TrainingOperations.ContainsKey(row.Id);
            if (existed) db.RuntimeTrainingRows.Update(row); else db.RuntimeTrainingRows.Add(row);
        }
        CoreTelemetry.RecordStoragePhase(phase, "runtime.training.diff");
    }
}
