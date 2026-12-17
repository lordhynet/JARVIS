namespace Jarvis.Contracts;

public sealed record SpeechTiming(double AudioSeconds, double QuietSeconds, string Method);
public sealed record SpeechDeliveryTurn(Guid TurnId, Guid SessionId, DateTimeOffset At, int Words, double? Seconds,
    double? WordsPerMinute, int Fillers, int FirstPersonSingular, int FirstPersonPlural, double? PersonalPronounShare,
    double? PauseRatio, int OpeningScore, string TimingSource,
    // ADR 0071: practice-guide comparison labels (slower, within, faster), additive and null when there is no target.
    string? PaceContext = null, string? PaceLabel = null, string? QuietLabel = null, string? PaceGuideVersion = null,
    // ADR 0085: set only on the answer to the slower-repeat exercise.
    RepeatPace? Repeat = null);
/// <summary>ADR 0085: a slower-repeat answer's pace against the practice answer before it. Numbers and authored text only.</summary>
public sealed record RepeatPace(string Label, string Summary, double? OriginalWordsPerMinute, double? RepeatWordsPerMinute,
    double? SlowerByPercent, string? OriginalTitle, Guid? OriginalTurnId, string Version);
public sealed record SpeechDeliverySession(Guid SessionId, DateTimeOffset LastAt, int Turns, int Words, int TimedTurns,
    double? WordsPerMinute, int Fillers, int FirstPersonSingular, int FirstPersonPlural, double? PauseRatio,
    double OpeningScore, IReadOnlyList<SpeechDeliveryTurn> Trend,
    // ADR 0071: a session-level comparison only when every timed turn shares one context.
    string? PaceContext = null, string? PaceLabel = null, string? QuietLabel = null, string? PaceGuideVersion = null);
