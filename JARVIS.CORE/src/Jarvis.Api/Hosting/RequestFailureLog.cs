using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Jarvis.Api.Hosting;

/// <summary>
/// Writes one log line for every request Core refuses or cannot complete, so a failure can be diagnosed from the server log
/// instead of the owner's screen. It records only what Core itself chose to say: the status, Core's code, the route template
/// (never the path or query, which can carry private values), the failure kind and Core's own message.
/// </summary>
public static class RequestFailureLog
{
    public const string Category = "Jarvis.Api.RequestFailures";
    public const int MaxMessage = 300;

    public static void Write(ILogger logger, HttpContext context, int status, string? code, string kind, string message)
    {
        // Unauthenticated probes and unknown addresses are routine on a reachable server; they stay out of the warning stream.
        var level = status is 401 or 404 ? LogLevel.Information : status >= 500 ? LogLevel.Error : LogLevel.Warning;
        logger.Log(level, "Request refused. Status: {Status}. Code: {Code}. Route: {Method} {Route}. Kind: {Kind}. Message: {Message}",
            status, code ?? "none", context.Request.Method, Route(context), kind, Shorten(message));
    }

    public static string Route(HttpContext context) =>
        context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } template } ? template : "unrouted";

    internal static string Shorten(string message)
    {
        var text = string.Join(' ', new string(message.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= MaxMessage ? text : text[..(MaxMessage - 1)] + "…";
    }
}
