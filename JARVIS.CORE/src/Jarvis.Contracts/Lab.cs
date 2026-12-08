namespace Jarvis.Contracts;

// Engineering Lab notebooks (ADR 0043). One owner scope, derived by Core. A notebook has a stable ID and an incarnation that
// is new on every create; delete is a tombstone that purges content and keeps the identity, so late retries can never recreate
// it. Content is bounded vector JSON produced by the app; Core stores it and never interprets or executes it.
public sealed record LabNotebook(Guid Id, string OwnerScope, Guid Incarnation, long Revision, string Title, string? Canvas,
    string CanvasChecksum, long CreatedEpoch, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt = null);

// What a device sees: never the owner scope or tombstone internals.
public sealed record LabNotebookView(Guid Id, Guid Incarnation, long Revision, string Title, string? Canvas, string CanvasChecksum,
    DateTimeOffset UpdatedAt);

public sealed record LabNotebookSummary(Guid Id, Guid Incarnation, long Revision, string Title, DateTimeOffset UpdatedAt);

// Every mutation carries an operation ID (idempotency) chosen by the device. The owner and device never come from the body.
public sealed record CreateLabNotebookRequest(Guid OperationId, Guid NotebookId, string Title, string? Canvas = null);
public sealed record SaveLabCanvasRequest(Guid OperationId, Guid Incarnation, long BaseRevision, string Canvas);
public sealed record DeleteLabNotebookRequest(Guid OperationId, Guid Incarnation, long BaseRevision);

public enum LabMutationKind { Create = 1, SaveCanvas = 2, Delete = 3 }

// The durable result of one mutation operation: an identical retry returns it without mutating again; the same operation ID
// with different input refuses. Content-free (fingerprints only).
public sealed record LabMutationReceipt(Guid OperationId, string OwnerScope, Guid NotebookId, Guid Incarnation, LabMutationKind Kind,
    string InputFingerprint, long ResultRevision, DateTimeOffset At);

public sealed record LabMutationResult(Guid NotebookId, Guid Incarnation, long Revision, bool Replayed);

// A notebook's identity and state without its content, for counting and listing inside a transaction (never loads Canvas).
public sealed record LabNotebookHeader(Guid Id, Guid Incarnation, long Revision, string Title, DateTimeOffset UpdatedAt, bool Deleted);

// Engineering Lab source registry (ADR 0045), as stored and exported. State, Requested and Allowed hold the Orchestrator's
// SourceState and SourceOperation values. Terms checks and changes are append-only and ordered by a per-source Sequence.
public sealed record LabSourceRecord(string OwnerScope, string Key, string Name, string Root, string NormalizedRoot, int State,
    int Requested, bool NeverFetch, long Revision, int NextSequence, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    // ADR 0047: the next sequence for this source's stored versions, taken under the same revision fence.
    int NextVersionSequence,
    // ADR 0049 owner answer 2: the practice topic set once per source; publishing uses it and refuses when it isn't set.
    LearningDomain? PracticeDomain = null);

public sealed record LabSourceTermsRecord(string OwnerScope, string Key, int Sequence, DateOnly CheckedOn, string TermsUrl,
    string Reviewer, string Licence, string Evidence, int Allowed, bool PrivateUseOnly, DateTimeOffset RecordedAt);

// Content-free audit of one owner action: what was done, the state before and after, and the source revision it produced.
public sealed record LabSourceChangeRecord(string OwnerScope, string Key, int Sequence, string Action, int FromState, int ToState,
    long Revision, DateTimeOffset At,
    // ADR 0046: where the action came from. Null for the owner in the browser; the device id for a verified phone step-up.
    string? Origin = null);

// The stored Lab-sources PIN and its guessing state (ADR 0046). Only a slow salted hash is kept, never the PIN. It is never
// exported; whole-Core erasure deletes it.
public sealed record LabSourcePinRecord(string OwnerScope, byte[] Hash, byte[] Salt, int Iterations, int Failures, DateTimeOffset? LockedUntil,
    bool Enabled, DateTimeOffset SetAt, long Revision);

// Engineering Lab stored source versions and fetch requests (ADR 0047).
public enum LabStoredMode { Full, Excerpt }
public enum LabSourceVersionStatus { Stored, Quarantined, Purged }
// Retired (ADR 0075): a finished request kept only as a tombstone so its id can never run again.
public enum LabIngestionState { Started, Stored, Unchanged, Quarantined, Refused, Discarded, Retired }

