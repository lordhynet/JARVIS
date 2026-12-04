using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

// The authenticated caller of a Lab request, from Core authentication only (never the request body).
// ReportedLock: the request's single X-Jarvis-Device-Lock value, re-checked at the effect boundary (NB1).
public sealed record LabActor(bool Owner, string? DeviceId, string? CredentialHash, string? ReportedLock = null);

// Engineering Lab notebook storage (ADR 0043). Every mutation runs in one composite transaction, in this order:
// 1. current authority: the owner, or a device whose CURRENT credential holds an active Lab grant, re-read inside this
//    transaction (a preliminary policy check is not proof at effect time); the privacy epoch is fenced by the request's
//    PrivacyContext and the transaction commit;
// 2. replay: an identical retry of an operation returns its original result without mutating again, even if the notebook has
//    since moved on; the same operation ID with different input refuses;
// 3. first-write checks: the notebook is live, the incarnation matches, and the base revision is current (a stale base is a
//    conflict that reports only the current revision, never another write's content).
// Delete is a tombstone: content purged, identity kept, so no late create or save can resurrect it.
public sealed class LabNotebookService(ICoreTransaction transaction, IDeviceGrantStore grants, TimeProvider clock,
    int maximumNotebookRows = LabNotebookService.MaximumNotebookRows, int maximumReceipts = LabNotebookService.MaximumReceipts)
{
    public const string OwnerScope = "owner";
    public const int MaximumTitle = 120;
    public const int MaximumCanvasChars = 2_000_000;
    public const int MaximumNotebooks = 500;
    // NB3: retained metadata is bounded by admission caps, never by pruning. Tombstones are the barrier against recreating
    // removed content and receipts bind every operation ID to its original input, so neither is ever deleted (only a
    // whole-Core erase releases them). New work is refused with a clear full response once either cap is reached; replays
    // of existing operations keep working.
    public const int MaximumNotebookRows = 5000;
    public const int MaximumReceipts = 100_000;

    public Task<LabMutationResult> CreateAsync(LabActor actor, CreateLabNotebookRequest request, CancellationToken ct = default)
    {
        Guard.Require(request.OperationId != Guid.Empty && request.NotebookId != Guid.Empty, 400, "An operation ID and notebook ID are required.");
        var title = Title(request.Title);
        var canvas = Canvas(request.Canvas ?? "{}");
        var fingerprint = Fingerprint(LabMutationKind.Create, request.NotebookId, Guid.Empty, 0, title, canvas);
        return Mutate(actor, request.OperationId, LabMutationKind.Create, request.NotebookId, fingerprint, ct, async (writes, now) =>
        {
            Guard.Require(await writes.ReadLabNotebookAsync(OwnerScope, request.NotebookId) is null, 409,
                "That notebook ID was already used. A new notebook needs a new ID.");
            var headers = await writes.ListLabNotebookHeadersAsync(OwnerScope);
            Guard.Require(headers.Count(x => !x.Deleted) < MaximumNotebooks, 409, "Too many notebooks.");
            Guard.Require(headers.Count < maximumNotebookRows, 409, "Lab notebook storage is full. Erase Lab data before creating more notebooks.");
            var notebook = new LabNotebook(request.NotebookId, OwnerScope, Guid.NewGuid(), 1, title, canvas, Hash(canvas),
                PrivacyContext.Epoch ?? 0, now, now);
            await writes.SaveLabNotebookAsync(notebook);
            return notebook;
        });
    }

    public Task<LabMutationResult> SaveCanvasAsync(LabActor actor, Guid notebookId, SaveLabCanvasRequest request, CancellationToken ct = default)
    {
        Guard.Require(request.OperationId != Guid.Empty && notebookId != Guid.Empty && request.Incarnation != Guid.Empty && request.BaseRevision > 0, 400,
            "An operation ID, notebook, incarnation and base revision are required.");
        var canvas = Canvas(request.Canvas);
        var fingerprint = Fingerprint(LabMutationKind.SaveCanvas, notebookId, request.Incarnation, request.BaseRevision, "", canvas);
        return Mutate(actor, request.OperationId, LabMutationKind.SaveCanvas, notebookId, fingerprint, ct, async (writes, now) =>
        {
            var current = await Live(writes, notebookId, request.Incarnation, request.BaseRevision);
            var saved = current with { Revision = current.Revision + 1, Canvas = canvas, CanvasChecksum = Hash(canvas), UpdatedAt = now };
            await writes.SaveLabNotebookAsync(saved);
            // ADR 0050 §3: the drawing moved on, so notes still proposed against the old revision are stale (accepted ones stay).
            await LabNoteService.MarkStaleAsync(writes, saved, now);
            return saved;
        });
    }

    public Task<LabMutationResult> DeleteAsync(LabActor actor, Guid notebookId, DeleteLabNotebookRequest request, CancellationToken ct = default)
    {
        Guard.Require(request.OperationId != Guid.Empty && notebookId != Guid.Empty && request.Incarnation != Guid.Empty && request.BaseRevision > 0, 400,
            "An operation ID, notebook, incarnation and base revision are required.");
        var fingerprint = Fingerprint(LabMutationKind.Delete, notebookId, request.Incarnation, request.BaseRevision, "", "");
        return Mutate(actor, request.OperationId, LabMutationKind.Delete, notebookId, fingerprint, ct, async (writes, now) =>
        {
            var current = await Live(writes, notebookId, request.Incarnation, request.BaseRevision);
            var tombstone = current with { Revision = current.Revision + 1, Title = "", Canvas = null, CanvasChecksum = "", UpdatedAt = now, DeletedAt = now };
            await writes.SaveLabNotebookAsync(tombstone);
            // ADR 0050 §3: deleting a notebook deletes its AI notes with their text.
            await writes.DeleteLabOverlaysForNotebookAsync(OwnerScope, notebookId);
            return tombstone;
        });
    }

    public Task<IReadOnlyList<LabNotebookSummary>> ListAsync(LabActor actor, CancellationToken ct = default) =>
        transaction.ExecuteAsync<IReadOnlyList<LabNotebookSummary>>(async writes =>
        {
            await RequireAuthorityAsync(writes, actor);
            return (await writes.ListLabNotebookHeadersAsync(OwnerScope)).Where(x => !x.Deleted)
                .Select(x => new LabNotebookSummary(x.Id, x.Incarnation, x.Revision, x.Title, x.UpdatedAt)).ToList();
        }, ct);

    public Task<LabNotebookView> GetAsync(LabActor actor, Guid notebookId, CancellationToken ct = default) =>
        transaction.ExecuteAsync(async writes =>
        {
            await RequireAuthorityAsync(writes, actor);
            var notebook = await writes.ReadLabNotebookAsync(OwnerScope, notebookId);
            Guard.Require(notebook is { DeletedAt: null }, 404, "Notebook not found.");
            return View(notebook!);
        }, ct);

    private Task<LabMutationResult> Mutate(LabActor actor, Guid operationId, LabMutationKind kind, Guid notebookId, string fingerprint,
        CancellationToken ct, Func<ICoreTransactionWrites, DateTimeOffset, Task<LabNotebook>> write) =>
        transaction.ExecuteAsync(async writes =>
        {
            await RequireAuthorityAsync(writes, actor);
            if (await writes.ReadLabReceiptAsync(OwnerScope, operationId) is { } receipt)
            {
                Guard.Require(receipt.Kind == kind && receipt.NotebookId == notebookId && receipt.InputFingerprint == fingerprint, 409,
                    "That operation ID was already used for a different change.");
                // NB2: current tombstone authority before acknowledging. A create or save retry on a deleted notebook refuses;
                // only a delete keeps its terminal acknowledgement.
                Guard.Require(receipt.Kind == LabMutationKind.Delete || await writes.ReadLabNotebookAsync(OwnerScope, receipt.NotebookId) is { DeletedAt: null },
                    410, "This notebook was deleted.");
                return new LabMutationResult(receipt.NotebookId, receipt.Incarnation, receipt.ResultRevision, true);
            }
            // NB5: deletion stays available at capacity. A delete can succeed at most once per notebook (afterwards the
            // tombstone refuses with 410 before any receipt), so terminal delete receipts beyond the cap are bounded by the
            // notebook-row cap: total receipts never exceed maximumReceipts + maximumNotebookRows.
            Guard.Require(kind == LabMutationKind.Delete || await writes.CountLabReceiptsAsync(OwnerScope) < maximumReceipts, 409,
                "Lab change history is full, so new changes can't be saved. Deleting notebooks still works but does not free this space.");
            var now = clock.GetUtcNow();
            var result = await write(writes, now);
            await writes.AddLabReceiptAsync(new LabMutationReceipt(operationId, OwnerScope, result.Id, result.Incarnation, kind, fingerprint, result.Revision, now));
            return new LabMutationResult(result.Id, result.Incarnation, result.Revision, false);
        }, ct);

    private static async Task<LabNotebook> Live(ICoreTransactionWrites writes, Guid notebookId, Guid incarnation, long baseRevision)
    {
        var current = await writes.ReadLabNotebookAsync(OwnerScope, notebookId);
        Guard.Require(current is not null, 404, "Notebook not found.");
        Guard.Require(current!.DeletedAt is null && current.Incarnation == incarnation, 410, "This notebook was deleted.");
        Guard.Require(current.Revision == baseRevision, 409, $"This notebook changed (current revision {current.Revision}). Merge or save as a copy.");
        return current;
    }

    // Effect-time authority, inside the transaction: the device's current credential and an active Lab grant bound to it.
    // Returns the id of that grant, or null for the owner.
    public async Task<Guid?> RequireAuthorityAsync(ICoreTransactionWrites writes, LabActor actor)
    {
        if (actor.Owner) return null;
        var now = clock.GetUtcNow();
        // NB1: the request's explicit unlocked report, and no current same-device lease reporting it locked, re-checked here
        // against transactional state (a lock committed after the policy check refuses the effect).
        Guard.Require(actor.ReportedLock == LabProtocol.Unlocked && !(writes.Runtime.AudioLease is { } lease && lease.DeviceId == actor.DeviceId &&
            lease.ExpiresAt > now && lease.Locked), 403, "Unlock this device to use the Lab.");
        Guard.Require(actor is { DeviceId: { Length: > 0 } device, CredentialHash: { Length: > 0 } credential } &&
            writes.Runtime.DeviceCredentials.TryGetValue(device, out var current) && !current.Revoked && current.SecretHash == credential &&
            writes.Runtime.Devices.TryGetValue(device, out var registered) && registered.CapabilitiesVerified &&
            registered.Registration.Kind == DeviceKind.AndroidCompanion, 403, "Lab access is not granted to this device.");
        var grant = await grants.FindActiveAsync(actor.DeviceId!, LabAccess.CapabilityId, LabAccess.CapabilityVersion, actor.CredentialHash!, now);
        Guard.Require(grant is not null && await writes.ReadDeviceGrantAsync(grant.Id) is { RevokedAt: null } locked && locked.ExpiresAt > now &&
            locked.CredentialHash == actor.CredentialHash && locked.DeviceId == actor.DeviceId, 403, "Lab access is not granted to this device.");
        return grant!.Id;
    }

    public static LabNotebookView View(LabNotebook n) => new(n.Id, n.Incarnation, n.Revision, n.Title, n.Canvas, n.CanvasChecksum, n.UpdatedAt);

    private static string Title(string? title)
    {
        var value = (title ?? "").Trim();
        Guard.Require(value.Length is > 0 and <= MaximumTitle && !value.Any(char.IsControl), 400, "A notebook title of 1 to 120 characters is required.");
        return value;
    }

    // Bounded vector JSON object from the app. Core stores it verbatim and never interprets or executes it.
    private static string Canvas(string canvas)
    {
        Guard.Require(canvas is { Length: > 0 and <= MaximumCanvasChars }, 400, "The canvas is missing or too large.");
        try
        {
            using var document = JsonDocument.Parse(canvas, new JsonDocumentOptions { MaxDepth = 32 });
            Guard.Require(document.RootElement.ValueKind == JsonValueKind.Object, 400, "The canvas must be a JSON object.");
        }
        catch (JsonException) { throw new DomainException(400, "The canvas must be valid JSON."); }
        return canvas;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Fingerprint(LabMutationKind kind, Guid notebook, Guid incarnation, long baseRevision, string title, string canvas) =>
        Hash($"lab-v1|{(int)kind}|{notebook:N}|{incarnation:N}|{baseRevision}|{title}|{Hash(canvas)}");
}
