using System.Globalization;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

/// <summary>
/// ADR 0085: compares a spoken slower-repeat answer with the practice answer given just before it, from captured speech durations.
/// Computed on read; never a grade. When the latest answer can't be used it says why, and never falls back to an older one.
/// </summary>
public static class SlowerRepeat
{
    public const string Exercise = "slower-repeat", WarmUp = "slow-warmup", Version = "slower-repeat-v1";
    public const string NotSlower = "not slower", ALittle = "a little slower", AboutTwenty = "about 20% slower",
        MoreThanAsked = "more than 25% slower", NotCompared = "not compared";
    public const int MinimumWords = 20;
    public const double MinimumSeconds = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    /// <summary>Each captured slower-repeat answer turn, with its coaching record.</summary>
    public static IReadOnlyDictionary<Guid, VoiceCoaching> Answers(RuntimeState state)
    {
        var answers = new Dictionary<Guid, VoiceCoaching>();
        foreach (var record in state.VoiceCoachings.Values)
            if (IsRepeat(record) && record.AnswerUtteranceId is Guid turn) answers.TryAdd(turn, record);
        return answers;
    }

    private static bool IsRepeat(VoiceCoaching record) => record.ExerciseId == Exercise && record.ScenarioKey is null &&
        !Recordings.RecordedPracticePrivacy.PrivatePractice(record);

    /// <summary>Null when the record is not an answered, undeleted slower repeat.</summary>
    public static RepeatPace? Compare(RuntimeState state, VoiceCoaching record)
    {
        if (!IsRepeat(record) || record.AttemptId is not Guid repeatId || record.AnswerUtteranceId is not Guid repeatTurn ||
            state.RetiredSessions.Contains(record.SessionId) || Recordings.RecordedPracticePrivacy.PrivateSession(state, record.SessionId) ||
            !state.CoachingAttempts.TryGetValue(repeatId, out var repeated) || repeated.DeletedAt is not null) return null;
        var (repeat, repeatProblem) = Measured(state, record.SessionId, repeated, repeatTurn, "the repeat");
        if (repeat is null) return Unavailable(repeatProblem!);

        var original = state.CoachingAttempts.Values
            .Where(a => a.SessionId == record.SessionId && a.ExerciseId is not (Exercise or WarmUp) && a.CreatedAt <= record.CreatedAt)
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).FirstOrDefault();
        var technical = state.TrainingAttempts.Values
            .Where(a => a.SessionId == record.SessionId && !a.Skipped && a.SubmittedAt <= record.CreatedAt)
            .Select(a => (DateTimeOffset?)a.SubmittedAt).Max();
        var technicalIsLatest = technical is not null && (original is null || technical > original.CreatedAt);
        var latest = technicalIsLatest ? technical : original?.CreatedAt;
        if (latest is null || latest < record.CreatedAt - Window) return Unavailable("there is no practice answer from the 30 minutes before it");
        if (technicalIsLatest) return Unavailable("the answer before it was a technical one, which has no linked pace");
        if (original!.DeletedAt is not null) return Unavailable("the answer before it was deleted");

        var (first, firstProblem) = Measured(state, record.SessionId, original, TurnOf(state, original), "the answer before it");
        if (first is null) return Unavailable(firstProblem!);
        if (repeat.Words * 2 < first.Words || repeat.Words > first.Words * 2)
            return Unavailable("the two answers are too different in length to be the same explanation");

        static double Pace(SpeechDeliveryTurn turn) => turn.Words * 60d / turn.Seconds!.Value;
        var slower = Math.Round((1 - Pace(repeat) / Pace(first)) * 100, 1, MidpointRounding.AwayFromZero);
        var title = CoachingCatalog.Get(original.ExerciseId).Title;
        var change = slower > 0 ? $"{Number(slower)}% slower" : slower < 0 ? $"{Number(-slower)}% faster" : "the same pace";
        return new(Label(slower),
            $"{Number(first.WordsPerMinute!.Value)} words a minute in '{title}', then {Number(repeat.WordsPerMinute!.Value)} in the repeat: {change}.",
            first.WordsPerMinute, repeat.WordsPerMinute, slower, title, first.TurnId, Version);
    }

    public static string Label(double slowerByPercent) => slowerByPercent switch
    {
        < 5 => NotSlower, < 15 => ALittle, <= 25 => AboutTwenty, _ => MoreThanAsked
    };

    private static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
    private static RepeatPace Unavailable(string reason) => new(NotCompared, $"Not compared: {reason}.", null, null, null, null, null, Version);

    // The captured turn paired with an attempt: by position for a scenario, else the record's own answer (ADR 0079 §4).
    private static Guid? TurnOf(RuntimeState state, CoachingAttempt attempt)
    {
        foreach (var record in state.VoiceCoachings.Values.Where(r => r.SessionId == attempt.SessionId))
        {
            if (record.ScenarioKey is null)
            {
                if (record.AttemptId == attempt.Id) return record.AnswerUtteranceId;
                continue;
            }
            var index = (record.ScenarioAttempts ?? []).ToList().IndexOf(attempt.Id);
            if (index >= 0 && index < (record.ScenarioAnswers?.Count ?? 0)) return record.ScenarioAnswers![index];
        }
        return null;
    }

    private static (SpeechDeliveryTurn? Turn, string? Problem) Measured(RuntimeState state, Guid session, CoachingAttempt attempt, Guid? turnId, string which)
    {
        if (attempt.Answers.Count != 1) return (null, $"{which} was corrected, so its timing no longer matches its words");
        if (turnId is not Guid id || !state.VoiceTurns.TryGetValue(id, out var turn) || turn.SessionId != session || turn.Role != ChatRoles.User ||
            turn.Restricted || turn.Text != attempt.Answers[0].Text) return (null, $"{which} is not linked to captured speech");
        var measured = SpeechDelivery.Measure(SpeechDelivery.ForRead(turn));
        if (measured.Seconds is not > 0 || measured.WordsPerMinute is null) return (null, $"{which} has no measured duration");
        if (measured.Words < MinimumWords || measured.Seconds < MinimumSeconds) return (null, $"{which} is too short for a steady pace");
        return (measured, null);
    }
}
