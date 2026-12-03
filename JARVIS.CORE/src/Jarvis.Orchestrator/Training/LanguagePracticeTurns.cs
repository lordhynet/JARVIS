using System.Security.Cryptography;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Training;

/// <summary>
/// PF-04: the write of one language practice turn into the canonical attempt history. It is the only writer of a practice-marked
/// attempt, and it never calls <c>TrainingService.Apply</c> or <c>Prepare</c>.
/// <list type="bullet">
/// <item>It writes the attempt, its <see cref="SubmitKind"/> receipt and the drill's advance, and nothing else: no learning card,
/// baseline, baseline review or review.</item>
/// <item>The answer is the captured text, unchanged apart from surrounding space. Nothing is scored.</item>
/// <item>The drill's content must still match the running code (<see cref="CurrentItem"/>); otherwise the write refuses with
/// <see cref="ContentChanged"/> and the caller ends the drill.</item>
/// <item>Replay is decided from the receipt. An operation that already holds an ordinary attempt is refused.</item>
/// <item>Two caps, both counting tombstoned rows as the shared cap always has: the shared history cap, and a lower cap for
/// practice turns so they can never crowd out interview history.</item>
/// </list>
/// This is a state function for a caller that already holds the Forge fences in the same transaction (conversation, device, lease,
/// lock, retirement, privacy, availability, the switch, programme and window continuity). It checks none of them, and it is not
/// reachable from any route yet.
/// </summary>
public static class LanguagePracticeTurns
{
    public const string SubmitKind = "practice-submit";
    public const string ContentChanged = "language_content_changed";
    public const int MaximumTurns = 3000, SharedMaximum = 10000;

