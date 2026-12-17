using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using static Jarvis.Contracts.JobApplicationLimits;

namespace Jarvis.Orchestrator.Career;

/// <summary>
/// ADR 0057 §2: the owner's job applications, under a career goal (an existing <see cref="PersonalGoal"/> with the career-plan workflow).
/// Every change runs in one core transaction: the goal check, the revision check and the write. Deleted applications are never listed or
/// changed; their ids and request ids stay taken.
/// </summary>
public sealed class JobApplicationService(ICoreTransaction transaction, TimeProvider clock)
{
    public const string CareerWorkflow = "career-plan";
    /// <summary>ADR 0057 §2: the notification text is generic; the company, role and contact never reach a notice or a lock screen.</summary>
    public const string FollowUpTitle = "A job application follow-up is due";
    private const string Owner = JobApplications.OwnerScope;

    public Task<IReadOnlyList<JobApplication>> ListAsync(Guid? goalId, CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<JobApplication>>(async w =>
        (await w.ListJobApplicationsAsync(Owner)).Where(a => a.DeletedAt is null && (goalId is null || a.GoalId == goalId)).ToArray(), ct);

    public Task<JobApplication> GetAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w => Live(await w.ReadJobApplicationAsync(Owner, id)), ct);

    /// <summary>Creates an application. A replay of the same request returns it (if it still exists); the request id can't be reused.</summary>
    public Task<JobApplication> CreateAsync(CreateJobApplicationRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        if (await w.ReadJobApplicationByRequestAsync(Owner, request.RequestId) is { } previous)
        {
            // JAPP-1: the replay returns the application only while it still holds exactly what was asked; a request id reused for anything
            // else, or replayed after the application was edited, is a 409.
            var live = Live(previous);
            Guard.Require(Matches(live, request), 409, "That request was used for a different application, or the application has changed since.");
            return live;
        }
        RequireCareerGoal(w.Runtime, request.GoalId);
        Guard.Require(request.Status is Interested or Applied, 400, "A new application starts as interested or applied.");
        var now = clock.GetUtcNow();
        var created = JobApplications.Create(Guid.NewGuid(), request.RequestId, request.GoalId, request.Company?.Trim() ?? "", request.Role?.Trim() ?? "", request.Status, now) with
        {
            Link = Blank(request.Link), AppliedOn = request.AppliedOn ?? (request.Status == Applied ? DateOnly.FromDateTime(now.UtcDateTime) : null),
            NextFollowUp = request.NextFollowUp, Contact = Blank(request.Contact), Notes = Blank(request.Notes), InterviewRecordIds = Ids(request.InterviewRecordIds),
        };
        JobApplications.Validate(created);
        await w.SaveJobApplicationAsync(created);
        return created;
    }, ct);

    // The stored application still holds exactly what this create request asked for, after the same normalising as a create.
    private static bool Matches(JobApplication a, CreateJobApplicationRequest r) =>
        a.Revision == 1 && a.GoalId == r.GoalId && a.History[0].Status == r.Status && a.Company == (r.Company?.Trim() ?? "") && a.Role == (r.Role?.Trim() ?? "") &&
        a.Link == Blank(r.Link) && a.NextFollowUp == r.NextFollowUp && a.Contact == Blank(r.Contact) && a.Notes == Blank(r.Notes) &&
        (r.AppliedOn is null || a.AppliedOn == r.AppliedOn) && (Ids(r.InterviewRecordIds) ?? []).SequenceEqual(a.InterviewRecordIds ?? []);

    /// <summary>Edits the details (not the status) at the expected revision.</summary>
    public Task<JobApplication> UpdateAsync(Guid id, UpdateJobApplicationRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var current = Current(await w.ReadJobApplicationAsync(Owner, id), request.ExpectedRevision);
        var updated = current with
        {
            Company = request.Company?.Trim() ?? "", Role = request.Role?.Trim() ?? "", Link = Blank(request.Link), AppliedOn = request.AppliedOn,
            NextFollowUp = request.NextFollowUp, Contact = Blank(request.Contact), Notes = Blank(request.Notes), InterviewRecordIds = Ids(request.InterviewRecordIds),
            UpdatedAt = clock.GetUtcNow(), Revision = current.Revision + 1,
        };
        JobApplications.Validate(updated);
        await w.SaveJobApplicationAsync(updated);
        if (updated.NextFollowUp != current.NextFollowUp) RetireNotice(w.Runtime, current, updated.UpdatedAt);
        return updated;
    }, ct);

    /// <summary>Moves the status at the expected revision; the move is recorded with its time, and an invalid move is a 409.</summary>
    public Task<JobApplication> MoveAsync(Guid id, MoveJobApplicationRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var current = Current(await w.ReadJobApplicationAsync(Owner, id), request.ExpectedRevision);
        var moved = JobApplications.Move(current, request.Status ?? "", clock.GetUtcNow());
        await w.SaveJobApplicationAsync(moved);
        if (moved.Status is Rejected or Withdrawn) RetireNotice(w.Runtime, current, moved.UpdatedAt);           // a closed application needs no follow-up
        return moved;
    }, ct);

    /// <summary>
    /// ADR 0090 §1: sets or clears the next interview date at the expected revision. A new date is from today to a year ahead in the owner's
    /// time zone, and only for an open application; clearing is always allowed. A date that has passed stays until it is changed.
    /// </summary>
    public Task<JobApplication> SetInterviewDateAsync(Guid id, SetInterviewDateRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var current = Current(await w.ReadJobApplicationAsync(Owner, id), request.ExpectedRevision);
        var now = clock.GetUtcNow();
        if (request.InterviewOn is { } date)
        {
            Guard.Require(current.Status is not (Rejected or Withdrawn), 409, "That application is closed, so it can't have an interview date.");
            var today = LocalDate(now, w.Runtime.AgentControls.TimeZone);
            Guard.Require(date >= today && date <= today.AddDays(InterviewDaysAhead), 400, $"The interview date must be from today to {InterviewDaysAhead} days ahead.");
        }
        var updated = current with { InterviewOn = request.InterviewOn, UpdatedAt = now, Revision = current.Revision + 1 };
        await w.SaveJobApplicationAsync(updated);
        return updated;
    }, ct);

    /// <summary>Soft-deletes at the expected revision. Deleting an already deleted application is a no-op.</summary>
    public Task<bool> DeleteAsync(Guid id, int expectedRevision, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var found = await w.ReadJobApplicationAsync(Owner, id);
        Guard.Require(found is not null, 404, "There's no application with that id.");
        if (found!.DeletedAt is not null) return true;
        var current = Current(found, expectedRevision);
        var at = clock.GetUtcNow();                                                                              // JAPP-L1: one instant
        await w.SaveJobApplicationAsync(current with { DeletedAt = at, UpdatedAt = at, Revision = current.Revision + 1 });
        RetireNotice(w.Runtime, current, at);
        CareerMaterial.Retire(w.Runtime, current.Id, at);   // ADR 0077 R3: its drafts are purged with it
        return true;
    }, ct);

    /// <summary>
    /// ADR 0057 §2: open applications (not rejected or withdrawn) whose follow-up date is today or earlier, by date, oldest first. The date
    /// is compared in the given time zone.
    /// </summary>
    public Task<IReadOnlyList<JobApplicationFollowUp>> FollowUpsAsync(string timeZone, CancellationToken ct) =>
        transaction.ExecuteAsync<IReadOnlyList<JobApplicationFollowUp>>(async w => Due(await w.ListJobApplicationsAsync(Owner), timeZone), ct);

    /// <summary>ADR 0077 slice 1: the same list in the owner's own time zone (the one the follow-up notices use), for the briefings.</summary>
    public Task<IReadOnlyList<JobApplicationFollowUp>> OwnerFollowUpsAsync(CancellationToken ct) =>
        transaction.ExecuteAsync<IReadOnlyList<JobApplicationFollowUp>>(async w => Due(await w.ListJobApplicationsAsync(Owner), w.Runtime.AgentControls.TimeZone), ct);

    /// <summary>ADR 0090 §2: the nearest interview and the stories to strengthen, from one read of the applications and the Story Bank.</summary>
    public Task<InterviewPreparationView> InterviewPreparationAsync(CancellationToken ct) => transaction.ExecuteAsync(async w =>
        InterviewPreparation.Build(await w.ListJobApplicationsAsync(Owner), w.Runtime, LocalDate(clock.GetUtcNow(), w.Runtime.AgentControls.TimeZone)), ct);

    /// <summary>ADR 0090 §4: the spoken counts. Follow-ups and the interview come from one list, in the owner's time zone.</summary>
    public Task<JobApplicationBriefing> SpokenBriefingAsync(CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var applications = await w.ListJobApplicationsAsync(Owner); var zone = w.Runtime.AgentControls.TimeZone;
        var view = InterviewPreparation.Build(applications, w.Runtime, LocalDate(clock.GetUtcNow(), zone));
        return new JobApplicationBriefing(Due(applications, zone).Length, view.Interview is null ? null :
            new(view.Interview.DaysLeft, w.Runtime.Stories.Count == 0 ? null : view.Stories.Count + view.MoreStories));
    }, ct);

    private JobApplicationFollowUp[] Due(IEnumerable<JobApplication> applications, string timeZone)
    {
        var today = LocalDate(clock.GetUtcNow(), timeZone);
        return applications.Where(a => a.DeletedAt is null && a.Status is not (Rejected or Withdrawn) && a.NextFollowUp is { } due && due <= today)
            .OrderBy(a => a.NextFollowUp).ThenBy(a => a.Company, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Id)
            .Select(a => new JobApplicationFollowUp(a, today.DayNumber - a.NextFollowUp!.Value.DayNumber)).ToArray();
    }

    /// <summary>
    /// ADR 0057 §2: raises one generic notice for each open application whose follow-up date has come (in the owner's time zone), through
    /// the existing notification inbox, so push delivery keeps its own pause and quiet-hour rules. One notice per application and date
    /// (a stable id), lasting a day; deleting, closing or re-dating the application retires it. Returns how many were added.
    /// </summary>
    public Task<int> RaiseDueNoticesAsync(CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var state = w.Runtime; var now = clock.GetUtcNow();
        var today = LocalDate(now, state.AgentControls.TimeZone);
        var added = 0;
        foreach (var application in (await w.ListJobApplicationsAsync(Owner)).Where(a => a.DeletedAt is null && a.Status is not (Rejected or Withdrawn) &&
                     a.NextFollowUp is { } due && due <= today))
        {
            var id = NoticeId(application);
            // JFUP-L1: a notice retired earlier (the application was re-dated away and back, say) is raised again rather than staying suppressed.
            if (state.AgentOutbox.TryGetValue(id, out var existing) && existing.ExpiresAt > now) continue;
            state.AgentOutbox[id] = new AgentNotification(id, Guid.Empty, FollowUpTitle, now, now, now.AddDays(1), Category: NotificationCategories.Agent);
            added++;
        }
        return added;
    }, ct);

    private static DateOnly LocalDate(DateTimeOffset at, string timeZone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, Training.TrainingProjection.Zone(timeZone)).DateTime);

    private static Guid NoticeId(JobApplication application) =>
        Workflows.AgentRuntime.StableId($"career-follow-up-v1:{application.Id:N}:{application.NextFollowUp:yyyy-MM-dd}");

    private static void RetireNotice(RuntimeState state, JobApplication application, DateTimeOffset at)
    {
        if (application.NextFollowUp is not null && state.AgentOutbox.TryGetValue(NoticeId(application), out var notice) && notice.ExpiresAt > at)
            state.AgentOutbox[notice.Id] = notice with { ExpiresAt = at };
    }

    private static void RequireCareerGoal(RuntimeState state, Guid goalId) =>
        Guard.Require(state.Goals.TryGetValue(goalId, out var goal) && goal.Workflow == CareerWorkflow, 400, "Choose one of your career goals.");

    private static JobApplication Live(JobApplication? application)
    {
        Guard.Require(application is { DeletedAt: null }, 404, "There's no application with that id.");
        return application!;
    }

    private static JobApplication Current(JobApplication? application, int expectedRevision)
    {
        var live = Live(application);
        Guard.Require(live.Revision == expectedRevision, 409, "The application changed. Reload it and try again.");
        return live;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static IReadOnlyList<Guid>? Ids(IReadOnlyList<Guid>? ids) => ids is null || ids.Count == 0 ? null : ids.Distinct().ToArray();
}
