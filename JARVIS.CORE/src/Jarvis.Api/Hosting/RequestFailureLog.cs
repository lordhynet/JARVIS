using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Jarvis.Api.Hosting;

/// <summary>
/// Writes one log line for every request Core refuses or cannot complete, whether a handler threw or a middleware answered with a failure
/// status, so a failure can be diagnosed from the server log instead of the owner's screen. Every value in the line comes from a fixed
/// set: the status and its class, Core's code (an identifier written in the source, or "unclassified"), the method, the route template
/// (never the path or query), and the failure kind. No message text is logged: a refusal's wording can name the owner's own data, so it
/// goes only to the owner in the response.
/// </summary>
public static partial class RequestFailureLog
{
    public const string Category = "Jarvis.Api.RequestFailures";
    /// <summary>The kind for a failure status written without an exception, for example a 401 from the key check or a 429 from a limiter.</summary>
    public const string StatusKind = "Status";
    private static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    public static void Write(ILogger logger, HttpContext context, int status, string? code, string kind)
    {
        // Unauthenticated probes and unknown addresses are routine on a reachable server; they stay out of the warning stream.
        var level = status is 401 or 404 ? LogLevel.Information : status >= 500 ? LogLevel.Error : LogLevel.Warning;
        logger.Log(level, "Request refused. Status: {Status}. Class: {Class}. Code: {Code}. Route: {Method} {Route}. Kind: {Kind}.",
            status, Class(status), Code(code), Method(context), Route(context), kind);
    }

    /// <summary>A failure status Core answered without an exception, on an API or routed request. Static files and the page itself are left out.</summary>
    public static bool IsDirectRefusal(HttpContext context) =>
        context.Response.StatusCode >= 400 && (context.Request.Path.StartsWithSegments("/api") || context.GetEndpoint() is RouteEndpoint);

    public static string Route(HttpContext context) =>
        context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } template } ? template : "unrouted";

    internal static string Method(HttpContext context) => Methods.FirstOrDefault(m => HttpMethods.Equals(m, context.Request.Method)) ?? "OTHER";

    internal static string Code(string? code) => code is null ? "none" : CodeShape().IsMatch(code) ? code : "unclassified";

    internal static string Class(int status) => status switch
    {
        400 => "invalid", 401 => "unauthenticated", 403 => "forbidden", 404 => "not_found", 405 => "method_not_allowed", 409 => "conflict",
        410 => "gone", 413 => "too_large", 415 => "unsupported_media", 422 => "unprocessable", 429 => "rate_limited", 502 => "upstream_failed",
        503 => "unavailable", >= 500 => "server_error", _ => "refused",
    };

    [GeneratedRegex(@"^[a-z][a-z0-9_]{0,59}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodeShape();
}
