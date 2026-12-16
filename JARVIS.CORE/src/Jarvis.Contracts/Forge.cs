namespace Jarvis.Contracts;

public sealed record CreateForgeProgrammeRequest(Guid RequestId,
    string LocalStartDate = "2026-12-01", string LocalGraduationDate = "2027-08-18", string TimeZone = "Europe/London");
public sealed record PauseForgeProgrammeRequest(int ExpectedRevision, bool Paused);
// This is programme configuration, not another coaching or learning history.
public sealed record ForgeProgramme(Guid Id, string OwnerScope, int Revision, int ConfigurationVersion,
    DateOnly Start, DateOnly Graduation, string TimeZone, bool Paused,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt = null);
public sealed record ForgeProgrammeView(ForgeProgramme Programme, ForgeCalendarView Calendar);

public enum ForgeProgrammeStatus { NotStarted, Active, Graduated }

/// <summary>A programme phase in local calendar dates, both ends inclusive.</summary>
public sealed record ForgePhase(string Key, string Title, DateOnly Start, DateOnly End);

/// <summary>
/// Calendar position only. <see cref="CalendarProgress"/> is elapsed time between start and graduation
/// (0 on the first day, 1 on graduation day); it is never a measure of mastery.
/// </summary>
public sealed record ForgeCalendarView(
    ForgeProgrammeStatus Status,
    DateOnly LocalToday,
    DateOnly Start,
    DateOnly Graduation,
    int ProgrammeDays,
    int DayNumber,
    int DaysUntilStart,
    int DaysRemaining,
    decimal CalendarProgress,
    ForgePhase? Phase,
    ForgePhase? NextPhase);

/// <summary>Install the code-owned Forge division templates as Domain Registry drafts (never activates them).</summary>
public sealed record InstallForgeDivisionsRequest(bool IncludeOptional = false);
/// <summary>Status is "drafted", "existing" (left untouched) or "skipped-optional".</summary>
public sealed record ForgeDivisionDraft(string Key, string Code, string Status, bool Protected, bool Optional, DomainRiskClass? Risk);

/// <summary>One Forge "today" item. Labels never contain protected-division goal titles.</summary>
public sealed record ForgeBriefingItem(string Label, int Minutes, string Why);
/// <summary>
/// The Forge "today" block shared by the spoken briefing and the browser Today view (PF-09). <c>Scheduled</c> is true
/// only when a capacity-backed plan placed the items; otherwise they are suggestions and capacity is never assumed.
/// Offer (ADR 0081) is the no-practice short drill for today, present only from the offer time on an active day with no
/// recorded practice, and omitted from JSON otherwise.
/// </summary>
public sealed record ForgeBriefing(string Status, int Day, int Days, string? Phase, int? StartsInDays, bool Scheduled,
    IReadOnlyList<ForgeBriefingItem> Top, int DueReviews,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ForgeShortDrillOffer? Offer = null);

/// <summary>One division's evidence in the weekly summary: counts of existing canonical records only, no titles.</summary>
public sealed record ForgeWeekDivision(string Key, string Code, int Reviews, int TrainingAnswers, int CoachingAnswers, bool HasActiveGoal, bool Practised);
/// <summary>
/// J4 recorded activity for the owner. PracticeCoverage is a fraction of current focused divisions with classified
/// practice, not weighted evidence coverage or a skill score. Unclassified provenance makes that fraction unknown.
/// Minutes are not tracked yet, and planned minutes need capacity, so both are null rather than invented.
/// </summary>
public sealed record ForgeWeek(DateOnly From, DateOnly To, int Reviews, int TrainingAnswers, int CoachingAnswers,
    int FocusDivisions, int PractisedDivisions, decimal? PracticeCoverage, int? ActualMinutes, int? PlannedMinutes,
    IReadOnlyList<ForgeWeekDivision> Divisions, int UnclassifiedReviews = 0, int UnclassifiedTrainingAnswers = 0,
    int UnclassifiedCoachingAnswers = 0, DateTimeOffset? AsOf = null);

/// <summary>
/// ADR 0081: one short drill offered on a day with no recorded practice. Kind is "recall" or "rapid"; the label is fixed text,
/// never a goal title or private content.
/// </summary>
public sealed record ForgeShortDrillOffer(string Kind, string Label, int Minutes);

/// <summary>
/// PF-09 evening view: recorded practice and next local day's suggestions; no capacity-backed plan. Offer (ADR 0081) is present
/// only after the offer time on an active programme day with no recorded practice, and omitted from JSON otherwise.
/// </summary>
public sealed record ForgeEvening(ForgeWeek Today, ForgeBriefing Tomorrow, DateOnly? TomorrowDate = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ForgeShortDrillOffer? Offer = null);
