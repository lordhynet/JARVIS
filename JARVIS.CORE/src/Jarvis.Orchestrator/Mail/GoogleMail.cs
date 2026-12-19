using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Mail;

/// <summary>
/// ADR 0094 §2: the Google OAuth client set up once by the owner, from private configuration: <c>Mail:Google:ClientId</c>,
/// <c>Mail:Google:ClientSecret</c> and <c>Mail:Google:RedirectUri</c>, the exact URI registered with Google. The redirect must be the
/// browser app's static sign-in page (<c>/mail-callback.html</c>), never an API, over HTTPS or on the loopback address.
/// <c>Problem</c> says why Gmail isn't usable when <c>Configured</c> is false. ToString never shows the secret.
/// </summary>
public sealed record MailGoogleConfig(bool Configured, string? Problem, string ClientId, string ClientSecret, string RedirectUri)
{
    public const string CallbackPath = "/mail-callback.html";
    public const string NotSetUp = "Gmail isn't set up on this Core. Add a Google OAuth client to Core's private settings (Mail:Google).";

    public static MailGoogleConfig From(string? clientId, string? clientSecret, string? redirectUri)
    {
        if (string.IsNullOrWhiteSpace(clientId) && string.IsNullOrWhiteSpace(clientSecret) && string.IsNullOrWhiteSpace(redirectUri))
            return Refused(NotSetUp);
        if (!Text(clientId, 256) || !Text(clientSecret, 256)) return Refused("Gmail is set up wrongly: Mail:Google:ClientId and ClientSecret are both needed.");
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) || uri.AbsolutePath != CallbackPath || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.UserInfo.Length > 0 || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            return Refused($"Gmail is set up wrongly: Mail:Google:RedirectUri must be the HTTPS (or loopback) address of this Core's {CallbackPath}.");
        return new(true, null, clientId!, clientSecret!, uri.AbsoluteUri);
    }

    private static MailGoogleConfig Refused(string problem) => new(false, problem, "", "", "");
    private static bool Text(string? value, int max) => value is { Length: > 0 } && value.Length <= max && value.All(c => c is > ' ' and < '\u007f');

    public MailGoogleConfig Require()
    {
        Guard.Require(Configured, 503, Problem ?? NotSetUp);
        return this;
    }

    public override string ToString() => Configured ? $"MailGoogleConfig {{ ClientId = {ClientId}, RedirectUri = {RedirectUri} }}" : $"MailGoogleConfig {{ {Problem} }}";
}

/// <summary>Reads the Google client configuration as it is now (private settings can be edited while Core runs).</summary>
public interface IMailGoogleSettings
{
    MailGoogleConfig Read();
}

/// <summary>
/// What Google's token endpoint returned. <c>Scope</c> is the granted scope string. ToString never shows a token.
/// </summary>
public sealed record GoogleTokens(string AccessToken, string? RefreshToken, string Scope, int ExpiresInSeconds)
{
    public override string ToString() => $"GoogleTokens {{ Scope = {Scope}, ExpiresInSeconds = {ExpiresInSeconds} }}";
}

/// <summary>
/// ADR 0094 §1–§2: the Google calls slice 1 makes. The implementation uses a named HTTP client with a short timeout and a response size
/// cap; tests use fake handlers and never call Google. Failures are <see cref="DomainException"/>s whose messages hold no token.
/// </summary>
public interface IGoogleMailClient
{
    /// <summary>Exchanges a one-time authorisation code with its PKCE verifier.</summary>
    Task<GoogleTokens> ExchangeCodeAsync(string code, string codeVerifier, CancellationToken ct);
    /// <summary>A fresh access token, or null when Google refuses the refresh token (<c>invalid_grant</c>): the account needs signing in again.</summary>
    Task<GoogleTokens?> RefreshAsync(string refreshToken, CancellationToken ct);
    /// <summary>The mailbox address from Gmail's profile endpoint (<c>users/me/profile</c>), read with the given access token.</summary>
    /// <summary>The mailbox address, or null when Google refuses the access token (HTTP 401).</summary>
    Task<string?> ProfileAddressAsync(string accessToken, CancellationToken ct);
    /// <summary>Asks Google once to revoke a token, with a short timeout. True only when Google confirmed it. Never throws.</summary>
    Task<bool> RevokeAsync(string token, CancellationToken ct);
}
