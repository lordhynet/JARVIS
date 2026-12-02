using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Jarvis.Api.Ingestion;

// Engineering Lab v1.2 §18: the bounded fetch transport for approved learning sources (Phase 0 v1.2 supplement §4, approved in
// #88). It fetches only from origins the owner approved in the source registry, connects only to validated public addresses,
// carries no ambient authority, and bounds every response. Everything it returns is untrusted data, never instructions.
// This slice is the transport alone: nothing registers or calls it yet, so there is no live fetch path.

/// <summary>A source-registry entry as the fetcher needs it: one exact origin and whether it is currently approved.</summary>
public sealed record ApprovedOrigin(string Host, int Port, bool Approved);

public enum FetchRefusal
{
    InvalidUrl, NotHttps, UserInfo, Fragment, HostEncoding, NotRegistered, NotApproved, WrongPort, IpLiteral,
    NoAddresses, NonPublicAddress, TooManyRedirects, RedirectWithoutLocation, UnsupportedContentType, TooLarge, TimedOut, HttpError,
}

public sealed class FetchRefusedException(FetchRefusal reason, string detail) : Exception(detail)
{
    public FetchRefusal Reason { get; } = reason;
    /// <summary>The HTTP status, for an HttpError refusal only (robots.txt rules depend on it).</summary>
    public int? Status { get; init; }
}

/// <summary>The response the transport read from one validated address (body already bounded).</summary>
public sealed record IngestionResponse(int Status, string? ContentType, string? Location, byte[] Body, bool Truncated);

/// <summary>A fetched document. <paramref name="ContentType"/> is the bare media type; <paramref name="CharSet"/> is the declared charset, if any.</summary>
public sealed record FetchedDocument(Uri FinalUri, string ContentType, byte[] Body, string Sha256, string? CharSet = null);

public interface IIngestionResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>Sends one GET to exactly <paramref name="pinned"/>, using <paramref name="uri"/>'s host for TLS, reading at most <paramref name="maxBytes"/>.</summary>
public interface IIngestionTransport
{
    Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct);
}

