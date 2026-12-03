using System.Security.Cryptography;
using System.Text;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>
/// What one phone approval is for: the source, the action, the revision the phone saw, and the SHA-256 (hex) of the action's
/// canonical payload, or empty when the action has none.
/// </summary>
public sealed record LabSourcePinTarget(string Key, string Action, long BaseRevision, string PayloadHash);

/// <summary>A one-time challenge handed to the phone. The token is shown once and only its hash is kept.</summary>
public sealed record LabSourcePinChallenge(string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// Proof that the PIN was verified for exactly one target from one device (ADR 0046). It is not owner authority: it carries only
/// the scope <see cref="LabSourcePin.Scope"/>, and the action's own transaction still re-checks the grant, epoch and revision.
/// </summary>
public sealed record LabPhoneStepUp(string DeviceId, string Scope, LabSourcePinTarget Target, long Epoch);

/// <summary>
/// The in-memory one-time challenges (ADR 0046): at most one active per device, valid for two minutes, issuance rate-limited,
/// gone on restart. A challenge is bound to the device, its credential, its Lab grant, the privacy epoch and the target;
/// presenting its token consumes it whatever happens next, so each challenge allows exactly one PIN guess. Challenges are also
/// dropped when the PIN changes, when a grant is revoked, when a device's credential is rotated or revoked, and on erasure.
/// </summary>
public sealed class LabSourcePinChallenges(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan IssueWindow = TimeSpan.FromMinutes(1);
    public const int MaximumIssuesPerWindow = 6, MaximumDevices = 64;

    public sealed record Bound(string CredentialHash, Guid GrantId, long Epoch, LabSourcePinTarget Target, DateTimeOffset ExpiresAt);
    private sealed record Entry(byte[] TokenHash, Bound Bound);

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<DateTimeOffset>> issued = new(StringComparer.Ordinal);

    /// <summary>Issues a challenge, replacing the device's earlier one. Refuses (429) past the rate limit.</summary>
    public LabSourcePinChallenge Issue(string deviceId, string credentialHash, Guid grantId, long epoch, LabSourcePinTarget target)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            // Forget what has expired, so memory stays bounded by the number of devices asking right now.
            foreach (var device in active.Where(x => x.Value.Bound.ExpiresAt <= now).Select(x => x.Key).ToArray()) active.Remove(device);
            foreach (var (device, times) in issued.ToArray())
            {
                while (times.Count > 0 && times.Peek() <= now - IssueWindow) times.Dequeue();
                if (times.Count == 0) issued.Remove(device);
            }
            if (!issued.TryGetValue(deviceId, out var recent))
            {
                Guard.Require(issued.Count < MaximumDevices, 429, "Too many devices are asking for PIN challenges. Try again in a minute.");
                issued[deviceId] = recent = new();
            }
            Guard.Require(recent.Count < MaximumIssuesPerWindow, 429, "Too many PIN challenges. Try again in a minute.");
            recent.Enqueue(now);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var expires = now + Lifetime;
            active[deviceId] = new(Hash(token), new(credentialHash, grantId, epoch, target, expires));
            return new(token, expires);
        }
    }

    /// <summary>
    /// Consumes the device's challenge when the token matches it and returns what it was bound to; null when there is none, the
    /// token is wrong, or it has expired. A matching token is consumed even when expired.
    /// </summary>
    public Bound? Take(string deviceId, string? token)
    {
        var presented = Hash(token is { Length: <= 128 } ? token : "");
        lock (gate)
        {
            if (!active.TryGetValue(deviceId, out var entry) || !CryptographicOperations.FixedTimeEquals(entry.TokenHash, presented)) return null;
            active.Remove(deviceId);
            return entry.Bound.ExpiresAt > clock.GetUtcNow() ? entry.Bound : null;
        }
    }

    /// <summary>Drops every active challenge: the PIN was replaced, switched off or removed, or a grant was revoked.</summary>
    public void Clear() { lock (gate) active.Clear(); }

    /// <summary>Drops one device's active challenge: its credential was rotated or revoked.</summary>
    public void Clear(string deviceId) { lock (gate) active.Remove(deviceId); }

    /// <summary>Whole-Core erasure: drops every challenge and the issue history, so nothing from before the erasure stays in memory.</summary>
    public void ClearAll() { lock (gate) { active.Clear(); issued.Clear(); } }

    public int TrackedDevices { get { lock (gate) return issued.Count; } }

    public int ActiveCount { get { lock (gate) return active.Count; } }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}

