using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

public static class SpeechDelivery
{
    public const string PcmQuietMethod = "core-pcm-quiet-v1";
    public static void ValidateTiming(SpeechTiming? timing, double? seconds)
    {
        if (timing is null) return;
        Guard.Require(seconds is > 0 && timing.Method == PcmQuietMethod && double.IsFinite(timing.AudioSeconds) && double.IsFinite(timing.QuietSeconds) &&
            timing.AudioSeconds is > 0 and <= 180 && timing.QuietSeconds >= 0 && timing.QuietSeconds <= timing.AudioSeconds &&
            Math.Abs(timing.AudioSeconds - seconds.Value) <= .025, 400, "Speech timing must match bounded captured audio.");
    }
    public static SpeechDeliveryTurn Measure(VoiceTurn turn)
    {
        Guard.Require(turn.Role == ChatRoles.User && !turn.Restricted, 409, "Only unrestricted captured user speech has delivery metrics.");
        ValidateTiming(turn.Timing, turn.SpeechSeconds);
        var text = TextCoach.Analyse(turn.Text, turn.SpeechSeconds);
        var first = Regex.Split(turn.Text.Trim(), @"[.!?\r\n]").FirstOrDefault() ?? "";
        var opening = text.WordCount == 0 ? 0 : (TextCoach.Analyse(first, null).WordCount <= 25 ? 1 : 0) +
            (Regex.IsMatch(first, @"^(?:the (?:main )?(?:point|outcome)|my (?:point|recommendation)|I (?:recommend|chose|decided|owned)|in summary)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? 1 : 0);
        var pronouns = text.FirstPersonSingularCount + text.FirstPersonPluralCount;
        return new(turn.Id, turn.SessionId, turn.At, text.WordCount, turn.SpeechSeconds,
            text.ApproximateWordsPerMinute, text.FillerCandidates, text.FirstPersonSingularCount, text.FirstPersonPluralCount,
            pronouns > 0 ? Math.Round((double)text.FirstPersonSingularCount / pronouns, 3) : null,
            turn.Timing is { } timing ? Math.Round(timing.QuietSeconds / timing.AudioSeconds, 3) : null, opening,
            turn.Timing is not null ? "Core PCM quiet-frame heuristic within provider VAD range" : turn.SpeechSeconds is > 0 ? "Provider VAD duration; pause timing unavailable" : "Timing unavailable");
    }
    // ADR 0071: label a measured turn against its practice's guide; untimed speech or no context gives no labels.
    public static SpeechDeliveryTurn Label(SpeechDeliveryTurn turn, string? context)
    {
        if (context is null || !PaceTargets.Guides.TryGetValue(context, out var guide)) return turn;
        return turn with { PaceContext = context, PaceGuideVersion = PaceTargets.Version,
            PaceLabel = PaceTargets.Compare(turn.WordsPerMinute, guide.MinimumWordsPerMinute, guide.MaximumWordsPerMinute) ?? "pace unknown",
            QuietLabel = PaceTargets.CompareQuiet(turn.PauseRatio, guide.MinimumQuietShare, guide.MaximumQuietShare) };
    }

    public static IReadOnlyList<SpeechDeliverySession> Sessions(RuntimeState state, Guid? sessionId = null, Func<Guid, string?>? contextOf = null)
    {
        // The context of each turn: from the caller (a scenario debrief knows its scenario), else from the linked coaching record.
        var linked = contextOf is null ? PaceTargets.LinkedTurns(state) : null;
        string? ContextOf(Guid turn) => contextOf is not null ? contextOf(turn) : linked!.GetValueOrDefault(turn);
        return SessionsCore(state, sessionId, ContextOf, contextOf is null ? SlowerRepeat.Answers(state) : null);
    }

    private static IReadOnlyList<SpeechDeliverySession> SessionsCore(RuntimeState state, Guid? sessionId, Func<Guid, string?> contextOf,
        IReadOnlyDictionary<Guid, VoiceCoaching>? repeats)
    {
        var recent = state.VoiceTurns.Values
        .Where(t => t.Role == ChatRoles.User && !t.Restricted && !state.RetiredSessions.Contains(t.SessionId) && (sessionId is null || t.SessionId == sessionId))
        .Select(ForRead)
        .GroupBy(t => t.SessionId).OrderByDescending(g => g.Max(t => t.At)).Take(30).ToArray();
        // Each comparison asks for its session's technical answer times, so they are read together first.
        if (repeats is not null) state.ReadTrainingAnswerTimes(recent.Where(g => g.Any(t => repeats.ContainsKey(t.Id))).Select(g => g.Key));
        return recent.Select(group => {
            var turns = group.OrderBy(t => t.At).ThenBy(t => t.Id).Select(t => Label(Measure(t), contextOf(t.Id))).ToArray();
            var timed = turns.Where(t => t.Seconds is > 0).ToArray();
            var pauses = group.Where(t => t.Timing is not null).Select(t => t.Timing!).ToArray();
            var session = new SpeechDeliverySession(group.Key, turns[^1].At, turns.Length, turns.Sum(t => t.Words), timed.Length,
                timed.Length > 0 ? Math.Round(timed.Sum(t => t.Words) * 60d / timed.Sum(t => t.Seconds!.Value), 1) : null,
                turns.Sum(t => t.Fillers), turns.Sum(t => t.FirstPersonSingular), turns.Sum(t => t.FirstPersonPlural),
                pauses.Length > 0 ? Math.Round(pauses.Sum(t => t.QuietSeconds) / pauses.Sum(t => t.AudioSeconds), 3) : null,
                Math.Round(turns.Average(t => t.OpeningScore), 2), turns.TakeLast(100)
                    .Select(t => repeats?.GetValueOrDefault(t.TurnId) is { } repeat ? t with { Repeat = SlowerRepeat.Compare(state, repeat) } : t).ToArray());
            // ADR 0071 §2b: a session-level comparison only when every timed turn resolves to the same single context.
            var contexts = timed.Select(t => t.PaceContext).Distinct().ToArray();
            if (timed.Length == 0 || contexts.Length != 1 || contexts[0] is not { } context) return session;
            var guide = PaceTargets.Guides[context];
            return session with { PaceContext = context, PaceGuideVersion = PaceTargets.Version,
                PaceLabel = PaceTargets.Compare(session.WordsPerMinute, guide.MinimumWordsPerMinute, guide.MaximumWordsPerMinute),
                QuietLabel = PaceTargets.CompareQuiet(session.PauseRatio, guide.MinimumQuietShare, guide.MaximumQuietShare) };
        }).ToArray();
    }
    // Stored timing that no longer validates is read as untimed (also used by the Forge VOICE skill map, ADR 0079).
    public static VoiceTurn ForRead(VoiceTurn turn)
    {
        try { ValidateTiming(turn.Timing, turn.SpeechSeconds); return turn; }
        catch (DomainException) { return turn with { Timing = null }; }
    }
}
