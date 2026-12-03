using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>What the owner may see about the Lab-sources PIN. Never the PIN, its hash or its salt.</summary>
public sealed record LabSourcePinStatus(bool Set, bool Enabled, int Failures, DateTimeOffset? LockedUntil, DateTimeOffset? SetAt, LabSourcePinGate Gate);

/// <summary>
/// ADR 0046 (accepted, option C): the owner's management of the Lab-sources PIN, applied to storage. Owner only; a Lab device grant
/// is not owner authority, and the phone can never set, reset or re-enable the PIN. The browser route in front of this requires
/// owner step-up with the scope <see cref="LabSourcePin.ManageScope"/>.
/// <list type="bullet">
/// <item>Setting a PIN replaces any earlier one, clears the wrong-guess count and enables phone approvals. The slow hash is derived
/// before the transaction, so no lock is held during it.</item>
/// <item>Disable, re-enable and remove need a PIN to exist (404 otherwise). Re-enable keeps the PIN and clears the count.</item>
/// <item>Each write advances the stored revision by one inside one Core transaction, so it can never overwrite a counted wrong
/// guess made at the same time; the privacy epoch is fenced by the transaction.</item>
/// </list>
/// Checking a PIN from the phone is not here; it belongs to the challenge and verify step.
/// </summary>
public sealed class LabSourcePinService(ICoreTransaction transaction, IPrivacyReader privacy, TimeProvider clock,
    LabSourcePinChallenges? challenges = null)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;
    private static readonly LabSourcePinStatus NotSet = new(false, false, 0, null, null, LabSourcePinGate.NotSet);

    public async Task<LabSourcePinStatus> StatusAsync(LabActor actor, CancellationToken ct = default)
    {
        RequireOwner(actor);
        var status = await privacy.StatusAsync(ct);
        if (status.Erased)
        {
            Guard.Require(PrivacyContext.Epoch is null || PrivacyContext.Epoch == status.Epoch, 409,
                "This request predates data erasure. Reconnect before continuing.");
            return NotSet;
        }
        return await transaction.ExecuteAsync(async writes => Status(await writes.ReadLabSourcePinAsync(OwnerScope)), ct);
    }

    // A challenge issued before the PIN was replaced, switched off or removed must not outlive that change.
    private async Task<LabSourcePinStatus> ThenClearChallenges(Task<LabSourcePinStatus> change)
    {
        var status = await change; challenges?.Clear(); return status;
    }

    public Task<LabSourcePinStatus> SetAsync(LabActor actor, string? pin, CancellationToken ct = default)
    {
        RequireOwner(actor);
        var problem = LabSourcePin.Problem(pin);
        Guard.Require(problem is null, 400, problem ?? "");
        var created = LabSourcePin.Create(pin!, clock.GetUtcNow());
        return ThenClearChallenges(transaction.ExecuteAsync(async writes =>
        {
            var current = await writes.ReadLabSourcePinAsync(OwnerScope);
            var record = Record(created, (current?.Revision ?? 0) + 1);
            await writes.SaveLabSourcePinAsync(record);
            return Status(record);
        }, ct));
    }

    public Task<LabSourcePinStatus> DisableAsync(LabActor actor, CancellationToken ct = default) =>
        ThenClearChallenges(ChangeAsync(actor, LabSourcePin.Disable, ct));

    public Task<LabSourcePinStatus> ReenableAsync(LabActor actor, CancellationToken ct = default) => ChangeAsync(actor, LabSourcePin.Reenable, ct);

    public Task<LabSourcePinStatus> RemoveAsync(LabActor actor, CancellationToken ct = default)
    {
        RequireOwner(actor);
        return ThenClearChallenges(transaction.ExecuteAsync(async writes =>
        {
            Guard.Require(await writes.ReadLabSourcePinAsync(OwnerScope) is not null, 404, "No Lab-sources PIN is set.");
            await writes.DeleteLabSourcePinAsync(OwnerScope);
            return NotSet;
        }, ct));
    }

    private Task<LabSourcePinStatus> ChangeAsync(LabActor actor, Func<LabSourcePinState, LabSourcePinState> change, CancellationToken ct)
    {
        RequireOwner(actor);
        return transaction.ExecuteAsync(async writes =>
        {
            var current = await writes.ReadLabSourcePinAsync(OwnerScope);
            Guard.Require(current is not null, 404, "No Lab-sources PIN is set.");
            var record = Record(change(State(current)), current.Revision + 1);
            await writes.SaveLabSourcePinAsync(record);
            return Status(record);
        }, ct);
    }

    private static void RequireOwner(LabActor actor) => Guard.Require(actor.Owner, 403, "Only the owner can manage the Lab-sources PIN.");

    public static LabSourcePinState State(LabSourcePinRecord record) =>
        new(record.Hash, record.Salt, record.Iterations, record.Failures, record.LockedUntil, record.Enabled, record.SetAt);

    public static LabSourcePinRecord Record(LabSourcePinState state, long revision) =>
        new(OwnerScope, state.Hash, state.Salt, state.Iterations, state.Failures, state.LockedUntil, state.Enabled, state.SetAt, revision);

    private LabSourcePinStatus Status(LabSourcePinRecord? record) => record is null ? NotSet
        : new(true, record.Enabled, record.Failures, record.LockedUntil, record.SetAt, LabSourcePin.Gate(State(record), clock.GetUtcNow()));
}
