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
