using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

public sealed record PaceGuide(string Context, int MinimumWordsPerMinute, int MaximumWordsPerMinute, double MinimumQuietShare,
    double MaximumQuietShare, string Note);

/// <summary>
/// ADR 0071: authored, practice-guide pace ranges by context (guidance, not a measured norm), chosen from what is being practised and
/// never inferred from the words. Comparisons are labels only (slower, within, faster), computed on read.
/// </summary>
public static class PaceTargets
{
    public const string Version = "pace-targets-v1";
    public const string Slower = "slower than the guide", Within = "within the guide", Faster = "faster than the guide";
    public const string Recruiter = "recruiter", Technical = "technical", SystemDesign = "system-design", Social = "social", Presentation = "presentation";

    public static IReadOnlyDictionary<string, PaceGuide> Guides { get; } = new Dictionary<string, PaceGuide>(StringComparer.Ordinal)
    {
        [Recruiter] = new(Recruiter, 140, 170, .10, .25, "Concise and conversational."),
        [Technical] = new(Technical, 120, 150, .15, .30, "Slower and structured; pause between steps."),
        [SystemDesign] = new(SystemDesign, 120, 150, .15, .30, "High level before detail; pause before going deeper."),
        [Social] = new(Social, 130, 170, .10, .30, "Natural, not rehearsed."),
        [Presentation] = new(Presentation, 110, 140, .20, .35, "Controlled pace with intentional pauses."),
    };

    // The exhaustive mapping. A null value means "no target" (warm-ups, the debrief); anything not listed also has no target.
    public static IReadOnlyDictionary<string, string?> Scenarios { get; } = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["scenario-recruiter"] = Recruiter, ["scenario-phone-screen"] = Recruiter,
        ["scenario-hiring-manager"] = Technical, ["scenario-engineering-manager"] = Technical, ["scenario-cv-deep-dive"] = Technical,
        ["scenario-code-review"] = Technical, ["scenario-production-incident"] = Technical, ["scenario-payments"] = Technical,
        ["scenario-panel"] = Technical, ["scenario-hostile-qa"] = Technical,
        ["scenario-senior-engineer"] = SystemDesign, ["scenario-staff-principal"] = SystemDesign,
        ["scenario-presentation"] = Presentation,
        ["scenario-rapid-communication"] = Social,   // ADR 0076
        ["scenario-technical-meeting"] = Technical, ["scenario-phone-call"] = Social,   // ADR 0084
        ["scenario-networking"] = Social, ["scenario-social"] = Social,
    };
    public static IReadOnlyDictionary<string, string?> Exercises { get; } = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["recruiter"] = Recruiter, ["phone-screen"] = Recruiter,
        ["explain-simply"] = Technical, ["story-30"] = Technical, ["story-60"] = Technical, ["cv-defence"] = Technical,
        ["hiring-manager"] = Technical, ["engineering-manager"] = Technical, ["technical-cv"] = Technical, ["behavioural"] = Technical,
        ["code-review"] = Technical, ["production-incident"] = Technical, ["payments"] = Technical,
        ["senior-engineer"] = SystemDesign, ["staff-principal"] = SystemDesign, ["architecture"] = SystemDesign,
        ["small-talk"] = Social,
        ["point-first"] = Presentation, ["workplace-update"] = Presentation,
        ["slow-warmup"] = null, ["slower-repeat"] = null, ["recovery"] = null, ["daily-review"] = null, ["interview-debrief"] = null,
    };
    public static IReadOnlyDictionary<TrainingMode, string> Modes { get; } = new Dictionary<TrainingMode, string>
    {
        [TrainingMode.RapidDrill] = Technical, [TrainingMode.ExplainSimply] = Technical, [TrainingMode.SpacedReview] = Technical,
        [TrainingMode.DeepDive] = Technical, [TrainingMode.FailureInjection] = Technical, [TrainingMode.ProductionIncident] = Technical,
        [TrainingMode.CodeReview] = Technical, [TrainingMode.RandomMixedInterview] = Technical, [TrainingMode.ArchitectureChallenge] = SystemDesign,
    };

    /// <summary>A drill's context; a Forge language drill has none, whatever its mode.</summary>
    public static string? ForDrill(TrainingDrill drill) => drill.Language is not null ? null : Modes.GetValueOrDefault(drill.Mode);

    /// <summary>A coaching record's context: its scenario, else its exercise. Private recorded-interview practice has none.</summary>
    public static string? ForCoaching(VoiceCoaching practice) =>
        practice.SourceRecordingId is not null || practice.InterviewRecordId is not null ? null
        : practice.ScenarioKey is { } scenario ? Scenarios.GetValueOrDefault(scenario)
        : Exercises.GetValueOrDefault(practice.ExerciseId);

    /// <summary>Each captured answer turn linked to a coaching record, with that record's context (ADR 0071 §2a).</summary>
    public static IReadOnlyDictionary<Guid, string> LinkedTurns(RuntimeState state)
    {
        var linked = new Dictionary<Guid, string>();
        foreach (var practice in state.VoiceCoachings.Values)
        {
            if (ForCoaching(practice) is not { } context) continue;
            if (practice.AnswerUtteranceId is Guid answer) linked.TryAdd(answer, context);
            foreach (var turn in practice.ScenarioAnswers ?? []) linked.TryAdd(turn, context);
        }
        return linked;
    }

    public static string? Compare(double? value, double minimum, double maximum) =>
        value is not double measured ? null : measured < minimum ? Slower : measured > maximum ? Faster : Within;
    // A higher quiet share means more pausing, so it reads as "slower" against the guide.
    public static string? CompareQuiet(double? value, double minimum, double maximum) => Compare(value, minimum, maximum) switch
    {
        Slower => "fewer pauses than the guide", Faster => "more pauses than the guide", Within => "pauses within the guide", _ => null
    };
}
