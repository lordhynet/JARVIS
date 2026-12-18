namespace Jarvis.Contracts;

// ADR 0057 §2: a job application under a career goal (an existing PersonalGoal with workflow "career"). Owner data. The link is stored,
// never fetched; no email or phone is stored. Each status move is recorded with its date. Revision advances on each change; DeletedAt
// marks a soft delete. Nothing exposes these until the routes slice lands.
public sealed record JobApplication(string OwnerScope, Guid Id, Guid RequestId, Guid GoalId, string Company, string Role,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Link,
    string Status, IReadOnlyList<JobApplicationStatusChange> History,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateOnly? AppliedOn,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateOnly? NextFollowUp,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Contact,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Notes,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? InterviewRecordIds,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null,
    // ADR 0090: the next interview. Changed only by its own route, so an ordinary edit keeps it.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateOnly? InterviewOn = null);

/// <summary>One recorded status: the status the application moved to and when.</summary>
public sealed record JobApplicationStatusChange(string Status, DateTimeOffset At);

public static class JobApplicationLimits
{
    public const int InterviewDaysAhead = 365;
    public const int Applications = 1_000, Company = 120, Role = 120, Link = 500, Contact = 120, Notes = 2_000, Interviews = 20, History = 40;
    public const string Interested = "interested", Applied = "applied", Screening = "screening", Interviewing = "interviewing", Offer = "offer",
        Rejected = "rejected", Withdrawn = "withdrawn";
    /// <summary>The pipeline, in order. An application moves forward along it, or to rejected or withdrawn.</summary>
    public static readonly IReadOnlyList<string> Pipeline = [Interested, Applied, Screening, Interviewing, Offer];
    public static readonly IReadOnlyList<string> Statuses = [Interested, Applied, Screening, Interviewing, Offer, Rejected, Withdrawn];
}

// ADR 0057 §2 routes. A create is idempotent by request id; edits, moves and deletes name the revision they change.
public sealed record CreateJobApplicationRequest(Guid RequestId, Guid GoalId, string Company, string Role, string? Link = null,
    string Status = JobApplicationLimits.Interested, DateOnly? AppliedOn = null, DateOnly? NextFollowUp = null, string? Contact = null,
    string? Notes = null, IReadOnlyList<Guid>? InterviewRecordIds = null);
public sealed record UpdateJobApplicationRequest(int ExpectedRevision, string Company, string Role, string? Link = null, DateOnly? AppliedOn = null,
    DateOnly? NextFollowUp = null, string? Contact = null, string? Notes = null, IReadOnlyList<Guid>? InterviewRecordIds = null);
public sealed record MoveJobApplicationRequest(int ExpectedRevision, string Status);
/// <summary>ADR 0090: sets the next interview date, or clears it when the date is null.</summary>
public sealed record SetInterviewDateRequest(int ExpectedRevision, DateOnly? InterviewOn);
/// <summary>A due follow-up: the application, and how many days the follow-up date has passed (0 is today).</summary>
public sealed record JobApplicationFollowUp(JobApplication Application, int DaysOverdue);

/// <summary>ADR 0090: the nearest interview in the window. <c>DaysLeft</c> is 0 today, in the owner's time zone.</summary>
public sealed record UpcomingInterview(Guid ApplicationId, string Company, string Role, DateOnly InterviewOn, int DaysLeft);
/// <summary>ADR 0090: a story whose readiness checklist isn't complete, with the checklist's first follow-up question.</summary>
public sealed record StoryToStrengthen(Guid StoryId, string Title, int Score, string Level, string? FollowUp);
/// <summary>ADR 0090 §2: what to prepare before the nearest interview. With no interview in the window it lists no stories.</summary>
public sealed record InterviewPreparationView(int WindowDays, UpcomingInterview? Interview, int MoreInterviews,
    IReadOnlyList<StoryToStrengthen> Stories, int MoreStories, string Message, string ScoreMeaning);
/// <summary>
/// ADR 0090 §4: the spoken part, with no company, role or title. <c>StoriesToStrengthen</c> is left out when the Story Bank is empty, so an
/// empty bank is never heard as "nothing to strengthen".
/// </summary>
public sealed record InterviewBriefing(int DaysLeft,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? StoriesToStrengthen);
/// <summary>What the spoken briefing says about job applications, from one read of them.</summary>
public sealed record JobApplicationBriefing(int FollowUpsDue, InterviewBriefing? Interview);
