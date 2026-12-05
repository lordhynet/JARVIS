using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Interviews;

/// <summary>ADR 0056 §1: validation and the version rule for remembered interview records. Pure; storage is in the core transaction.</summary>
public static class InterviewRecords
{
    public const string OwnerScope = "owner";

    public static void Validate(InterviewRecord record)
    {
        Guard.Require(record.Id != Guid.Empty && record.RequestId != Guid.Empty, 400, "A record needs an id and a request id.");
        Guard.Require(!string.IsNullOrWhiteSpace(record.Company) && record.Company.Length <= InterviewLimits.Company, 400, $"The company is 1 to {InterviewLimits.Company} characters.");
        Guard.Require(!string.IsNullOrWhiteSpace(record.Role) && record.Role.Length <= InterviewLimits.Role, 400, $"The role is 1 to {InterviewLimits.Role} characters.");
        Guard.Require(record.Note is null || record.Note.Length <= InterviewLimits.Note, 400, $"The note is at most {InterviewLimits.Note:N0} characters.");
        Guard.Require(InterviewLimits.Stages.Contains(record.Stage), 400, "That isn't a known interview stage.");
        Guard.Require(InterviewLimits.Outcomes.Contains(record.Outcome), 400, "The outcome is unknown, offer or rejection.");
    }

    public static void Validate(InterviewQuestion question)
    {
        Guard.Require(question.Id != Guid.Empty && question.RecordId != Guid.Empty && question.Version >= 1 && question.Position >= 0, 400, "That question is malformed.");
        Guard.Require(!string.IsNullOrWhiteSpace(question.Text) && question.Text.Length <= InterviewLimits.QuestionText, 400,
            $"A question is 1 to {InterviewLimits.QuestionText:N0} characters.");
        Guard.Require(question.AnswerTurnId is null || question.AnswerText is null, 400, "An answer is a captured voice turn or typed text, not both.");
        Guard.Require(question.AnswerText is null || question.AnswerText.Length <= InterviewLimits.AnswerText, 400, $"A typed answer is at most {InterviewLimits.AnswerText:N0} characters.");
        Guard.Require((question.StoryIds?.Count ?? 0) <= InterviewLimits.Stories, 400, $"A question links at most {InterviewLimits.Stories} stories.");
        Guard.Require(question.Weak is null || InterviewLimits.WeakMarks.Contains(question.Weak), 400, "A weak mark is weak or generic.");
        if (question.Links is { } links)
        {
            Guard.Require(links.Count <= InterviewLimits.Stories && links.All(l => l is not null && l.StoryId != Guid.Empty && l.StoryVersion >= 1 &&
                (l.Kind == LinkStory && l.ClaimHash is null || l.Kind == LinkClaim && l.ClaimHash is { Length: 64 })), 400,
                $"A question links at most {InterviewLimits.Stories} stories or claims, each a story or one claim in a story.");
            Guard.Require(links.Select(l => (l.Kind, l.StoryId, l.ClaimHash)).Distinct().Count() == links.Count, 400, "Each story or claim is linked once.");
        }
    }

    public const string LinkStory = "story", LinkClaim = "cv-claim";

    /// <summary>
    /// The question after an edit: a text or answer change advances the version; position, links, marks and the drill decision don't.
    /// The id never changes, and a deleted question can't be edited.
    /// </summary>
    public static InterviewQuestion Revise(InterviewQuestion current, InterviewQuestion edited, DateTimeOffset at)
    {
        Guard.Require(current.DeletedAt is null, 404, "That question was deleted.");
        Guard.Require(edited.Id == current.Id && edited.RecordId == current.RecordId && edited.OwnerScope == current.OwnerScope, 409, "That's a different question.");
        var content = edited.Text != current.Text || edited.AnswerTurnId != current.AnswerTurnId || edited.AnswerText != current.AnswerText;
        var revised = edited with { Version = content ? current.Version + 1 : current.Version, UpdatedAt = at, DeletedAt = null };
        Validate(revised);
        return revised;
    }
}
