using System.Security.Cryptography;
using System.Text;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.Extensions.Configuration;

namespace Jarvis.Api.Ingestion;

/// <summary>What the owner asks about part of a notebook: the revision they are looking at, the selected owner strokes, the question,
/// an image of the selection (base64 PNG, ADR 0051) and where the note should sit.</summary>
public sealed record LabAskInput(Guid RequestId, Guid Incarnation, long Revision, IReadOnlyList<string> Strokes, string Question, string Image,
    LabOverlayAnchor? Anchor = null);

/// <summary>An ask's recorded outcome, and the note it made when it made one (none after it was rejected).</summary>
public sealed record LabAskResult(Guid RequestId, LabAskState State, string? Reason, LabNoteView? Note);

/// <summary>
/// ADR 0050 §1–§5: select-and-ask. One explicit request, never per stroke. Off unless <c>Lab:Ask:Enabled</c>; owner answer 2: the
/// phone needs only its Lab grant (no PIN), with the global budget and pause as the limits.
/// <list type="number">
/// <item>Decide and record in one transaction before any spend: authority (the notebook's), replay, the notebook live at this
/// incarnation and revision, the selection (visible owner strokes, ADR 0050 §1a), the question, the image (ADR 0051 §2), the bounds.</item>
/// <item>The model, through the shared paid path: personal data, the image, a fixed instruction, the reply never cached.</item>
/// <item>Store behind the fences: a notebook saved, deleted or re-created during the call, or a bound reached, discards the reply with
/// nothing kept; a reply that isn't a short plain-text note is discarded too. Otherwise one Proposed note against the asked revision.</item>
/// </list>
/// Uncertain provider outcomes stay Dispatched until reconciled, exactly as for lessons (LDERIV1).
/// </summary>
public sealed class LabAskService(ICoreTransaction transaction, IPrivacyReader privacy, ITextReasoningProvider reasoning, LabNotebookService notebooks,
    TimeProvider clock, IConfiguration configuration)
{
    public const string EnabledKey = "Lab:Ask:Enabled";
    public const string Profile = "LabAsk";
    public const string OwnerScope = LabNotebookService.OwnerScope;
    public const int OutputLimit = 600;
    public static readonly string Instruction = string.Join(" ",
        "You are looking at an image of part of the owner's engineering drawing and their question about it.",
        "Answer the question about what the drawing shows, in plain text, in at most 1,000 characters, with no markup or code blocks.",
        "If the image doesn't show enough to answer, say so briefly.");

    // The base64 length of the largest accepted image (1,048,576 bytes), checked before decoding.
    public const int MaximumImageBase64 = (ReasoningImages.MaximumBytes + 2) / 3 * 4;

    private sealed record Start(LabAskRequestRecord Request, bool Fresh, byte[]? Png, LabNoteView? Note = null);

    public async Task<LabAskResult> AskAsync(LabActor actor, Guid notebookId, LabAskInput input, CancellationToken ct = default)
    {
        Guard.Require(bool.TryParse(configuration[EnabledKey], out var enabled) && enabled, 503, "Asking about a drawing is switched off on this Core.");
        Guard.Require(input.RequestId != Guid.Empty && notebookId != Guid.Empty && input.Incarnation != Guid.Empty && input.Revision > 0, 400,
            "A request ID, notebook, incarnation and revision are required.");
        var question = (input.Question ?? "").Trim();
        Guard.Require(question.Length is > 0 and <= LabAskLimits.QuestionMax, 400, $"Ask a question of at most {LabAskLimits.QuestionMax} characters.");
        var selection = LabCanvasInspector.NormalizeSelection(input.Strokes);
        // LASK-L1: the image's size is bounded before it is decoded, and the note's anchor must be a real, non-empty box.
        Guard.Require((input.Image ?? "").Length <= MaximumImageBase64, 400, "An image must be a PNG of at most 1 MB.");
        Guard.Require(input.Anchor is null || float.IsFinite(input.Anchor.X) && float.IsFinite(input.Anchor.Y) && float.IsFinite(input.Anchor.Width) &&
            float.IsFinite(input.Anchor.Height) && input.Anchor.Width > 0 && input.Anchor.Height > 0, 400, "The note's position isn't a valid box.");
        byte[] png;
        try { png = Convert.FromBase64String(input.Image ?? ""); }
        catch (FormatException) { throw new DomainException(400, "An image must be a PNG."); }
        ReasoningImages.Validate(new ReasoningImage(ReasoningImages.Png, png));
        var status = await privacy.StatusAsync(ct);
        var epoch = PrivacyContext.Epoch ?? status.Epoch;
        using var fence = PrivacyContext.Enter(epoch);

        // 1. Decide and record, then commit before any spend.
        var start = await transaction.ExecuteAsync(async writes =>
        {
            await notebooks.RequireAuthorityAsync(writes, actor);
            // LASK1: replay first, matched on the request alone, so a recorded answer is returned whatever the drawing holds now.
            var hash = SelectionHash(selection, question, png);
            if (await writes.ReadLabAskRequestAsync(OwnerScope, input.RequestId) is { } earlier)
            {
                // ADR 0075: a retired tombstone never replays or runs again, whatever was sent.
                Guard.Require(earlier.State != LabAskState.Retired, 410, LabRetention.RetiredRequest);
                Guard.Require(earlier.NotebookId == notebookId && earlier.Incarnation == input.Incarnation && earlier.Revision == input.Revision &&
                    earlier.SelectionHash == hash, 409, "That request ID was already used for a different question.");
                Guard.Require(earlier.State is not (LabAskState.Preparing or LabAskState.Dispatched), 409,
                    "That question is still in progress or was interrupted. It is never retried automatically; ask again.");
                var kept = earlier.OverlayId is { } overlay ? await writes.ReadLabOverlayAsync(OwnerScope, overlay) : null;
                return new Start(earlier, false, null, kept is null ? null : LabNoteService.View(kept));
            }
            // A fresh request: the notebook, then its life and incarnation, then its revision, then the selection against its canvas.
            var notebook = await writes.ReadLabNotebookAsync(OwnerScope, notebookId);
            Guard.Require(notebook is not null, 404, "Notebook not found.");
            Guard.Require(notebook!.DeletedAt is null && notebook.Incarnation == input.Incarnation, 410, "This notebook was deleted.");
            Guard.Require(notebook.Revision == input.Revision, 409, "Your drawing changed since you selected. Select again.");
            LabCanvasInspector.RequireSelection(notebook.Canvas, selection);
            var notes = await writes.ListLabOverlaysAsync(OwnerScope, notebookId);
            Guard.Require(notes.Count(x => x.Status == LabOverlayStatus.Proposed) < LabAskLimits.ProposedPerNotebook, 409,
                $"This notebook already has {LabAskLimits.ProposedPerNotebook} notes waiting for you. Accept or reject some first.");
            Guard.Require(notes.Count < LabAskLimits.OverlaysPerNotebook, 409, $"This notebook already has {LabAskLimits.OverlaysPerNotebook} notes.");
            Guard.Require(await writes.CountLabAskRequestsAsync(OwnerScope) < LabAskLimits.RequestsPerOwner, 409, "Too many questions are recorded.");
            var request = new LabAskRequestRecord(OwnerScope, input.RequestId, notebookId, input.Incarnation, input.Revision, hash, LabAskState.Preparing,
                epoch, clock.GetUtcNow(), actor.Owner ? null : actor.DeviceId);
            await writes.SaveLabAskRequestAsync(request);
            return new Start(request, true, png);
        }, ct);
        if (!start.Fresh) return new LabAskResult(start.Request.RequestId, start.Request.State, start.Request.Reason, start.Note);

        // Recorded as dispatched before the call: an interruption from here on is an unknown outcome, never retried automatically.
        var dispatched = start.Request with { State = LabAskState.Dispatched };
        await transaction.ExecuteAsync(async writes => { await writes.SaveLabAskRequestAsync(dispatched); return 0; }, ct);

        // 2. The model, outside any transaction: the fixed instruction, the question and the image. Personal data; nothing cached.
        TextReasoningResult result;
        try
        {
            result = await reasoning.ReasonAsync(new TextReasoningTask(input.RequestId, input.RequestId, Profile, TextCapability.Conversation, ReasoningDataClass.Personal,
                AllowCloudProcessing: true, Instruction, [new ReasoningMessage(ChatRoles.User, question)], UsageLane.Interactive, OutputLimit,
                DoNotCacheResult: true, Images: [new ReasoningImage(ReasoningImages.Png, start.Png!)]), ct);
        }
        catch (DomainException refused)
        {
            await transaction.ExecuteAsync(async writes =>
            {
                writes.Runtime.ProviderResults.Remove(input.RequestId);
                var attempt = writes.Runtime.ProviderAttempts.GetValueOrDefault(input.RequestId);
                var reservation = writes.Runtime.UsageReservations.GetValueOrDefault(input.RequestId);
                var recorded = attempt?.Outcome == ProviderAttemptOutcome.Uncertain || reservation is { ActualUsd: null } or { ReconciliationRequired: true }
                    ? dispatched with { ReservationId = reservation?.Id, Reason = Bound(refused.Message) }
                    : reservation is null && (attempt is null || attempt.Outcome == ProviderAttemptOutcome.Refused)
                        ? dispatched with { State = LabAskState.Refused, Paid = false, ReservationId = null, Reason = Bound(refused.Message), CompletedAt = clock.GetUtcNow() }
                        : dispatched with { State = LabAskState.Failed, Paid = reservation?.ActualUsd is > 0m, ReservationId = reservation?.Id,
                            Reason = Bound(refused.Message), CompletedAt = clock.GetUtcNow() };
                await writes.SaveLabAskRequestAsync(recorded);
                return 0;
            }, CancellationToken.None);
            throw;
        }
        var reply = result.Text.Trim();
        var route = Bound(result.Route.Provider + "/" + result.Route.Model, 200);

        // 3. Store, behind the fences. The transaction refuses across an erasure, so then nothing at all is written.
        var finished = await transaction.ExecuteAsync(async writes =>
        {
            async Task<LabAskResult> Finish(LabAskState state, string? reason, LabOverlayRecord? overlay = null)
            {
                writes.Runtime.ProviderResults.Remove(input.RequestId);
                var reservation = writes.Runtime.UsageReservations.GetValueOrDefault(input.RequestId);
                var done = dispatched with { State = state, ModelRoute = route, Paid = reservation is null || reservation.ActualUsd is null or > 0m,
                    ReservationId = reservation?.Id, Reason = Bound(reason), CompletedAt = clock.GetUtcNow(), OverlayId = overlay?.Id };
                await writes.SaveLabAskRequestAsync(done);
                return new LabAskResult(done.RequestId, done.State, done.Reason, overlay is null ? null : LabNoteService.View(overlay));
            }
            var notebook = await writes.ReadLabNotebookAsync(OwnerScope, notebookId);
            if (notebook is not { DeletedAt: null } || notebook.Incarnation != input.Incarnation)
                return await Finish(LabAskState.Discarded, "The notebook was deleted during the question.");
            // ADR50-3: a save during the call means the answer is about a drawing that no longer exists; it is discarded, not kept stale.
            if (notebook.Revision != input.Revision) return await Finish(LabAskState.Discarded, "Your drawing changed during the question.");
            var notes = await writes.ListLabOverlaysAsync(OwnerScope, notebookId);
            if (notes.Count(x => x.Status == LabOverlayStatus.Proposed) >= LabAskLimits.ProposedPerNotebook || notes.Count >= LabAskLimits.OverlaysPerNotebook)
                return await Finish(LabAskState.Discarded, "The note limit was reached during the question.");
            if (reply.Length is 0 or > LabAskLimits.NoteMax || !LabDerivationChecks.PlainText(reply))
                return await Finish(LabAskState.Discarded, "The answer wasn't a short plain-text note and was not kept.");
            var now = clock.GetUtcNow();
            var note = new LabOverlayRecord(OwnerScope, Guid.NewGuid(), notebookId, input.Incarnation, input.RequestId, input.Revision, reply,
                input.Anchor, LabOverlayStatus.Proposed, 1, false, now, now);
            await writes.AddLabOverlayAsync(note);
            return await Finish(LabAskState.Stored, null, note);
        }, ct);
        return finished;
    }

    /// <summary>Binds a request id to its sorted selection, question and image, so the same id for another question is a conflict.</summary>
    public static string SelectionHash(IReadOnlyList<string> sortedStrokes, string question, byte[] png) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', sortedStrokes.Select(s => s.Length + ":" + s)) + "\n" +
            question.Length + ":" + question + "\n" + Convert.ToHexString(SHA256.HashData(png))))).ToLowerInvariant();

    private static string? Bound(string? text, int max = 300) => text is { } t && t.Length > max ? t[..max] : text;
}
