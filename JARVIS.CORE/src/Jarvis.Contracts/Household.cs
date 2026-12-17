using System.Text.Json.Serialization;

namespace Jarvis.Contracts;

/// <summary>
/// ADR 0086: a short checklist the owner writes, such as "Sunday reset". It only holds words, days and ticks: it has no link to a device,
/// a timer or a workflow. Ticks are for one local date, in the routine's own time zone; there is no history. After deletion the ids and
/// times remain until full erasure, so a late repeat of the request that created it can't bring it back, however many were deleted since.
/// </summary>
public sealed record HouseholdRoutine(string OwnerScope, Guid Id, Guid RequestId, string Title, IReadOnlyList<string> Steps,
    IReadOnlyList<DayOfWeek> Days, TimeOnly Time, string TimeZone, bool Reminder, bool Enabled, bool VoiceAllowed,
    DateOnly? TickedOn, IReadOnlyList<int> Ticks, DateOnly? RemindedOn, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null);

public static class HouseholdLimits
{
    public const int Routines = 20, Title = 80, Steps = 12, Step = 120;
}

/// <summary>What the owner writes. The reminder and voice reading are off unless they are turned on.</summary>
public sealed record HouseholdRoutineInput(string Title, IReadOnlyList<string> Steps, IReadOnlyList<DayOfWeek> Days, TimeOnly Time,
    string TimeZone, bool Reminder = false, bool Enabled = true, bool VoiceAllowed = false);

// A create is idempotent by request id; edits, ticks and deletes name the revision they change.
public sealed record CreateHouseholdRoutineRequest(Guid RequestId, HouseholdRoutineInput Routine);
public sealed record UpdateHouseholdRoutineRequest(int ExpectedRevision, HouseholdRoutineInput Routine);
/// <summary>Ticks or unticks one step (from 1). <paramref name="Date"/> is the date the owner was looking at; another date is refused.</summary>
public sealed record TickHouseholdStepRequest(int ExpectedRevision, int Step, bool Done, DateOnly Date);

/// <summary>
/// ADR 0086 §6: what voice may read, only from routines the owner allows. The list has no step text. <c>LeftOut</c> is how many come after
/// this page, and <c>ContinueAfter</c> is the id to pass to get them.
/// </summary>
public sealed record VoiceRoutineList(IReadOnlyList<VoiceRoutineSummary> Routines, int Total, int LeftOut, Guid? ContinueAfter);
public sealed record VoiceRoutineSummary(Guid Id, string Title, string Time, int StepsDone, int Steps);
public sealed record VoiceRoutineSteps(Guid Id, string Title, IReadOnlyList<VoiceRoutineStep> Steps, int Total, int? NextStep);
public sealed record VoiceRoutineStep(int Number, string Text, bool Done);

/// <summary>A routine as it stands today: the local date, whether it is due on this weekday, and the steps ticked today (from 1).</summary>
public sealed record HouseholdRoutineView(Guid Id, string Title, IReadOnlyList<string> Steps, IReadOnlyList<DayOfWeek> Days, TimeOnly Time,
    string TimeZone, bool Reminder, bool Enabled, bool VoiceAllowed, DateOnly Today, bool DueToday, IReadOnlyList<int> TickedToday,
    bool DoneToday, int Revision, DateTimeOffset UpdatedAt);