// One fetched version of one page. ContentHash is always the hash of the full extracted text, whatever is stored. Rows are
// append-only except for purging text when the source is excluded (Text null, TextBytes 0, Status Purged, TextPurgedAt set).
// TextBytes is the UTF-8 byte length of Text, so storage caps are summed without loading any text.
public sealed record LabSourceVersionRecord(string OwnerScope, string SourceKey, int Sequence, string Url, string UrlHash, string ContentHash,
    string Title, LabStoredMode StoredMode, string? Text, long TextBytes, DateTimeOffset RetrievedAt, int TermsSequence, string Licence,
    bool PrivateUseOnly, LabSourceVersionStatus Status, string? QuarantineReason = null, DateTimeOffset? TextPurgedAt = null);

// What has been fetched for one source, counted from committed rows: stored versions by status, and fetch requests by outcome.
// Unfinished counts requests still marked Started (in flight, or interrupted before an outcome was recorded).
public sealed record LabSourceIngestionTally(string SourceKey, int Stored, int Quarantined, int Purged, long StoredBytes, DateTimeOffset? LastRetrievedAt,
    int Requests, int Refused, int Discarded, int Unfinished, DateTimeOffset? LastRequestAt);

// One owner fetch request (content-free). StorageMode, TermsSequence and Epoch are the snapshot the request started with.
public sealed record LabIngestionRequestRecord(string OwnerScope, Guid RequestId, string SourceKey, string RequestedUrl, LabIngestionState State,
    LabStoredMode StorageMode, int TermsSequence, long Epoch, DateTimeOffset StartedAt, string? Reason = null, DateTimeOffset? CompletedAt = null);

// Engineering Lab derived lessons (ADR 0048). Preparing and Dispatched are in flight (Dispatched with no outcome is an interrupted
// request whose cost stays held); the rest are outcomes.
public enum LabDerivationState { Preparing, Dispatched, Stored, Rejected, Discarded, Refused, Failed, Retired }

// One owner request for a lesson from one stored version (content-free). Its target is (SourceKey, VersionSequence). Paid records that
// the provider was called, so a rejected answer was still paid for. RejectedCheck names the first failed check.
public sealed record LabDerivationRequestRecord(string OwnerScope, Guid RequestId, string SourceKey, int VersionSequence, LabDerivationState State,
    long Epoch, DateTimeOffset StartedAt, Guid? ReservationId = null, string? ModelRoute = null, bool Paid = false, string? RejectedCheck = null,
    string? Reason = null, DateTimeOffset? CompletedAt = null);

// One deterministic check of one request's answer (ADR 0048 section 4). Numbers only, never text. DerivedItemId is set only when every
// check passed and an item was stored.
public sealed record LabValidationRecord(string OwnerScope, Guid RequestId, string Check, bool Passed, int? Count, int? Position, int? Length,
    Guid? DerivedItemId = null);

// ADR 0049 adds Published (a practice card exists), Retired (the owner took it out of practice) and Quarantined (its source no longer
// allows it). Values are appended, so stored statuses keep their meaning.
public enum LabDerivedItemStatus { Draft, Accepted, Rejected, Withdrawn, Published, Retired, Quarantined }

// A lesson and its question that passed every check. Content is the lesson and question as JSON; ContentBytes is its UTF-8 length.
// Withdrawal (the source was excluded or the version purged) removes the content and keeps the row. Revision advances on each change.
public sealed record LabDerivedItemRecord(string OwnerScope, Guid Id, Guid RequestId, string SourceKey, int VersionSequence, string ContentHash,
    int TermsSequence, string Licence, string Attribution, bool PrivateUseOnly, string ModelRoute, LabDerivedItemStatus Status, string? Content,
    long ContentBytes, DateTimeOffset CreatedAt, int Revision, DateTimeOffset? WithdrawnAt = null,
    // ADR 0049 section 3: set when published. CardId and PublishRequestId stay after removal so a replay is refused, never re-created;
    // PromptHash (SHA-256 of the normalised prompt) is held only while Published and is unique per owner. RemovedReason is a fixed code.
    Guid? CardId = null, Guid? PublishRequestId = null, LearningDomain? PublishedDomain = null, string? PromptHash = null,
    DateTimeOffset? PublishedAt = null, string? RemovedReason = null);

