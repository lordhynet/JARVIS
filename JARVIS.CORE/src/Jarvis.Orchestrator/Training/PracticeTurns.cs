namespace Jarvis.Orchestrator.Training;

/// <summary>The fixed refusals for things a practice turn (PF-04) never takes part in.</summary>
public static class PracticeTurns
{
    public const string Code = "practice_turn";
    public const string NotAssessed = "A practice turn isn't assessed. It records that you practised, with no score.";
    public const string NotCorrected = "A practice turn is the captured answer and can't be edited.";
    public const string NotOrdinary = "That answer belongs to language practice and can't be used here.";
}
