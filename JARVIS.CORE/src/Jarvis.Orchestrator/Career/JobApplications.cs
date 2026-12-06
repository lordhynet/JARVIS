using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using static Jarvis.Contracts.JobApplicationLimits;

namespace Jarvis.Orchestrator.Career;

/// <summary>
/// ADR 0057 §2: validation and the status rules for job applications. Pure; storage is in the core transaction. An application moves
/// forward along the pipeline (interested, applied, screening, interviewing, offer), or to rejected or withdrawn from any open status;
/// rejected and withdrawn are final. Each move is recorded with its time.
/// </summary>
public static partial class JobApplications
{
    public const string OwnerScope = "owner";

    // "No email or phone stored": a contact is a name, so anything shaped like an address or a number is refused.
    [GeneratedRegex(@"@|(?:\d[\s().+-]*){6,}")] private static partial Regex ContactDetail();

    public static void Validate(JobApplication application)
    {
        Guard.Require(application.Id != Guid.Empty && application.RequestId != Guid.Empty && application.GoalId != Guid.Empty, 400,
            "An application needs an id, a request id and a career goal.");
        Guard.Require(!string.IsNullOrWhiteSpace(application.Company) && application.Company.Length <= Company, 400, $"The company is 1 to {Company} characters.");
        Guard.Require(!string.IsNullOrWhiteSpace(application.Role) && application.Role.Length <= Role, 400, $"The role is 1 to {Role} characters.");
        Guard.Require(application.Link is null || application.Link.Length <= Link && Uri.TryCreate(application.Link, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0, 400, $"The link must be an https address of at most {Link} characters.");
        Guard.Require(application.Contact is null || application.Contact.Length <= Contact && !ContactDetail().IsMatch(application.Contact), 400,
            $"The contact is a name of at most {Contact} characters, with no email address or phone number.");
        Guard.Require(application.Notes is null || application.Notes.Length <= Notes, 400, $"The notes are at most {Notes:N0} characters.");
        Guard.Require(Statuses.Contains(application.Status), 400, "That isn't a known application status.");
        Guard.Require(application.History is { Count: >= 1 and <= History } && application.History[^1].Status == application.Status, 400,
            "The status history must end with the current status.");
        Guard.Require((application.InterviewRecordIds?.Count ?? 0) <= JobApplicationLimits.Interviews && (application.InterviewRecordIds?.All(x => x != Guid.Empty) ?? true), 400,
            $"An application links at most {JobApplicationLimits.Interviews} interviews.");
    }

    /// <summary>A new application starts with one recorded status, usually interested or applied.</summary>
    public static JobApplication Create(Guid id, Guid requestId, Guid goalId, string company, string role, string status, DateTimeOffset at) =>
        Valid(new(OwnerScope, id, requestId, goalId, company, role, null, status, [new(status, at)], null, null, null, null, null, at, at, 1));

    /// <summary>Whether an application may move from one status to another.</summary>
    public static bool CanMove(string from, string to)
    {
        if (from is Rejected or Withdrawn || from == to || !Statuses.Contains(to)) return false;
        if (to is Rejected or Withdrawn) return true;
        var f = Pipeline.IndexOf(from); var t = Pipeline.IndexOf(to);
        return f >= 0 && t > f;
    }

    /// <summary>The application after a status move, recorded with its time; an invalid move is refused (409).</summary>
    public static JobApplication Move(JobApplication current, string status, DateTimeOffset at)
    {
        Guard.Require(current.DeletedAt is null, 404, "That application was deleted.");
        Guard.Require(Statuses.Contains(status), 400, "That isn't a known application status.");
        Guard.Require(CanMove(current.Status, status), 409, $"An application can't move from {current.Status} to {status}.");
        Guard.Require(current.History.Count < History, 409, "That application's status history is full.");
        return Valid(current with
        {
            Status = status, History = [.. current.History, new(status, at)], UpdatedAt = at, Revision = current.Revision + 1,
            AppliedOn = status == Applied && current.AppliedOn is null ? DateOnly.FromDateTime(at.UtcDateTime) : current.AppliedOn,
        });
    }

    private static JobApplication Valid(JobApplication application) { Validate(application); return application; }

    private static int IndexOf(this IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return -1;
    }
}