// ADR 0049 section 3: at most this many Lab cards in practice per owner (owner answer 4).
public static class LabPracticeLimits
{
    public const int PublishedPerOwner = 500;
}

// ADR 0048 section 5: bounds, refused before any spend is reserved. Rows count whatever their state or status.
public static class LabDerivationLimits
{
    public const int ItemsPerVersion = 5, ItemsPerOwner = 2_000, RequestsPerOwner = 10_000;
}

// ADR 0050 §4: a select-and-ask request, content-free. Uncertain provider outcomes stay Dispatched until reconciled.
public enum LabAskState { Preparing, Dispatched, Stored, Discarded, Refused, Failed, Retired }

public sealed record LabAskRequestRecord(string OwnerScope, Guid RequestId, Guid NotebookId, Guid Incarnation, long Revision, string SelectionHash,
    LabAskState State, long Epoch, DateTimeOffset StartedAt, string? Origin = null, Guid? ReservationId = null, string? ModelRoute = null, bool Paid = false,
    string? Reason = null, DateTimeOffset? CompletedAt = null, Guid? OverlayId = null);

// ADR 0050 §3: an AI note, stored apart from the canvas. Only a Proposed note goes Stale; a rejected note's row is deleted.
public enum LabOverlayStatus { Proposed, Accepted, Stale }

public sealed record LabOverlayAnchor(float X, float Y, float Width, float Height);

public sealed record LabOverlayRecord(string OwnerScope, Guid Id, Guid NotebookId, Guid Incarnation, Guid RequestId, long ProposedAgainstRevision,
    string Text, LabOverlayAnchor? Anchor, LabOverlayStatus Status, int Revision, bool UndoUsed, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public enum LabOverlayDecision { Accept, Reject, Undo }

// One owner decision on a note, content-free; ResultRevision is the note's revision after it (0 for a reject, whose row is gone).
// ADR 0053 §3: one saved ordering of Lab topics. Append-only per owner (Revision 1, 2, …; at most LabPlanLimits.Revisions kept, oldest
// first out), bound to the request that made it (InputHash). Holds topic keys and counts only, never card text.
public sealed record LabPlanRevisionRecord(string OwnerScope, int Revision, Guid RequestId, string InputHash, DateTimeOffset At,
    IReadOnlyList<LearningDomain> Order, IReadOnlyList<LearningDomain> Pins, IReadOnlyList<LearningDomain> Skips, string EvidenceJson);
public static class LabPlanLimits { public const int Revisions = 500; }

// ADR 0054: an owner's note on a source. Text is the owner's own words; the anchor is either a character range (Start, Length) in a stored
// version with that version's ContentHash, or a video URL under the source root with a timestamp. No source text is ever stored here.
// Revision advances on each edit; DeletedAt marks a soft delete. RequestId makes create idempotent.
public sealed record LabSourceNoteRecord(string OwnerScope, Guid Id, Guid RequestId, string SourceKey, string Text,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? VersionSequence, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Start, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Length, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ContentHash,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? VideoUrl, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? TimestampSeconds,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? NotebookId, bool QuestionForLater, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null);
public static class LabSourceNoteLimits
{
    public const int PerOwner = 5_000, PerSource = 500, TextMax = 2_000, RangeMax = 20_000, TimestampMax = 86_400;
}
// ADR 0053 §3: one diagnostic request and the cards it chose, so a replay returns the same set. Card ids and the topic only, never card
// text. At most LabDiagnosticLimits.Kept per owner, oldest first out.
public sealed record LabDiagnosticRecord(string OwnerScope, Guid RequestId, LearningDomain Topic, IReadOnlyList<Guid> CardIds, DateTimeOffset At);
public static class LabDiagnosticLimits { public const int Kept = 500, Cards = 8; }

public sealed record LabOverlayDecisionRecord(string OwnerScope, Guid OperationId, Guid OverlayId, Guid NotebookId, LabOverlayDecision Decision,
    int ResultRevision, DateTimeOffset At);

// ADR 0050 §5 and owner answer 4: bounds, refused before any spend. A rejected note's row is gone, so it no longer counts.
public static class LabAskLimits
{
    public const int ProposedPerNotebook = 20, OverlaysPerNotebook = 200, RequestsPerOwner = 10_000, NoteMax = 1_000, QuestionMax = 500;
}