public static partial class IngestionDestination
{
    [GeneratedRegex(@"^https://([^/?#]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Authority();

    /// <summary>Canonicalises <paramref name="url"/> and requires it to be an approved registry origin. Throws on any doubt.</summary>
    public static Uri RequireApproved(string url, IReadOnlyCollection<ApprovedOrigin> registry)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw Refuse(FetchRefusal.InvalidUrl, "Not an absolute URL.");
        if (uri.Scheme != Uri.UriSchemeHttps) throw Refuse(FetchRefusal.NotHttps, "Only https sources can be fetched.");
        if (!string.IsNullOrEmpty(uri.UserInfo) || url.Contains('@', StringComparison.Ordinal) && Authority().Match(url).Groups[1].Value.Contains('@'))
            throw Refuse(FetchRefusal.UserInfo, "URLs with user information are refused.");
        if (url.Contains('#', StringComparison.Ordinal)) throw Refuse(FetchRefusal.Fragment, "URLs with fragments are refused.");
        // The host as written must already be its canonical ASCII form: no percent-encoding, IDN or other text the parser
        // would rewrite, so what the registry approved is exactly what is resolved.
        var authority = Authority().Match(url);
        if (!authority.Success) throw Refuse(FetchRefusal.InvalidUrl, "The URL's authority couldn't be read.");
        var written = authority.Groups[1].Value;
        var writtenHost = written.StartsWith('[') ? written[..(written.IndexOf(']') + 1)] : written.Split(':')[0];
        if (written.Contains('%') || written.Any(c => c > 0x7E) ||
            !string.Equals(writtenHost.Trim('[', ']'), uri.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw Refuse(FetchRefusal.HostEncoding, "The host must be written in its plain canonical form.");
        var host = uri.IdnHost.ToLowerInvariant();
        // FETCH2: an origin is its host and port. Every entry for this exact origin must be approved (a revoked duplicate wins,
        // whatever the order); a registered host on another port is a wrong port.
        var sameHost = registry.Where(o => string.Equals(o.Host, host, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameHost.Count == 0)
        {
            if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) throw Refuse(FetchRefusal.IpLiteral, "IP-address hosts aren't registered sources.");
            throw Refuse(FetchRefusal.NotRegistered, "That origin isn't in the source registry.");
        }
        var origin = sameHost.Where(o => o.Port == uri.Port).ToList();
        if (origin.Count == 0) throw Refuse(FetchRefusal.WrongPort, "That port isn't the registered one.");
        if (!origin.All(o => o.Approved)) throw Refuse(FetchRefusal.NotApproved, "That source isn't currently approved.");
        return uri;
    }

    private static readonly (IPAddress Network, int Prefix)[] DeniedV4 = Parse(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24",
        "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4");

    // IPv6 must be global unicast (2000::/3), which already excludes ::, ::1, ULA fc00::/7 (Tailscale's fd7a:115c:a1e0::/48),
    // link-local, multicast, NAT64 64:ff9b::/96 and every IPv4-mapped or -compatible form. These special blocks inside it are also denied.
    private static readonly (IPAddress Network, int Prefix)[] DeniedV6 = Parse(
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20", "64:ff9b:1::/48");
    private static readonly (IPAddress Network, int Prefix) GlobalUnicastV6 = Parse("2000::/3")[0];

    /// <summary>True only for an address that is globally reachable public unicast.</summary>
    public static bool IsPublicUnicast(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork) return !DeniedV4.Any(n => InRange(address, n));
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (address.IsIPv4MappedToIPv6 || address.ScopeId != 0) return false;
        return InRange(address, GlobalUnicastV6) && !DeniedV6.Any(n => InRange(address, n));
    }

    private static bool InRange(IPAddress address, (IPAddress Network, int Prefix) range)
    {
        var a = address.GetAddressBytes(); var n = range.Network.GetAddressBytes();
        if (a.Length != n.Length) return false;
        var bits = range.Prefix;
        for (var i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            var mask = bits >= 8 ? 0xFF : (byte)(0xFF << (8 - bits));
            if ((a[i] & mask) != (n[i] & mask)) return false;
        }
        return true;
    }

    private static (IPAddress, int)[] Parse(params string[] cidrs) =>
        cidrs.Select(c => c.Split('/')).Select(p => (IPAddress.Parse(p[0]), int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture))).ToArray();

    internal static FetchRefusedException Refuse(FetchRefusal reason, string detail) => new(reason, detail);
}

public sealed class SafeFetcher(IIngestionResolver resolver, IIngestionTransport transport)
{
    public const int MaxRedirects = 3;
    public const long MaxBytes = 5 * 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    internal static readonly string[] AllowedTypes = ["text/html", "text/plain"];

    /// <summary>FETCH3: whether a response's body is worth reading at all (a 2xx answer of an allowed type).</summary>
    internal static bool WantsBody(int status, string? contentType) =>
        status is >= 200 and <= 299 && MediaTypeHeaderValue.TryParse(contentType, out var parsed)
        && parsed.MediaType is { } media && AllowedTypes.Contains(media.ToLowerInvariant());

    /// <summary>
    /// Fetches one approved document. Every hop (the first request and each redirect) is checked from the start: approved origin,
    /// fresh DNS, every answer public, then a connection to exactly the validated address. Refusals happen before any connection.
    /// </summary>
    public async Task<FetchedDocument> FetchAsync(string url, IReadOnlyCollection<ApprovedOrigin> registry, CancellationToken ct = default,
        Action<Uri>? beforeHop = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        try
        {
            var current = url;
            for (var hop = 0; ; hop++)
            {
                var uri = IngestionDestination.RequireApproved(current, registry);
                // PIPE2: the caller's own check for every hop (root, robots.txt), before any DNS lookup or connection; it throws to stop.
                beforeHop?.Invoke(uri);
                var pinned = await ValidatedAddressAsync(uri, deadline.Token);
                var response = await transport.GetAsync(pinned, uri, MaxBytes, deadline.Token);
                if (response.Status is 301 or 302 or 303 or 307 or 308)
                {
                    if (hop >= MaxRedirects) throw IngestionDestination.Refuse(FetchRefusal.TooManyRedirects, "Too many redirects.");
                    if (string.IsNullOrEmpty(response.Location)) throw IngestionDestination.Refuse(FetchRefusal.RedirectWithoutLocation, "A redirect gave no location.");
                    // An absolute target is checked exactly as written; a relative one is resolved against this approved URL. Either
                    // way the next hop goes through every check again.
                    // FETCH1: a location that can't be read as a URL is a typed refusal, never an unhandled exception.
                    if (Uri.TryCreate(response.Location, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
                        current = response.Location;
                    else if (Uri.TryCreate(uri, response.Location, out var resolved))
                        current = resolved.AbsoluteUri;
                    else
                        throw IngestionDestination.Refuse(FetchRefusal.InvalidUrl, "The redirect location isn't a valid URL.");
                    continue;
                }
                if (response.Status is < 200 or > 299) throw new FetchRefusedException(FetchRefusal.HttpError, $"The source answered {response.Status}.") { Status = response.Status };
                if (response.Truncated || response.Body.LongLength > MaxBytes) throw IngestionDestination.Refuse(FetchRefusal.TooLarge, "The document is larger than 5 MB.");
                var type = MediaTypeHeaderValue.TryParse(response.ContentType, out var parsed) ? parsed.MediaType?.ToLowerInvariant() : null;
                if (type is null || !AllowedTypes.Contains(type)) throw IngestionDestination.Refuse(FetchRefusal.UnsupportedContentType, "Only HTML and plain text are fetched.");
                return new FetchedDocument(uri, type, response.Body, Convert.ToHexString(SHA256.HashData(response.Body)).ToLowerInvariant(),
                    string.IsNullOrWhiteSpace(parsed?.CharSet) ? null : parsed.CharSet.Trim().Trim((char)34).ToLowerInvariant());
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw IngestionDestination.Refuse(FetchRefusal.TimedOut, "The source took longer than 15 seconds.");
        }
    }

    // Resolves once for this hop. Mixed answers are refused, not filtered; the connection then goes only to a validated address,
    // so a DNS change after this check can't redirect it.
    private async Task<IPAddress> ValidatedAddressAsync(Uri uri, CancellationToken ct)
    {
        var answers = uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            ? [IPAddress.Parse(uri.IdnHost)]
            : await resolver.ResolveAsync(uri.IdnHost, ct);
        if (answers.Length == 0) throw IngestionDestination.Refuse(FetchRefusal.NoAddresses, "The source's name didn't resolve.");
        if (!answers.All(IngestionDestination.IsPublicUnicast))
            throw IngestionDestination.Refuse(FetchRefusal.NonPublicAddress, "The source resolved to a non-public address.");
        return answers[0];
    }
}

public sealed class SystemIngestionResolver : IIngestionResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}

/// <summary>
/// The production transport: a dedicated handler per request, shared with nothing, that connects to exactly the pinned address
/// (the HTTP stack never resolves names itself), keeps the URL's host for TLS server name and certificate checks, and carries no
/// proxy, cookies, credentials or redirects.
/// </summary>
public sealed class PinnedIngestionTransport : IIngestionTransport
{
    public static SocketsHttpHandler CreateHandler(IPAddress pinned) => new()
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false, Credentials = null, PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.Zero, ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = async (context, token) =>
        {
            var socket = new Socket(pinned.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(new IPEndPoint(pinned, context.DnsEndPoint.Port), token); return new NetworkStream(socket, ownsSocket: true); }
            catch { socket.Dispose(); throw; }
        },
    };

    public async Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct)
    {
        using var client = new HttpClient(CreateHandler(pinned), disposeHandler: true) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("JARVIS-Ingestion/1");
        request.Headers.Accept.ParseAdd("text/html, text/plain;q=0.9");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var type = response.Content.Headers.ContentType?.ToString();
        var location = response.Headers.Location?.OriginalString;
        // FETCH3: redirects, errors and disallowed types are refused on their headers; their bodies are never downloaded.
        if (!SafeFetcher.WantsBody((int)response.StatusCode, type)) return new((int)response.StatusCode, type, location, [], Truncated: false);
        if (response.Content.Headers.ContentLength > maxBytes) return new((int)response.StatusCode, type, location, [], Truncated: true);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes) return new((int)response.StatusCode, type, location, [], Truncated: true);
            buffer.Write(chunk, 0, read);
        }
        return new((int)response.StatusCode, type, location, buffer.ToArray(), Truncated: false);
    }
}
