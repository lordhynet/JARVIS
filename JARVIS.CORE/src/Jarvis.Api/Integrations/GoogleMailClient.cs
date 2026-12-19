using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jarvis.Orchestrator.Mail;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Api.Integrations;

/// <summary>ADR 0094 §2: the Google client configuration, read from private settings on every use.</summary>
public sealed class MailGoogleSettings(IConfiguration config) : IMailGoogleSettings
{
    public const string ClientIdKey = "Mail:Google:ClientId", ClientSecretKey = "Mail:Google:ClientSecret", RedirectUriKey = "Mail:Google:RedirectUri";
    public MailGoogleConfig Read() => MailGoogleConfig.From(config[ClientIdKey], config[ClientSecretKey], config[RedirectUriKey]);
}

/// <summary>
/// ADR 0094 slice 1: Google's OAuth token, revoke and Gmail profile endpoints over the named <see cref="ClientName"/> client (short
/// timeout, capped responses, no redirects, no request logging). Tokens travel only in form bodies and the Authorization header, never
/// in an address, and no message here contains one.
/// </summary>
public sealed class GoogleMailClient(IHttpClientFactory clients, IMailGoogleSettings settings) : IGoogleMailClient
{
    public const string ClientName = "google-mail";
    public const int MaxResponseBytes = 64 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(5);
    public static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");
    public static readonly Uri RevokeEndpoint = new("https://oauth2.googleapis.com/revoke");
    public static readonly Uri ProfileEndpoint = new("https://gmail.googleapis.com/gmail/v1/users/me/profile");
    private const string Unavailable = "Google is unavailable or returned something JARVIS can't use. Try again later.";

    public async Task<GoogleTokens> ExchangeCodeAsync(string code, string codeVerifier, CancellationToken ct)
    {
        var config = settings.Read().Require();
        var (status, json) = await PostAsync(TokenEndpoint, [("code", code), ("client_id", config.ClientId), ("client_secret", config.ClientSecret),
            ("redirect_uri", config.RedirectUri), ("grant_type", "authorization_code"), ("code_verifier", codeVerifier)], ct);
        Guard.Require(!(status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized && Error(json) is "invalid_grant"), 400,
            "Google didn't accept this sign-in. It may have expired or been used already. Start again.");
        Guard.Require(status == HttpStatusCode.OK, 502, Unavailable);
        return Tokens(json);
    }

    public async Task<GoogleTokens?> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var config = settings.Read().Require();
        var (status, json) = await PostAsync(TokenEndpoint, [("client_id", config.ClientId), ("client_secret", config.ClientSecret),
            ("refresh_token", refreshToken), ("grant_type", "refresh_token")], ct);
        if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized && Error(json) is "invalid_grant") return null;
        Guard.Require(status == HttpStatusCode.OK, 502, Unavailable);
        return Tokens(json);
    }

    public async Task<string?> ProfileAddressAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProfileEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var (status, json) = await SendAsync(request, ct);
        if (status == HttpStatusCode.Unauthorized) return null;   // E421-1: a refused access token, told apart from an outage
        Guard.Require(status == HttpStatusCode.OK && json is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("emailAddress", out var address) &&
            address.ValueKind == JsonValueKind.String, 502, Unavailable);
        return json!.Value.GetProperty("emailAddress").GetString()!;
    }

    public async Task<bool> RevokeAsync(string token, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(RevokeTimeout);
        try { return (await PostAsync(RevokeEndpoint, [("token", token)], limit.Token)).Status == HttpStatusCode.OK; }
        catch (DomainException) { return false; }
        catch (OperationCanceledException) { return false; }
    }

    private Task<(HttpStatusCode Status, JsonElement? Json)> PostAsync(Uri endpoint, IEnumerable<(string Key, string Value)> form, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new FormUrlEncodedContent(form.Select(x => KeyValuePair.Create(x.Key, x.Value))) };
        return SendDisposingAsync(request, ct);
    }

    private async Task<(HttpStatusCode, JsonElement?)> SendDisposingAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using (request) return await SendAsync(request, ct);
    }

    private async Task<(HttpStatusCode, JsonElement?)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            Guard.Require(bytes.Length <= MaxResponseBytes, 502, Unavailable);
            JsonElement? json = null;
            if (bytes.Length > 0 && response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                try { json = JsonDocument.Parse(bytes).RootElement.Clone(); } catch (JsonException) { json = null; }
            }
            return (response.StatusCode, json);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new DomainException(502, Unavailable);
        }
    }

    private static string? Error(JsonElement? json) =>
        json is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;

    private static string? Text(JsonElement body, string name, int max) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text.Length <= max ? text : null;

    private static GoogleTokens Tokens(JsonElement? json)
    {
        Guard.Require(json is { ValueKind: JsonValueKind.Object }, 502, Unavailable);
        var body = json!.Value;
        var access = Text(body, "access_token", 4096);
        var type = Text(body, "token_type", 32);
        var expires = body.TryGetProperty("expires_in", out var seconds) && seconds.ValueKind == JsonValueKind.Number && seconds.TryGetInt32(out var value) ? value : 3600;
        Guard.Require(access is not null && string.Equals(type, "Bearer", StringComparison.OrdinalIgnoreCase) && expires is > 0 and <= 86_400, 502, Unavailable);
        var refresh = Text(body, "refresh_token", 4096);
        Guard.Require(refresh is not null || !body.TryGetProperty("refresh_token", out _), 502, Unavailable);
        return new(access!, refresh, Text(body, "scope", 4096) ?? "", expires);
    }
}

/// <summary>In tests, nothing reaches Google unless a test supplies its own fake handler.</summary>
internal sealed class UnconfiguredGoogleTestHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("Configure a fake Google handler for this test.");
}
