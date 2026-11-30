# ADR 0043: notebook incarnation, sync envelopes and effect fences

Status: proposed (Engineering Lab Phase 0; closes review finding EL2). Date: 30 November 2026.

## Context
The addendum's sync envelope (client UUID, revision, idempotency key) identifies an operation, but it doesn't stop:
- a deleted notebook from being recreated by a late retry;
- an erased Core from being repopulated;
- a revoked device from completing work;
- an analysis of an old revision from becoming the current graph.

Core already has erasure-boundary authority (`DataPrivacy`: privacy status `Epoch`, and the "operation started before a data-erasure boundary" refusal), replay receipts (`LearningCreationReceipt`) and fence patterns (Forge write fences).

## Decision
**Records (new; no existing record fits):**
- **`LabNotebook`:** `Id`, `OwnerScope`, `Incarnation` (Guid, new on create), `Revision` (long), `CreatedEpoch` (privacy epoch at create), `DeletedAt` (tombstone), and title.
  - Delete is a **tombstone**: content is purged, and the identity and incarnation are kept for the retention window.
  - Re-creating starts a **new ID and incarnation**.
- **`LabNotebookRevision`:** canvas blob reference or inline bounded vector payload, checksum, `Revision`, `DeviceId` and `OperationId`. The format and size bounds are fixed in the Phase 1 slice.
- **`LabMutationReceipt`:** keyed by `(NotebookId, Incarnation, OperationId)`. It holds the result revision and is bounded by retention. A duplicate retry returns the stored result and never re-applies.

**Envelope:** `{ NotebookId, Incarnation, BaseRevision, OperationId, PrivacyEpoch }`. The device and owner come from the authenticated principal (ADR 0042), never the body.

**Checks at every boundary, each in one `ICoreTransaction`:**
| Boundary | Must hold, or the request is refused with no write |
|---|---|
| Sync (mutation) | notebook live (no tombstone); same incarnation; privacy epoch current; grant current; `BaseRevision == Revision`, otherwise a 409 conflict returning only the current revision number (manual merge or duplicate, never an overwrite) |
| Analysis dispatch | same as sync, plus an explicit owner request and the analysis bound to `(NotebookId, Incarnation, Revision)` |
| Analysis result write | notebook live, same incarnation, epoch and grant current. The result is stored as **proposed for that revision only**. A late result for a superseded revision is stored as historical or discarded, never promoted. |
| Confirmation | interpretation still proposed; its revision equals the notebook's current revision; same incarnation. The confirmed graph is immutable `(NotebookId, Incarnation, Revision, GraphVersion)`. |
| Later effects (tutoring, assessment, review item, simulation run, Windows handoff) | the confirmed graph it references is still the notebook's **current** confirmed graph, notebook live, same incarnation, epoch and grant current. Effects reference canonical records (training attempts, learning items) and carry the graph identity as provenance. |

**Historical versus current:** an explicitly retained older interpretation is history. Only the current confirmed graph authorises effects.

**Erasure, revoke and delete:**
- A privacy epoch change makes every older envelope, analysis and confirmation fail.
- Erasure purges notebooks through the existing privacy erase path, and the app's `PrivacyBoundary` invalidates.
- Revoking the grant stops new requests at once. An in-flight result write fails its grant check.

**Paid work never replays:** the offline queue holds **ink and note mutations only**. Analysis isn't queued offline and isn't retried automatically on reconnect; it needs a fresh explicit request.

**On the device:**
- Strokes, notes and snapshots live in app-private storage encrypted with a Keystore-backed key, following the existing `PracticeCipher` and `RecordingCipherKey` patterns.
- They're cleared on privacy-epoch change, grant revoke or a sign-out initiated in Lab mode.
- Existing encrypted legacy drafts (`LegacyDraftRecovery`) are untouched.
- Retention follows the existing `RetentionPolicy` with a notebook-specific window to be set in the Phase 1 slice.

**Migration:** additive tables with a reversible Up and Down. Missing protected baseline or capacity stays unknown, and is protected from first persistence.

## Required fixtures
Delete before retry; erase and reopen before retry; revoke before completion; revise or delete before confirmation; duplicate retry; and a two-device revision conflict. Old envelopes and results can't recreate content, become the current graph, or create assessment, review, agent or device effects, and a fresh transport context doesn't restore their authority. A deliberately new notebook gets a new identity and is allowed.
