using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>An AI note as the phone sees it: never the owner scope or the request that made it.</summary>
public sealed record LabNoteView(Guid Id, Guid Incarnation, long ProposedAgainstRevision, string Text, LabOverlayAnchor? Anchor, LabOverlayStatus Status,
    int Revision, bool UndoUsed, DateTimeOffset CreatedAt);

/// <summary>What a decision returns: the note after it, or none when a reject deleted it, and whether this was a replay.</summary>
public sealed record LabNoteDecisionResult(Guid NoteId, LabOverlayDecision Decision, LabNoteView? Note, bool Replayed);

/// <summary>
/// ADR 0050 §3: the owner's decisions on AI notes, under the same authority and fences as a notebook save (ADR 0043): the owner,
/// or a device whose current credential holds an active Lab grant, re-read in this transaction; the notebook live with the
/// note's incarnation; the epoch fenced by the request and the commit.
/// <list type="bullet">
/// <item>Only a Proposed note goes stale, once the notebook's revision is past the revision it was proposed against. Notes are
/// marked when listed and when the notebook is saved (<see cref="MarkStaleAsync"/>).</item>
/// <item>Accept: Proposed and not stale, to Accepted. Reject: Proposed, Accepted or Stale; final, the row (and its text) is deleted
/// (owner answer 3). Undo: an accepted note back to Proposed, once, while the notebook is still at the note's revision.</item>
/// <item>Decisions change only the note's own revision, never the notebook's, so deciding one note never stales another.</item>
/// <item>Each decision is recorded once, content-free, under its operation ID; a retry returns the recorded outcome.</item>
/// </list>
/// </summary>
public sealed class LabNoteService(ICoreTransaction transaction, LabNotebookService notebooks, TimeProvider clock)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;

    public Task<IReadOnlyList<LabNoteView>> ListAsync(LabActor actor, Guid notebookId, CancellationToken ct = default) =>
        transaction.ExecuteAsync<IReadOnlyList<LabNoteView>>(async writes =>
        {
            await notebooks.RequireAuthorityAsync(writes, actor);
            var notebook = await writes.ReadLabNotebookAsync(OwnerScope, notebookId);
            Guard.Require(notebook is { DeletedAt: null }, 404, "Notebook not found.");
            await MarkStaleAsync(writes, notebook!, clock.GetUtcNow());
            return (await writes.ListLabOverlaysAsync(OwnerScope, notebookId)).Where(x => x.Incarnation == notebook!.Incarnation).Select(View).ToArray();
        }, ct);

    public Task<LabNoteDecisionResult> DecideAsync(LabActor actor, Guid notebookId, Guid noteId, Guid operationId, LabOverlayDecision decision,
        int expectedRevision, CancellationToken ct = default)
    {
        Guard.Require(operationId != Guid.Empty && notebookId != Guid.Empty && noteId != Guid.Empty, 400, "An operation ID, notebook and note are required.");
        Guard.Require(Enum.IsDefined(decision), 400, "Unknown decision.");
        return transaction.ExecuteAsync(async writes =>
        {
            await notebooks.RequireAuthorityAsync(writes, actor);
            if (await writes.ReadLabOverlayDecisionAsync(OwnerScope, operationId) is { } done)
            {
                Guard.Require(done.OverlayId == noteId && done.NotebookId == notebookId && done.Decision == decision, 409,
                    "That operation ID was already used for a different decision.");
                var still = await writes.ReadLabOverlayAsync(OwnerScope, noteId);
                // LNOTE1: a reject is terminal and always replays. An accept or undo is acknowledged only while its notebook and note
                // still exist (NB2: current tombstone authority before acknowledging a non-terminal replay).
                if (decision != LabOverlayDecision.Reject)
                {
                    Guard.Require(await writes.ReadLabNotebookAsync(OwnerScope, notebookId) is { DeletedAt: null }, 410, "This notebook was deleted.");
                    Guard.Require(still is not null, 410, "That note was rejected and removed.");
                }
                return new LabNoteDecisionResult(noteId, decision, still is null ? null : View(still), true);
            }
            var notebook = await writes.ReadLabNotebookAsync(OwnerScope, notebookId);
            Guard.Require(notebook is not null, 404, "Notebook not found.");
            // LNOTE2: a deleted notebook's notes are deleted with it, so this is checked before the note is read.
            Guard.Require(notebook!.DeletedAt is null, 410, "This notebook was deleted.");
            var now = clock.GetUtcNow();
            var note = await writes.ReadLabOverlayAsync(OwnerScope, noteId);
            Guard.Require(note is not null && note.NotebookId == notebookId, 404, "There's no note with that ID.");
            Guard.Require(notebook.Incarnation == note!.Incarnation, 410, "This notebook was deleted.");
            Guard.Require(note.Revision == expectedRevision, 409, "That note changed. Reload it.");
            var current = notebook.Revision == note.ProposedAgainstRevision;
            LabOverlayRecord? after;
            switch (decision)
            {
                case LabOverlayDecision.Accept:
                    Guard.Require(note.Status == LabOverlayStatus.Proposed && current, 409,
                        note.Status == LabOverlayStatus.Accepted ? "That note is already accepted." : "Your drawing changed since this note was written, so it can't be accepted.");
                    after = note with { Status = LabOverlayStatus.Accepted, Revision = note.Revision + 1, UpdatedAt = now };
                    await writes.SaveLabOverlayAsync(after);
                    break;
                case LabOverlayDecision.Reject:
                    await writes.DeleteLabOverlayAsync(OwnerScope, note.Id);
                    after = null;
                    break;
                default:
                    Guard.Require(note.Status == LabOverlayStatus.Accepted && !note.UndoUsed && current, 409,
                        note.UndoUsed ? "That note was already undone once." : "Only an accepted note can be undone, while your drawing hasn't changed.");
                    after = note with { Status = LabOverlayStatus.Proposed, Revision = note.Revision + 1, UndoUsed = true, UpdatedAt = now };
                    await writes.SaveLabOverlayAsync(after);
                    break;
            }
            await writes.AddLabOverlayDecisionAsync(new(OwnerScope, operationId, note.Id, notebookId, decision, after?.Revision ?? 0, now));
            return new LabNoteDecisionResult(note.Id, decision, after is null ? null : View(after), false);
        }, ct);
    }

    /// <summary>
    /// Marks the notebook's Proposed notes stale once its revision is past theirs, each by one note revision. Accepted notes stay
    /// accepted. Called when notes are listed and when the notebook is saved, inside that transaction.
    /// </summary>
    public static async Task<int> MarkStaleAsync(ICoreTransactionWrites writes, LabNotebook notebook, DateTimeOffset at)
    {
        var stale = (await writes.ListLabOverlaysAsync(OwnerScope, notebook.Id))
            .Where(x => x.Incarnation == notebook.Incarnation && x.Status == LabOverlayStatus.Proposed && x.ProposedAgainstRevision < notebook.Revision).ToArray();
        foreach (var note in stale) await writes.SaveLabOverlayAsync(note with { Status = LabOverlayStatus.Stale, Revision = note.Revision + 1, UpdatedAt = at });
        return stale.Length;
    }

    public static LabNoteView View(LabOverlayRecord n) =>
        new(n.Id, n.Incarnation, n.ProposedAgainstRevision, n.Text, n.Anchor, n.Status, n.Revision, n.UndoUsed, n.CreatedAt);
}
