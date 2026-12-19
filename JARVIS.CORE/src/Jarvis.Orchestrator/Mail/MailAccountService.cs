using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Mail;

/// <summary>
/// ADR 0094 slice 1: connecting and disconnecting Gmail accounts. No mail is read or stored here, and nothing is sent: the only Google
/// calls are sign-in, the profile address, a token refresh when the owner checks an account, and revocation. The routes in front of
/// every change require owner step-up with the <see cref="ManageScope"/> scope; starting and finishing a sign-in also need an enrolled
/// owner browser, the same one for both.
/// </summary>
public sealed class MailAccountService(ICoreTransaction transaction, IPrivacyReader privacy, TimeProvider clock, IMailGoogleSettings settings,
    IGoogleMailClient google, MailRefreshTokens tokens, MailSignIns signIns, MailAccessTokens access, MailRevocations revocations)
{
    public const string ManageScope = "mail.manage";
    public const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string OwnerScope = MailAccounts.OwnerScope;

    private static Task<IReadOnlyList<MailAccountRecord>> List(ICoreTransactionWrites writes) => writes.ListMailAccountsAsync(OwnerScope);

    public async Task<MailStatusView> StatusAsync(CancellationToken ct)
    {
        var config = settings.Read();
        var accounts = await transaction.ExecuteAsync(List, ct);
        return new(config.Configured, config.Problem, MailLimits.Accounts, accounts.Select(MailAccounts.View).ToArray());
    }

    /// <summary>
    /// Starts a sign-in (ADR 0094 §2 step 1): a random <c>state</c> and PKCE verifier, kept server-side for 10 minutes, single-use, bound
    /// to this browser, the epoch and the label. Returns Google's consent address. Nothing is stored in the database.
    /// </summary>
    public async Task<MailSignInStart> StartAsync(CoreActor? actor, StartMailSignInRequest? request, CancellationToken ct)
    {
        var config = settings.Read().Require();
        var browser = RequireBrowser(actor);
        var label = MailAccounts.Label(request?.Label);
        Guard.Require(tokens.Ready, 503, "Core's protected-record key isn't set up, so Gmail can't be connected.");
        var status = await privacy.StatusAsync(ct); PrivacyContext.RequireWrite(status);
        var state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var expires = clock.GetUtcNow() + MailAccounts.SignInLifetime;
        signIns.Add(new(PrivacyData.Hash(state), verifier, browser.DeviceId!, browser.CredentialHash!, status.Epoch, label, expires));
        var query = new (string Key, string Value)[]
        {
            ("client_id", config.ClientId), ("redirect_uri", config.RedirectUri), ("response_type", "code"),
            ("scope", string.Join(' ', MailAccounts.RequestedScopes)), ("access_type", "offline"), ("prompt", "consent"),
            ("include_granted_scopes", "false"), ("state", state), ("code_challenge", challenge), ("code_challenge_method", "S256"),
        };
        return new(AuthorizationEndpoint + "?" + string.Join('&', query.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value))), expires);
    }

    /// <summary>
    /// Finishes a sign-in (ADR 0094 §2 steps 3–5). The state must be this browser's, unexpired, unused and of the current epoch; it is
    /// used up before the code goes to Google. Without <c>gmail.readonly</c> nothing is connected; without <c>gmail.send</c> the account
    /// connects read-only. The address comes from Gmail's profile. Signing in again to a connected address replaces its token.
    /// </summary>
    public async Task<MailAccountView> CompleteAsync(CoreActor? actor, CompleteMailSignInRequest? request, CancellationToken ct)
    {
        settings.Read().Require();
        var browser = RequireBrowser(actor);
        var code = request?.Code; var state = request?.State;
        Guard.Require(code is { Length: > 0 and <= 2048 } && code.All(c => c is > ' ' and < '\u007f') &&
            state is { Length: 43 } && state.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'), 400, "That Google sign-in reply is incomplete. Start again.");
        var status = await privacy.StatusAsync(ct); PrivacyContext.RequireWrite(status);
        using var epochScope = PrivacyContext.Enter(status.Epoch);
        var signIn = signIns.Take(state!, browser.DeviceId!, browser.CredentialHash!, status.Epoch);
        Guard.Require(tokens.Ready, 503, "Core's protected-record key isn't set up, so Gmail can't be connected.");

        var granted = await google.ExchangeCodeAsync(code!, signIn.CodeVerifier, ct);
        var scopes = MailAccounts.GrantedScopes(granted.Scope);
        // ADR94-2: what Google granted, not what was asked for. The token isn't revoked here: if this Google account is already
        // connected, revoking would also end that connection, and an unkept token is useless to anyone.
        Guard.Require(scopes.Contains(MailAccounts.ReadScope), 400,
            "Gmail wasn't connected: Google didn't give JARVIS permission to read your email. Connect again and leave reading allowed.");
        Guard.Require(granted.RefreshToken is { Length: > 0 }, 502,
            "Google didn't give JARVIS lasting access. Remove JARVIS at https://myaccount.google.com/permissions, then connect again.");
        var profile = await google.ProfileAddressAsync(granted.AccessToken, ct);
        Guard.Require(profile is not null, 502, "Google refused the sign-in it had just given. Try again later.");
        var address = MailAccounts.Address(profile!);

        var isNew = false;
        try
        {
            var saved = await transaction.ExecuteAsync(async writes =>
            {
                var accounts = await List(writes); var now = clock.GetUtcNow();
                var current = accounts.SingleOrDefault(x => x.Provider == MailAccounts.Google && x.Address == address);
                MailAccountRecord record;
                if (current is null)
                {
                    isNew = true; var id = Guid.NewGuid();
                    record = new(OwnerScope, id, MailAccounts.Google, address, signIn.Label, scopes, MailAccounts.Connected, now, now, 1,
                        tokens.Protect(OwnerScope, id, status.Epoch, 1, granted.RefreshToken!));
                }
                else
                {
                    // Signing in again keeps the account. It takes the new label unless another account already has it.
                    var label = accounts.Any(x => x.Id != current.Id && string.Equals(x.Label, signIn.Label, StringComparison.OrdinalIgnoreCase)) ? current.Label : signIn.Label;
                    var revision = current.Revision + 1;
                    record = current with { Label = label, Scopes = scopes, State = MailAccounts.Connected, UpdatedAt = now > current.UpdatedAt ? now : current.UpdatedAt,
                        Revision = revision, Token = tokens.Protect(OwnerScope, current.Id, status.Epoch, revision, granted.RefreshToken!) };
                }
                await writes.SaveMailAccountAsync(record);
                return record;
            }, ct);
            access.Set(saved.Id, saved.Revision, granted.AccessToken, granted.ExpiresInSeconds);
            return MailAccounts.View(saved);
        }
        catch (DomainException) when (isNew)
        {
            // A new mailbox that can't be kept (the limit, or a label in use): its grant is removed at Google, best-effort.
            await revocations.RevokeAsync(granted.RefreshToken);
            throw;
        }
    }

    /// <summary>
    /// Checks an account with Google: a fresh access token (refreshed only when the one in memory is missing or old) and the profile
    /// address. When Google refuses the stored sign-in (<c>invalid_grant</c>), the account is marked "sign in again" and its token removed.
    /// </summary>
    public async Task<MailAccountView> CheckAsync(Guid id, CancellationToken ct)
    {
        settings.Read().Require();
        var status = await privacy.StatusAsync(ct); PrivacyContext.RequireWrite(status);
        using var epochScope = PrivacyContext.Enter(status.Epoch);
        var account = await ReadAsync(id, ct);
        if (account.State != MailAccounts.Connected) return MailAccounts.View(account);
        var token = access.Get(account.Id, account.Revision);
        if (token is not null)
        {
            // E421-1: an access token held in memory can be refused early (the owner removed JARVIS at Google, or it expired sooner).
            // A 401 drops it and falls through to one refresh, so a revoked sign-in shows "sign in again" at once.
            if (await google.ProfileAddressAsync(token, ct) is { } held) { _ = MailAccounts.Address(held); return MailAccounts.View(account); }
            access.Remove(account.Id); token = null;
        }
        {
            string refresh;
            try { refresh = tokens.Unprotect(account, status.Epoch); }
            catch (DomainException error) when (error.StatusCode == 409) { return MailAccounts.View(await SignInAgainAsync(account, ct)); }
            var refreshed = await google.RefreshAsync(refresh, ct);
            if (refreshed is null) return MailAccounts.View(await SignInAgainAsync(account, ct));
            if (refreshed.RefreshToken is { Length: > 0 } rotated && rotated != refresh)
                account = await transaction.ExecuteAsync(async writes =>
                {
                    var current = (await List(writes)).SingleOrDefault(x => x.Id == account.Id);
                    Guard.Require(current?.Revision == account.Revision, 409, "That Gmail account changed. Reload and try again.");
                    var revision = current!.Revision + 1;
                    var next = current with { Revision = revision, UpdatedAt = clock.GetUtcNow() > current.UpdatedAt ? clock.GetUtcNow() : current.UpdatedAt,
                        Token = tokens.Protect(OwnerScope, current.Id, status.Epoch, revision, rotated) };
                    await writes.SaveMailAccountAsync(next); return next;
                }, ct);
            access.Set(account.Id, account.Revision, refreshed.AccessToken, refreshed.ExpiresInSeconds);
            token = refreshed.AccessToken;
        }
        var address = await google.ProfileAddressAsync(token, ct);
        if (address is null) { access.Remove(account.Id); throw new DomainException(502, "Google refused a sign-in it had just renewed. Try again later."); }
        _ = MailAccounts.Address(address);
        return MailAccounts.View(account);
    }

    /// <summary>
    /// Disconnects an account (ADR 0094 §1): first, in one transaction, the refresh token is read and the account and its token are
    /// deleted; then, after the commit, Google is asked once to revoke it. The local delete never waits on Google or fails because of
    /// it; the receipt says whether Google confirmed.
    /// </summary>
    public async Task<MailDisconnectResult> DisconnectAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        var status = await privacy.StatusAsync(ct); PrivacyContext.RequireWrite(status);
        using var epochScope = PrivacyContext.Enter(status.Epoch);
        var (removed, refresh) = await transaction.ExecuteAsync(async writes =>
        {
            var current = MailAccountStorage.RequireDeletable((await List(writes)).SingleOrDefault(x => x.Id == id), expectedRevision);
            var token = tokens.TryUnprotect(current, status.Epoch);
            await writes.DeleteMailAccountAsync(OwnerScope, id, expectedRevision);
            return (current, token);
        }, ct);
        access.Remove(id);
        var at = clock.GetUtcNow();
        if (removed.Token is null) return new(id, removed.Label, at, "not-needed", null);
        var confirmed = await revocations.RevokeAsync(refresh);
        return new(id, removed.Label, at, confirmed ? "confirmed" : "unconfirmed", confirmed ? null : MailAccounts.AccessAdvice);
    }

    private async Task<MailAccountRecord> ReadAsync(Guid id, CancellationToken ct)
    {
        var account = await transaction.ExecuteAsync(async writes => (await List(writes)).SingleOrDefault(x => x.Id == id), ct);
        Guard.Require(account is not null, 404, "That Gmail account isn't connected.");
        return account!;
    }

    private async Task<MailAccountRecord> SignInAgainAsync(MailAccountRecord seen, CancellationToken ct)
    {
        access.Remove(seen.Id);
        return await transaction.ExecuteAsync(async writes =>
        {
            var current = (await List(writes)).SingleOrDefault(x => x.Id == seen.Id);
            Guard.Require(current is not null, 404, "That Gmail account isn't connected.");
            if (current!.Revision != seen.Revision || current.State != MailAccounts.Connected) return current;
            var next = MailAccounts.SignInAgain(current, clock.GetUtcNow());
            await writes.SaveMailAccountAsync(next); return next;
        }, ct);
    }

    private static CoreActor RequireBrowser(CoreActor? actor)
    {
        Guard.Require(actor is { IsOwnerBrowser: true, DeviceId: not null, CredentialHash: not null }, 403,
            "Connect Gmail from an enrolled owner browser. Enroll this browser under Connections first.");
        return actor!;
    }
}