/// <summary>
/// ADR 0046 (accepted, option C): the phone's two requests for one approval. A challenge, then the PIN with that challenge.
/// <list type="number">
/// <item>Only a Lab device asks: its current credential, an active Lab grant and its unlocked report are re-checked inside each
/// transaction. The owner in the browser never needs a PIN.</item>
/// <item>A challenge is issued only while a PIN is set, enabled and not locked, and is bound to the device, its credential, its
/// Lab grant, the privacy epoch and the target. A challenge taken under a grant that was later revoked is refused even if the
/// device has been granted access again.</item>
/// <item>Verifying consumes the challenge first, whatever follows, so there is one guess per challenge.</item>
/// <item>The PIN check and its count are one committed transaction. The result is returned from that transaction and any refusal
/// is raised only after it has committed, so a wrong PIN can never roll back its own count.</item>
/// <item>Success yields a <see cref="LabPhoneStepUp"/> for exactly that target. The action's own transaction, which re-checks
/// the grant, epoch, revision and payload, is the caller's.</item>
/// </list>
/// </summary>
public sealed class LabSourcePinVerification(ICoreTransaction transaction, IPrivacyReader privacy, LabNotebookService lab,
    LabSourcePinChallenges challenges, TimeProvider clock)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;

    public async Task<LabSourcePinChallenge> ChallengeAsync(LabActor actor, LabSourcePinTarget target, CancellationToken ct = default)
    {
        RequireDevice(actor); RequireTarget(target);
        var status = await privacy.StatusAsync(ct);
        var gate = await transaction.ExecuteAsync(async writes =>
        {
            var grant = await lab.RequireAuthorityAsync(writes, actor);
            var record = await writes.ReadLabSourcePinAsync(OwnerScope);
            return (Gate: LabSourcePin.Gate(record is null ? null : LabSourcePinService.State(record), clock.GetUtcNow()), record?.LockedUntil, Grant: grant);
        }, ct);
        RequireOpen(gate.Gate, gate.LockedUntil);
        Guard.Require(gate.Grant is not null, 403, "Lab access is not granted to this device.");
        return challenges.Issue(actor.DeviceId!, actor.CredentialHash!, gate.Grant.Value, status.Epoch, target);
    }

    public async Task<LabPhoneStepUp> VerifyAsync(LabActor actor, string? token, string? pin, LabSourcePinTarget target, CancellationToken ct = default)
    {
        RequireDevice(actor); RequireTarget(target);
        // Consumed here, before anything else is looked at: one guess per challenge, right or wrong.
        var bound = challenges.Take(actor.DeviceId!, token);
        Guard.Require(bound is not null, 403, "That PIN challenge is no longer valid. Ask for a new one.");
        var status = await privacy.StatusAsync(ct);
        Guard.Require(bound.CredentialHash == actor.CredentialHash && bound.Epoch == status.Epoch && bound.Target == target, 403,
            "That PIN challenge doesn't match this request. Ask for a new one.");
        // A bounded input: an oversized value is simply a wrong PIN, checked with the same work as any other.
        var candidate = pin is { Length: <= LabSourcePin.MaximumDigits } ? pin : "";
        var outcome = await transaction.ExecuteAsync(async writes =>
        {
            // The grant in force now must be the one the challenge was issued under; otherwise nothing is checked or counted.
            var grant = await lab.RequireAuthorityAsync(writes, actor);
            Guard.Require(grant == bound.GrantId, 403, "That PIN challenge doesn't match this request. Ask for a new one.");
            var record = await writes.ReadLabSourcePinAsync(OwnerScope);
            var now = clock.GetUtcNow();
            var state = record is null ? null : LabSourcePinService.State(record);
            var gate = LabSourcePin.Gate(state, now);
            if (gate != LabSourcePinGate.Open) return (Right: false, Gate: gate, record?.LockedUntil);
            var (right, next) = LabSourcePin.Check(state!, candidate, now);
            await writes.SaveLabSourcePinAsync(LabSourcePinService.Record(next, record!.Revision + 1));
            return (Right: right, Gate: LabSourcePin.Gate(next, now), next.LockedUntil);
        }, ct);
        // The count is committed. Only now may a refusal be raised.
        if (!outcome.Right)
        {
            RequireOpen(outcome.Gate, outcome.LockedUntil);
            throw new DomainException(403, "Wrong PIN.");
        }
        return new(actor.DeviceId!, LabSourcePin.Scope, target, status.Epoch);
    }

    private static void RequireOpen(LabSourcePinGate gate, DateTimeOffset? lockedUntil)
    {
        Guard.Require(gate != LabSourcePinGate.NotSet, 409, "No Lab-sources PIN is set. Set one in the browser.");
        Guard.Require(gate != LabSourcePinGate.Disabled, 409, "Phone approvals are switched off. Turn them on in the browser.");
        Guard.Require(gate != LabSourcePinGate.Locked, 429, $"Too many wrong PINs. Phone approvals are locked until {lockedUntil?.ToUniversalTime():HH:mm} UTC.");
    }

    private static void RequireDevice(LabActor actor) =>
        Guard.Require(actor is { Owner: false, DeviceId.Length: > 0, CredentialHash.Length: > 0 }, 403, "Only a Lab device uses the Lab-sources PIN.");

    private static void RequireTarget(LabSourcePinTarget target)
    {
        Guard.Require(target is { Key.Length: <= 64, Action.Length: <= 40, BaseRevision: >= 0 } && !string.IsNullOrWhiteSpace(target.Key) &&
            !string.IsNullOrWhiteSpace(target.Action), 400, "Say which source action this is for.");
        Guard.Require(target.PayloadHash is { Length: 0 } || target.PayloadHash is { Length: 64 } hash && hash.All(char.IsAsciiHexDigitUpper), 400,
            "The payload hash must be empty or 64 upper-case hex characters.");
    }
}
