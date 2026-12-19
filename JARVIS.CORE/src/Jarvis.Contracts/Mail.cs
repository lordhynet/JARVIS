namespace Jarvis.Contracts;

/// <summary>ADR 0094 slice 1: the limits of connected Gmail accounts.</summary>
public static class MailLimits
{
    /// <summary>At most three Gmail accounts; Outlook is out of scope.</summary>
    public const int Accounts = 3;
    /// <summary>The label the owner chooses, such as "personal" or "jobs".</summary>
    public const int Label = 40;
    /// <summary>A sign-in started with Google must be finished within this many minutes, once.</summary>
    public const int SignInMinutes = 10;
}

/// <summary>
/// ADR 0094 §1: a connected Gmail account as the owner sees it. The address comes from Google's profile response, never from the
/// browser; the scopes are the ones Google's token response granted. No token is ever part of this view.
/// <c>State</c> is <c>connected</c> or <c>needs-sign-in</c> (Google refused the stored sign-in, for example after 7 days in Testing).
/// <c>CanSend</c> is true only when Google granted <c>gmail.send</c>; sending itself is a later slice.
/// </summary>
public sealed record MailAccountView(Guid Id, string Provider, string Label, string Address, IReadOnlyList<string> Scopes, bool CanSend,
    string State, DateTimeOffset ConnectedAt, DateTimeOffset UpdatedAt, int Revision);

/// <summary>Whether Gmail sign-in is set up on this Core (and if not, why), and the connected accounts.</summary>
public sealed record MailStatusView(bool Configured, string? Problem, int MaxAccounts, IReadOnlyList<MailAccountView> Accounts);

/// <summary>Starts a Google sign-in from an enrolled owner browser, with the label the new account will have.</summary>
public sealed record StartMailSignInRequest(string? Label);

/// <summary>Google's consent address, and when the sign-in it starts stops being accepted.</summary>
public sealed record MailSignInStart(string AuthorizationUrl, DateTimeOffset ExpiresAt);

/// <summary>What Google sent back to the sign-in page: the one-time code and the state Core issued.</summary>
public sealed record CompleteMailSignInRequest(string? Code, string? State);

/// <summary>Disconnects an account, from the revision the owner last saw.</summary>
public sealed record DisconnectMailAccountRequest(int ExpectedRevision);

/// <summary>
/// ADR 0094 §1: the receipt of a disconnect. The local copy is already gone when this is returned. <c>Revocation</c> is
/// <c>confirmed</c> (Google confirmed it removed the access), <c>unconfirmed</c> (it couldn't be confirmed: <c>Advice</c> says what to
/// check) or <c>not-needed</c> (Core held no usable sign-in for it). It holds no mail content and no address.
/// </summary>
public sealed record MailDisconnectResult(Guid AccountId, string Label, DateTimeOffset DisconnectedAt, string Revocation, string? Advice);

/// <summary>ADR 0094 §3: the account metadata that goes with a privacy export. Never a token.</summary>
public sealed record MailAccountExport(Guid Id, string Provider, string Label, string Address, IReadOnlyList<string> Scopes, string State,
    DateTimeOffset ConnectedAt, DateTimeOffset UpdatedAt);
