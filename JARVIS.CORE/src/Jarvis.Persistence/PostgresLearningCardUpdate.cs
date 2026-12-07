using System.Diagnostics;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

public sealed partial class PostgresRuntimeStore
{
    // ADR 0063 §3: one transaction under the privacy gate and the runtime root lock (inside UpdateInTransactionAsync): the card row,
    // the replay review row and, for a training card, the sequence control are read after the lock; the callback decides; the card,
    // review and sequence rows are saved by the same SaveChanges as the runtime change. No other card or review is loaded.
    public async Task<T> UpdateWithLearningCardAsync<T>(Guid cardId, Guid reviewRequestId, Func<RuntimeState, LearningCardUnit, T> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var started = Stopwatch.GetTimestamp();
        await using var db = await factory.CreateDbContextAsync(ct);
        var phase = CoreTelemetry.RecordStoragePhase(started, "learning-card.update.context");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await PostgresPrivacyGate.LockAsync(db, ct);
        phase = CoreTelemetry.RecordStoragePhase(phase, "learning-card.update.privacy_gate");
        var outcome = await UpdateInTransactionAsync(db, async state =>
        {
            var replayRow = await db.RuntimeLearningRows.AsNoTracking().SingleOrDefaultAsync(
                x => x.Kind == nameof(RuntimeState.Reviews) && x.Id == reviewRequestId, ct);
            LearningReview? replay = null;
            if (replayRow is not null) {
                replay = JsonSerializer.Deserialize<LearningReview>(replayRow.Json) ?? throw new InvalidDataException("Null persisted review.");
                if (replay.RequestId != replayRow.Id) throw new InvalidDataException("Review dictionary and record identities differ.");
            }
            var cardRow = await db.RuntimeLearningRows.SingleOrDefaultAsync(x => x.Kind == nameof(RuntimeState.Learning) && x.Id == cardId, ct);
            var card = cardRow is null ? null : LearningCard(cardRow);
            RuntimeLearningControlRow? control = null;
            if (card is not null && await db.RuntimeLearningRows.AsNoTracking().SingleOrDefaultAsync(
                    x => x.Kind == nameof(RuntimeState.TrainingBaselines) && x.Id == cardId, ct) is { } baseline) {
                _ = LearningCard(baseline);   // the canonical baseline identity check
                control = await db.RuntimeLearningState.SingleAsync(x => x.Id == 1, ct);
            }
            var unit = new LearningCardUnit(cardId, reviewRequestId, card, replay, control?.NextTrainingSequence);
            // VRRS-M1: the whole learning store stays unloaded for this write. Any access fails closed (and aborts the transaction),
            // so the learning diff saved after the callback can never overwrite the card, review or sequence written below.
            Guard.Require(!state.AreLearningPropertiesLoaded, 500, "Learning state was loaded before the card write.");
            LearningCardGuard.Close(state);
            var result = update(state, unit);
            Guard.Require(!state.AreLearningPropertiesLoaded, 500, "Learning state was loaded during the card write.");
            if (unit.Change is { AddedReview: { } added } change) {
                Guard.Require(cardRow is not null, 404, "Learning item not found.");
                cardRow!.Json = JsonSerializer.Serialize(change.Result);
                cardRow.DueAt = change.Result.DueAt.ToUniversalTime();
                db.RuntimeLearningRows.Add(new() { Kind = nameof(RuntimeState.Reviews), Id = added.RequestId, Json = JsonSerializer.Serialize(added) });
                if (change.ManualSequence is long sequence) {
                    db.RuntimeLearningRows.Add(new() { Kind = nameof(RuntimeState.TrainingManualSequences), Id = added.RequestId, Json = JsonSerializer.Serialize(sequence) });
                    control!.NextTrainingSequence = change.NextSequence!.Value;
                }
            }
            return result;
        }, started, phase, ct);
        await tx.CommitAsync(ct);
        audioChanges?.LeaseChanged(outcome.Before, outcome.After);
        CoreTelemetry.RecordStoragePhase(outcome.SavedAt, "learning-card.update.commit");
        return outcome.Result;
    }
}
