using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Mail;

/// <summary>
/// ADR 0094 §1: the refresh token as stored: the <see cref="IProtectedRecordProtector"/> envelope and the privacy epoch it was
/// protected in. The authenticated data binds it to the account id, that epoch and the account revision (see MailRefreshTokens).
/// </summary>
public sealed record MailTokenEnvelope(long Epoch, ProtectedRecordEnvelope Envelope);

/// <summary>
/// ADR 0094 §1: one connected Gmail account as storage holds it. <c>Address</c> is lower-cased and came from Google's profile response;
/// <c>Scopes</c> are the known Gmail scopes Google's token response granted. A <c>connected</c> account holds a protected refresh token; a
/// <c>needs-sign-in</c> account holds none. Every change advances <c>Revision</c> by one, and the token is protected again (or removed)
/// with it, because the revision is part of the token's authenticated data.
/// </summary>
public sealed record MailAccountRecord(string OwnerScope, Guid Id, string Provider, string Address, string Label, IReadOnlyList<string> Scopes,
    string State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision, MailTokenEnvelope? Token);

/// <summary>ADR 0094 §1–§2: the rules for Gmail accounts. Pure; storage is in the core transaction.</summary>
public static partial class MailAccounts
{
    public const string OwnerScope = "owner";
    public const string Google = "google";
    public const string ReadScope = "https://www.googleapis.com/auth/gmail.readonly";
    public const string SendScope = "https://www.googleapis.com/auth/gmail.send";
    public const string Connected = "connected", NeedsSignIn = "needs-sign-in";
    public const string AccessAdvice = "Google didn't confirm that JARVIS's access was removed. Check https://myaccount.google.com/permissions and remove JARVIS there.";
    public static readonly IReadOnlyList<string> RequestedScopes = [ReadScope, SendScope];
    public static readonly TimeSpan SignInLifetime = TimeSpan.FromMinutes(MailLimits.SignInMinutes);

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} '&._-]*$")]
    private static partial Regex LabelPattern();
    [GeneratedRegex(@"^[^\s@<>()\[\]\\,;:""\p{C}]+@[^\s@<>()\[\]\\,;:""\p{C}]+\.[^\s@<>()\[\]\\,;:""\p{C}]+$")]
    private static partial Regex AddressPattern();

    /// <summary>The label as stored: trimmed, inner spaces collapsed, 1–40 letters, digits, spaces and <c>' &amp; . _ -</c>.</summary>
    public static string Label(string? value)
    {
        var label = Regex.Replace(value?.Trim() ?? "", @"\s+", " ");
        Guard.Require(label.Length is > 0 and <= MailLimits.Label && LabelPattern().IsMatch(label), 400,
            $"Give the account a label of up to {MailLimits.Label} letters, digits or spaces, such as \"personal\" or \"jobs\".");
        return label;
    }

    /// <summary>The address Google's profile returned, lower-cased, or a 502: Core never stores an address it can't read.</summary>
    public static string Address(string? value)
    {
        var address = value?.Trim().ToLowerInvariant() ?? "";
        Guard.Require(address.Length is >= 6 and <= 254 && AddressPattern().IsMatch(address), 502, "Google returned an address JARVIS can't use.");
        return address;
    }

    /// <summary>
    /// The known Gmail scopes in Google's space-separated <c>scope</c> string: what was granted, not what was asked for (ADR94-2).
    /// Unknown scopes are not stored.
    /// </summary>
    public static IReadOnlyList<string> GrantedScopes(string? scope)
    {
        var granted = (scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        return RequestedScopes.Where(granted.Contains).ToArray();
    }

    public static bool CanSend(MailAccountRecord account) => account.State == Connected && account.Scopes.Contains(SendScope, StringComparer.Ordinal);

    /// <summary>A record that breaks a storage rule is refused, so neither store can hold one.</summary>
    public static void RequireValid(MailAccountRecord account)
    {
        Guard.Require(account is not null && account.OwnerScope == OwnerScope && account.Id != Guid.Empty && account.Provider == Google &&
            account.Revision > 0 && account.UpdatedAt >= account.CreatedAt, 400, "That Gmail account record is invalid.");
        Guard.Require(account!.Label == Label(account.Label) && account.Address == Address(account.Address), 400, "That Gmail account record is invalid.");
        Guard.Require(account.Scopes.Contains(ReadScope, StringComparer.Ordinal) && account.Scopes.SequenceEqual(GrantedScopes(string.Join(' ', account.Scopes))),
            400, "That Gmail account record is invalid.");
        Guard.Require(account.State == Connected ? account.Token is not null : account.State == NeedsSignIn && account.Token is null, 400,
            "That Gmail account record is invalid.");
    }

    public static MailAccountView View(MailAccountRecord a) =>
        new(a.Id, a.Provider, a.Label, a.Address, a.Scopes, CanSend(a), a.State, a.CreatedAt, a.UpdatedAt, a.Revision);

    public static MailAccountExport Export(MailAccountRecord a) => new(a.Id, a.Provider, a.Label, a.Address, a.Scopes, a.State, a.CreatedAt, a.UpdatedAt);

    /// <summary>The account once Google refused its stored sign-in: the token is removed, and the owner sees "sign in again".</summary>
    public static MailAccountRecord SignInAgain(MailAccountRecord current, DateTimeOffset at) =>
        current with { State = NeedsSignIn, Token = null, UpdatedAt = at > current.UpdatedAt ? at : current.UpdatedAt, Revision = current.Revision + 1 };
}

/// <summary>ADR 0094 §1: the storage rules both stores share, so the memory store and PostgreSQL can't differ.</summary>
public static class MailAccountStorage
{
    /// <summary>
    /// Refuses a save that breaks a rule. <paramref name="existing"/> holds every account of the owner. A new account needs fewer than
    /// three; the (provider, address) pair and the label (ignoring case) belong to one account only.
    /// </summary>
    public static void RequireSavable(MailAccountRecord account, IReadOnlyCollection<MailAccountRecord> existing)
    {
        MailAccounts.RequireValid(account);
        var current = existing.SingleOrDefault(x => x.Id == account.Id);
        Guard.Require(account.Revision == (current?.Revision ?? 0) + 1, 409, "That Gmail account changed. Reload and try again.");
        Guard.Require(current is null || current.Provider == account.Provider && current.Address == account.Address && current.CreatedAt == account.CreatedAt,
            409, "An account's address can't change.");
        var others = existing.Where(x => x.Id != account.Id).ToArray();
        Guard.Require(!others.Any(x => x.Provider == account.Provider && x.Address == account.Address), 409, "That Gmail account is already connected.");
        Guard.Require(!others.Any(x => string.Equals(x.Label, account.Label, StringComparison.OrdinalIgnoreCase)), 409,
            "Another Gmail account already has that label. Choose another.");
        Guard.Require(current is not null || others.Length < MailLimits.Accounts, 409,
            $"You can connect up to {MailLimits.Accounts} Gmail accounts. Disconnect one first.");
    }

    /// <summary>The account a delete removes, or a 404/409 that says why it can't.</summary>
    public static MailAccountRecord RequireDeletable(MailAccountRecord? current, int expectedRevision)
    {
        Guard.Require(current is not null, 404, "That Gmail account isn't connected.");
        Guard.Require(current!.Revision == expectedRevision, 409, "That Gmail account changed. Reload and try again.");
        return current;
    }
}