    /// <summary>The fingerprint stored on a practice receipt. Its shape is stored data and must never change.</summary>
    public static string Fingerprint(Guid sessionId, Guid drillId, int stepIndex, TrainingMode mode, string locale, string itemKey, int itemVersion,
        string catalogueVersion, string profilesVersion, Guid captureId, string text) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, SessionId = sessionId, DrillId = drillId, StepIndex = stepIndex, Mode = mode, Locale = locale, ItemKey = itemKey, ItemVersion = itemVersion,
            CatalogueVersion = catalogueVersion, ProfilesVersion = profilesVersion, CaptureId = captureId, Text = text
        })));

    /// <summary>
    /// The catalogue item for a language drill's step, or null when the drill's content no longer matches the running code: its
    /// recorded versions differ, its locale isn't a starter profile, or the step's item and version aren't in the catalogue for
    /// that locale. Checked when a turn is written and when a drill is resumed, never when a stored row is loaded.
    /// </summary>
    public static ForgeDrillItem? CurrentItem(TrainingDrill drill, TrainingDrillStep step) =>
        drill.Language is { } language && language.CatalogueVersion == ForgeDrillCatalog.Version && language.ProfilesVersion == ForgeLanguageProfiles.Version &&
        ForgeLanguageProfiles.IsStarter(language.Locale)
            ? ForgeDrillCatalog.All.FirstOrDefault(item => item.Locale == language.Locale && item.Id == step.QuestionId && item.Version == step.QuestionVersion)
            : null;

    public const string SwitchedOff = "language_practice_off";

    /// <summary>
    /// Clears the fingerprint of a removed practice turn's receipt, so a replay of its capture is refused as purged and can neither
    /// match the old words nor restore them. Called wherever a practice turn is tombstoned. A practice turn's receipt is keyed by
    /// the turn's own ID. Does nothing for an ordinary attempt.
    /// </summary>
    public static void PurgeReceipt(RuntimeState state, TrainingAttempt removed)
    {
        if (removed.Practice is null) return;
        if (state.TrainingOperations.TryGetValue(removed.Id, out var receipt) && receipt.Kind == SubmitKind && receipt.AttemptId == removed.Id)
            state.TrainingOperations[removed.Id] = receipt with { Fingerprint = "" };
    }

    public static TrainingAttempt Apply(RuntimeState state, Guid operation, TrainingDrill drill, Guid captureId, string? capturedText, DateTimeOffset now)
    {
        Guard.Require(operation != Guid.Empty && captureId != Guid.Empty, 400, "An answer and its capture are required.");
        var language = drill.Language;
        Guard.Require(language is not null, 409, "This is not a language practice drill.");
        // An operation that already holds an ordinary attempt is never turned into, or answered as, a practice turn.
        Guard.Require(!state.TrainingAttempts.TryGetValue(operation, out var existing) || existing.Practice is not null, 409,
            "That answer belongs to ordinary practice and can't be used here.", PracticeTurns.Code);
        var text = Guard.Text(capturedText, "Answer", 20000);

        if (state.TrainingOperations.TryGetValue(operation, out var prior))
        {
            // Replay is decided from the receipt, in the same order as every other replay: purged first, then the removed answer.
            Guard.Require(!string.IsNullOrEmpty(prior.Fingerprint), 409, "This training operation was purged; start a new practice request.", CapturedAnswerReplay.Purged);
            var saved = existing?.Practice;
            Guard.Require(existing is not null && saved is not null, 409, "That saved answer has no practice record; it cannot be replayed.");
            Guard.Require(existing.DeletedAt is null, 409, "That saved answer was removed; it cannot be replayed.");
            var replayed = existing.DrillId is { } savedDrill && existing.StepIndex is { } savedStep
                ? Fingerprint(existing.SessionId, savedDrill, savedStep, existing.Mode, saved.Locale, saved.ItemKey, saved.ItemVersion, saved.CatalogueVersion,
                    saved.ProfilesVersion, captureId, text)
                : null;
            Guard.Require(prior.Kind == SubmitKind && prior.AttemptId == existing.Id && prior.Fingerprint == replayed, 409,
                "That saved answer belongs to different practice input; it cannot be replayed.");
            return existing;
        }
        Guard.Require(existing is null, 409, "That saved answer has no replay record; it cannot be replayed.");

        Guard.Require(drill.Status == "Active" && drill.AttemptIds.Count < drill.Steps.Count, 409, "This language practice has ended.");
        var index = drill.AttemptIds.Count; var step = drill.Steps[index];
        var item = CurrentItem(drill, step);
        Guard.Require(item is not null, 409, "The language content changed since this practice started. Start it again.", ContentChanged);
        Guard.Require(state.TrainingAttempts.Count < SharedMaximum, 409, "Training history is full. Additional attempts are unavailable in this personal test build.");
        Guard.Require(state.TrainingAttempts.Values.Count(a => a.Practice is not null) < MaximumTurns, 409,
            "Language practice history is full. Remove language practice history to continue.");

        var sequence = state.NextTrainingSequence;
        state.NextTrainingSequence = checked(sequence + 1);
        var attempt = new TrainingAttempt(operation, drill.SessionId, item.Id, item.Version, drill.Mode, sequence, 1, false, now, [new(1, text, "text_only", now)], [],
            DrillId: drill.Id, StepIndex: index,
            Practice: new(PracticeTurnRecord.Language, language.Locale, item.Key, item.Version, language.CatalogueVersion, language.ProfilesVersion,
                PracticeTurnRecord.PracticeOnly, captureId));
        state.TrainingAttempts.Add(attempt.Id, attempt);
        state.TrainingOperations.Add(operation, new(SubmitKind, attempt.Id,
            Fingerprint(drill.SessionId, drill.Id, index, drill.Mode, language.Locale, item.Key, item.Version, language.CatalogueVersion, language.ProfilesVersion, captureId, text)));
        state.TrainingDrills[drill.Id] = drill with { Revision = checked(drill.Revision + 1), AttemptIds = [.. drill.AttemptIds, attempt.Id],
            Status = index + 1 == drill.Steps.Count ? "Completed" : "Active" };
        return attempt;
    }
}
