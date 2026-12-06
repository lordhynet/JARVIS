namespace Jarvis.Contracts;

// Drafts may be incomplete: coaching must elicit real details rather than invent them.
public sealed record StoryContent(
    string Title, string CompanyProject, string ServiceFeature,
    string Context = "", string Problem = "", string Constraints = "",
    string PersonalOwnership = "", string TechnicalDecisions = "", string TradeOffs = "",
    string Implementation = "", string Collaboration = "", string FailureModes = "",
    string Result = "", string Metrics = "", string ChangeToday = "",
    string[]? FollowUpQuestions = null, string[]? CvClaims = null);

public sealed record Story(Guid Id, StoryContent Content, int Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record CreateStoryRequest(Guid RequestId, StoryContent Content);
public sealed record UpdateStoryRequest(int ExpectedVersion, StoryContent Content);

// ADR 0057 §1a: the owner's mark on one saved CV claim. The claim's identity is (StoryId, ClaimHash), the hash of its normalised text, so a
// reorder keeps the mark and an edit is a new claim. StoryVersion is the story version the mark was made against; RequestId makes a mark
// idempotent. Holds no claim text.
// Revision counts the marks made on this claim (1 for the first); E215-3: a mark request names the revision it expects, so an older request
// can never overwrite a newer mark.
public sealed record CvClaimStatus(Guid StoryId, string ClaimHash, string Mark, DateTimeOffset MarkedAt, int StoryVersion, Guid RequestId, int Revision = 1);
public sealed record MarkCvClaimRequest(Guid RequestId, int ExpectedStoryVersion, string Mark, int ExpectedMarkRevision = 0);
public sealed record CvClaimCardRequest(Guid RequestId, int ExpectedStoryVersion);
// A saved claim as the owner sees it: its identity, its text, its current mark and its practice card, if any.
// MarkRevision is the revision a client sends back as ExpectedMarkRevision to change the mark (0 when the claim has none).
public sealed record CvClaimView(string Hash, string Text, string? Mark, DateTimeOffset? MarkedAt, Guid? CardId, int MarkRevision = 0);

// ADR 0057 §1: a CV Attack session plan. Up to five saved claims, in order (unmarked first, then needs work, then defended, each least
// recently marked first), each with its fixed ladder of challenges. Deterministic; answered through the existing "cv-defence" scenario.
public sealed record CvAttackPlan(string Version, string Exercise, IReadOnlyList<CvAttackItem> Claims);
public sealed record CvAttackItem(Guid StoryId, int StoryVersion, string StoryTitle, string ClaimHash, string Claim, string? Mark, int MarkRevision,
    IReadOnlyList<CvAttackChallenge> Ladder);
public sealed record CvAttackChallenge(string Rung, string Question);
/// <summary>One deterministic interview-readiness check. Status is "ready", "weak" or "missing".</summary>
public sealed record StoryReadinessCheck(string Key, string Label, string Status, string Advice);
/// <summary>
/// How interview-ready a Story Bank story is, from its own fields and attached source quotes. A text checklist, not a
/// judgement of whether the story is true; it never suggests inventing facts or measurements.
/// </summary>
public sealed record StoryReadiness(Guid StoryId, int Version, string Title, int Score, string Level,
    IReadOnlyList<StoryReadinessCheck> Checks, IReadOnlyList<string> FollowUps, int SourceQuotes);
