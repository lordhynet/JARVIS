using System.Collections.Concurrent;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Mail;

/// <summary>
/// ADR 0094 §2: one Google sign-in Core started. The <c>state</c> is kept only as its hash; the PKCE verifier stays in process memory and
/// is never written anywhere. The entry is bound to the enrolled browser that started it (device id and credential hash), the privacy
/// epoch and the label. ToString never shows the verifier.
/// </summary>
public sealed record MailSignIn(string StateHash, string CodeVerifier, string DeviceId, string CredentialHash, long Epoch, string Label, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"MailSignIn {{ DeviceId = {DeviceId}, Epoch = {Epoch}, ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>
/// ADR 0094 §2: sign-ins waiting for Google, held server-side in memory. Each is single-use and expires after 10 minutes; a restart
/// or an erasure forgets them all, and the owner simply starts again. At most <see cref="MaxPending"/> wait at once.
/// </summary>
public sealed class MailSignIns(TimeProvider clock)
{
    public const int MaxPending = 8;
    private readonly object sync = new();
    private readonly Dictionary<string, MailSignIn> pending = new(StringComparer.Ordinal);

    public void Add(MailSignIn signIn)
    {
        lock (sync)
        {
            Prune();
            while (pending.Count >= MaxPending) pending.Remove(pending.MinBy(x => x.Value.ExpiresAt).Key);
            pending[signIn.StateHash] = signIn;
        }
    }

    /// <summary>
    /// Takes the sign-in for this state, once (ADR94-2). It must exist and not have expired or been used (400), must have been started by
    /// the calling browser with the same credential (403, and it stays for that browser), and must belong to the current epoch (409).
    /// </summary>
    public MailSignIn Take(string state, string deviceId, string credentialHash, long epoch)
    {
        var hash = PrivacyData.Hash(state);
        lock (sync)
        {
            Prune();
            Guard.Require(pending.TryGetValue(hash, out var signIn), 400, "This Google sign-in has expired or was already used. Start again.");
            Guard.Require(signIn!.DeviceId == deviceId && signIn.CredentialHash == credentialHash, 403,
                "This Google sign-in was started in another browser. Start again here.");
            pending.Remove(hash);
            Guard.Require(signIn.Epoch == epoch, 409, "Core data was erased after this sign-in started. Start again.");
            return signIn;
        }
    }

    public void Clear() { lock (sync) pending.Clear(); }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        foreach (var key in pending.Where(x => x.Value.ExpiresAt <= now).Select(x => x.Key).ToArray()) pending.Remove(key);
    }
}

/// <summary>
/// ADR 0094 §1: Google access tokens (about an hour) live only here, in process memory. Disconnect, erasure and a restart clear them.
/// Each is tied to the account revision it was issued for, so a token from before a change is never used after it.
/// </summary>
public sealed class MailAccessTokens(TimeProvider clock)
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, (string Token, int Revision, DateTimeOffset ExpiresAt)> tokens = new();

    public void Set(Guid accountId, int revision, string token, int expiresInSeconds) =>
        tokens[accountId] = (token, revision, clock.GetUtcNow().AddSeconds(Math.Clamp(expiresInSeconds, 0, 86_400)));

    public string? Get(Guid accountId, int revision) =>
        tokens.TryGetValue(accountId, out var held) && held.Revision == revision && held.ExpiresAt - Margin > clock.GetUtcNow() ? held.Token : null;

    public void Remove(Guid accountId) => tokens.TryRemove(accountId, out _);
    public void Clear() => tokens.Clear();
    public int Count => tokens.Count;
}

/// <summary>
/// ADR 0094 §1 and §3: best-effort revocation at Google after a local delete has committed. One attempt per token with the client's
/// short timeout; nothing waits on it to delete, and an unconfirmed revocation is reported, never retried silently.
/// </summary>
public sealed class MailRevocations(IGoogleMailClient google)
{
    private const int KeptErasures = 4;
    private readonly ConcurrentDictionary<Guid, (Task<int> Running, int Total, long Sequence)> erasures = new();
    private long sequence;
    /// <summary>How long an erasure reply waits for Google before counting every revocation still running as unconfirmed.</summary>
    public TimeSpan EraseWait { get; init; } = TimeSpan.FromSeconds(15);

    public async Task<bool> RevokeAsync(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        try { return await google.RevokeAsync(token, CancellationToken.None); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Starts revoking the sign-ins an erasure deleted, after its commit. The result (how many couldn't be confirmed) is kept for that
    /// erasure request so its reply can say so.
    /// </summary>
    public void StartErasure(Guid requestId, MailErasureHandoff handoff)
    {
        var tokens = handoff.Tokens; var unreadable = handoff.Unreadable;
        if (tokens.Count == 0 && unreadable == 0) return;
        erasures[requestId] = (Task.Run(async () => unreadable + (await Task.WhenAll(tokens.Select(RevokeAsync))).Count(confirmed => !confirmed)),
            tokens.Count + unreadable, Interlocked.Increment(ref sequence));
        // E421-2: the oldest kept results go first.
        foreach (var old in erasures.Where(x => x.Key != requestId).OrderBy(x => x.Value.Sequence).Take(Math.Max(0, erasures.Count - KeptErasures)).Select(x => x.Key).ToArray())
            erasures.TryRemove(old, out _);
    }

    /// <summary>
    /// How many sign-ins deleted by this erasure Google didn't confirm as revoked; null when it deleted none. When Google hasn't answered
    /// within <see cref="EraseWait"/>, every one of them counts as unconfirmed (E421-2), never as none.
    /// </summary>
    public async Task<int?> UnconfirmedAfterErasureAsync(Guid requestId, CancellationToken ct)
    {
        if (!erasures.TryGetValue(requestId, out var entry)) return null;
        try { return await entry.Running.WaitAsync(EraseWait, ct); }
        catch (TimeoutException) { return entry.Total; }
    }
}

/// <summary>What an erasure read before deleting: the refresh tokens to revoke, and how many couldn't be opened. ToString hides tokens.</summary>
public sealed record MailErasureHandoff(IReadOnlyList<string> Tokens, int Unreadable)
{
    public static readonly MailErasureHandoff None = new([], 0);
    public override string ToString() => $"MailErasureHandoff {{ Tokens = {Tokens.Count}, Unreadable = {Unreadable} }}";
}

/// <summary>
/// ADR 0094 §3: what a privacy erasure does for mail. Inside the erasure's transaction, <see cref="Collect"/> reads the refresh tokens
/// it will need (it never throws, so erasure never fails because of mail); after the commit, <see cref="AfterCommit"/> forgets every
/// access token and waiting sign-in and starts best-effort revocation. Local erasure never waits on Google.
/// </summary>
public sealed class MailErasure(MailRefreshTokens tokens, MailRevocations revocations, MailAccessTokens access, MailSignIns signIns)
{
    /// <summary>A null entry is a stored account that couldn't be read: it counts as an unconfirmed revocation.</summary>
    public MailErasureHandoff Collect(IEnumerable<MailAccountRecord?> accounts, long epoch)
    {
        var all = accounts.ToArray();
        var opened = all.OfType<MailAccountRecord>().Where(x => x.Token is not null).Select(x => tokens.TryUnprotect(x, epoch)).ToArray();
        return new(opened.OfType<string>().ToArray(), opened.Count(x => x is null) + all.Count(x => x is null));
    }

    public void AfterCommit(Guid requestId, MailErasureHandoff handoff)
    {
        access.Clear(); signIns.Clear();
        revocations.StartErasure(requestId, handoff);
    }
}
