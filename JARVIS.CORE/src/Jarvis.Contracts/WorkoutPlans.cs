using System.Text.Json.Serialization;

namespace Jarvis.Contracts;

/// <summary>
/// ADR 0091 §2: an activity the owner does. <c>WeeklyTarget</c> is how many of it the owner wants a week. An activity that needs a
/// partner or booking (tennis) is placed only in a free slot the owner gives; JARVIS never books anything.
/// </summary>
public sealed record WorkoutActivity(string Name, int Minutes, string Intensity, int WeeklyTarget, bool NeedsArrangement = false);

/// <summary>A home exercise and its set size. <c>Unit</c> is reps or seconds. With progression on, <c>Step</c> is added each week, up to <c>Cap</c>.</summary>
public sealed record CalisthenicsExercise(string Name, int Sets, int Amount, string Unit, int Step = 0, int Cap = 0);

/// <summary>A free slot the owner says a court (or partner) has, for example "East Ham court is free Thursday 2pm".</summary>
public sealed record ArrangedSlot(string Activity, DateTime LocalStart);

/// <summary>
/// ADR 0091 §2–3a: the owner's rules for training. Times of day are local to <c>TimeZone</c>. Owner answers of 18 December 2026 are the
/// defaults: wake at 6am with at least 6 hours' sleep, two hard 70-minute gym sessions a day at least 4 hours apart, tennis once a week,
/// one rest day, and three short calisthenics sets a day with progression on.
/// </summary>
public sealed record WorkoutPreferences(
    string TimeZone,
    IReadOnlyList<WorkoutActivity> Activities,
    int SessionsPerDay,
    TimeOnly WakeAt,
    int MinSleepMinutes,
    int MinGapMinutes,
    int RestDaysPerWeek,
    int TravelToWorkMinutes,
    int TravelToGymMinutes,
    int ShiftBufferMinutes,
    IReadOnlyList<CalisthenicsExercise> Calisthenics,
    int MaxSetsPerDay,
    int MinSetGapMinutes,
    int SetMinutes,
    bool Progression,
    DateOnly ProgressionFrom,
    IReadOnlyList<ArrangedSlot> ArrangedSlots,
    // ADR 0091 §4: reminders through the notice outbox, sent only once the owner has saved their preferences.
    bool Reminders = true);

public static class WorkoutLimits
{
    public const int Activities = 10, Name = 40, Exercises = 10, ArrangedSlots = 14, PlanDays = 14;
    public static readonly IReadOnlyList<string> Intensities = ["easy", "moderate", "hard"];
    public static readonly IReadOnlyList<string> Units = ["reps", "seconds"];
}

/// <summary>What the owner said about a session: it was done (kept by every replan) or skipped.</summary>
public sealed record WorkoutRecord(string Activity, DateTimeOffset StartsAt, int Minutes, string Intensity, string State);

/// <summary>
/// One entry in a planned day. <c>Kind</c> is "session" (a main activity), "calisthenics" or "shift". <c>Status</c> is "planned" or
/// "done". <c>Reason</c> is the one plain sentence of why it is there. Shifts carry no place: the plan never repeats it.
/// </summary>
public sealed record WorkoutItem(string Kind, string Activity, DateTime LocalStart, int Minutes, string Intensity, DateTimeOffset StartsAt,
    string Status, string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null);

/// <summary>
/// A waking day: from <c>Wake</c> to <c>Bedtime</c>, which can be after midnight. <c>Note</c> says why a day is light (rest, a quick
/// return between shifts, or the owner said they're tired).
/// </summary>
public sealed record WorkoutDay(DateOnly Date, DateTime Wake, DateTime Bedtime, bool Rest, string? Note, IReadOnlyList<WorkoutItem> Items);

public sealed record WorkoutPlan(string TimeZone, DateTimeOffset MadeAt, IReadOnlyList<WorkoutDay> Days);

/// <summary>The owner's stored training preferences. One per owner; every change names the revision it was made from.</summary>
public sealed record StoredWorkoutPreferences(string OwnerScope, WorkoutPreferences Preferences, int Revision, DateTimeOffset UpdatedAt);

/// <summary>The preferences as the page sees them. Revision 0 means nothing is stored yet and these are the owner's answered defaults.</summary>
public sealed record WorkoutPreferencesView(WorkoutPreferences Preferences, int Revision, DateTimeOffset? UpdatedAt);

public sealed record SaveWorkoutPreferencesRequest(int ExpectedRevision, WorkoutPreferences Preferences);

/// <summary>
/// ADR 0091 §3: what the owner said about training. <c>Kind</c> is "done" or "skipped" (a session, with its activity and local start) or
/// "tired" (a whole day, which drops that day's hard sessions). Entries are owner facts the planner reads; the row goes 14 days after its
/// date. After the owner removes one, only the ids and date stay until then, so a late repeat of the request can't bring it back.
/// </summary>
public sealed record WorkoutEntry(string OwnerScope, Guid Id, Guid RequestId, string Kind, DateOnly Date, string Activity,
    DateTimeOffset? StartsAt, int Minutes, string Intensity, DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null);

public static class WorkoutEntryLimits
{
    public const int Entries = 200, KeptDays = 14;
    public static readonly IReadOnlyList<string> Kinds = ["done", "skipped", "tired"];
}

/// <summary>
/// "I'm going to the gym now", "I skipped tennis", "I'm tired today". A session names its activity (or "calisthenics") and its local start
/// (now when omitted); a tired day names its date (today when omitted). Idempotent by request id.
/// </summary>
public sealed record RecordWorkoutRequest(Guid RequestId, string Kind, string? Activity = null, DateTime? LocalStart = null, DateOnly? Date = null);
