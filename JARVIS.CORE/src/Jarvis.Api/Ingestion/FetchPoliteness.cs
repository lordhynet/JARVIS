using System.Globalization;

namespace Jarvis.Api.Ingestion;

/// <summary>
/// Engineering Lab v1.2 §18, Phase 0 v1.2 supplement §4.2: a source's robots.txt rules, as they apply to the JARVIS ingestion
/// fetcher (RFC 9309). The group for our product token is used if present, otherwise the "*" group. Allow and Disallow rules match
/// by prefix with "*" wildcards and a "$" end anchor; the longest matching rule wins and, at equal length, Allow wins. A robots.txt
/// that can't be read safely is treated as "disallow everything" (fail closed), except that a missing one (404) allows.
/// </summary>
public sealed class RobotsRules
{
    public const string ProductToken = "jarvis-ingestion";
    public const int MaxBytes = 500 * 1024;   // RFC 9309: crawlers should parse at least 500 KiB; larger is refused here

    private readonly List<(bool Allow, string Pattern)> rules;
    private RobotsRules(List<(bool, string)> rules) => this.rules = rules;

    public static RobotsRules AllowAll { get; } = new([]);
    public static RobotsRules DisallowAll { get; } = new([(false, "/")]);

    /// <summary>Rules for a fetch of robots.txt that answered <paramref name="status"/> with <paramref name="body"/>.</summary>
    public static RobotsRules FromResponse(int status, string? body)
    {
        if (status is >= 400 and < 500) return AllowAll;           // no robots.txt: nothing is disallowed
        if (status is < 200 or > 299 || body is null) return DisallowAll;   // unreachable or server error: fail closed
        return Parse(body);
    }

    public static RobotsRules Parse(string body)
    {
        // POLITE1: the limit is in UTF-8 bytes, and an optional leading byte-order mark is ignored (RFC 9309 §2.3).
        if (System.Text.Encoding.UTF8.GetByteCount(body) > MaxBytes) return DisallowAll;
        if (body.Length > 0 && body[0] == (char)0xFEFF) body = body[1..];
        var groups = new List<(List<string> Agents, List<(bool, string)> Rules)>();
        List<string>? agents = null; List<(bool, string)>? current = null; var lastWasAgent = false;
        foreach (var rawLine in body.Split('\n'))
        {
            var line = rawLine;
            var hash = line.IndexOf('#'); if (hash >= 0) line = line[..hash];
            var colon = line.IndexOf(':'); if (colon < 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();
            if (key == "user-agent")
            {
                // Consecutive user-agent lines share one group.
                if (!lastWasAgent) { agents = []; current = []; groups.Add((agents, current)); }
                agents!.Add(value.ToLowerInvariant());
                lastWasAgent = true;
                continue;
            }
            lastWasAgent = false;
            if (current is null) continue;                          // rules before any user-agent line are ignored
            if (key == "allow" && value.Length > 0) current.Add((true, value));
            else if (key == "disallow" && value.Length > 0) current.Add((false, value));   // an empty Disallow allows everything
        }
        var ours = groups.Where(g => g.Agents.Any(a => a == ProductToken)).SelectMany(g => g.Rules).ToList();
        if (ours.Count > 0 || groups.Any(g => g.Agents.Contains(ProductToken))) return new(ours);
        return new(groups.Where(g => g.Agents.Contains("*")).SelectMany(g => g.Rules).ToList());
    }

    /// <summary>Whether the fetcher may read <paramref name="pathAndQuery"/> (for example "/sre-book/toc/?x=1").</summary>
    public bool Allows(string pathAndQuery)
    {
        if (pathAndQuery == "/robots.txt") return true;
        (bool Allow, int Length)? best = null;
        foreach (var (allow, pattern) in rules)
        {
            if (!Matches(pattern, pathAndQuery)) continue;
            var length = pattern.Length;
            if (best is null || length > best.Value.Length || length == best.Value.Length && allow) best = (allow, length);
        }
        return best?.Allow ?? true;
    }

    // Linear-time matcher for "*" (any run) and a trailing "$" (end of path); everything else matches literally as a prefix.
    private static bool Matches(string pattern, string path)
    {
        var anchored = pattern.EndsWith('$');
        if (anchored) pattern = pattern[..^1];
        var parts = pattern.Split('*');
        var position = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i == 0)
            {
                if (!path.StartsWith(part, StringComparison.Ordinal)) return false;
                position = part.Length;
                continue;
            }
            if (i == parts.Length - 1 && anchored)
                return path.Length - part.Length >= position && path.EndsWith(part, StringComparison.Ordinal);
            var found = path.IndexOf(part, position, StringComparison.Ordinal);
            if (found < 0) return false;
            position = found + part.Length;
        }
        return !anchored || position == path.Length;
    }
}

/// <summary>
/// Per-host politeness for the ingestion fetcher (supplement §4.2): at most one request per host per <see cref="MinimumGap"/>, and a
/// host that answered with Retry-After (429 or 503) isn't asked again until that time. Thread-safe; the clock is injected.
/// </summary>
public sealed class HostPoliteness(TimeProvider clock)
{
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromDays(1);

    private readonly Dictionary<string, DateTimeOffset> nextAllowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    /// <summary>Claims a request slot for <paramref name="host"/>. Returns false, with when to try again, if the host isn't due.</summary>
    public bool TryAcquire(string host, out DateTimeOffset retryAt)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (nextAllowed.TryGetValue(host, out var at) && at > now) { retryAt = at; return false; }
            nextAllowed[host] = now + MinimumGap;
            retryAt = now;
            return true;
        }
    }

    /// <summary>Records a Retry-After from <paramref name="host"/> (seconds or an HTTP date), bounded to one day. Ignored if unreadable.</summary>
    public void RecordRetryAfter(string host, string? retryAfter)
    {
        if (string.IsNullOrWhiteSpace(retryAfter)) return;
        var now = clock.GetUtcNow();
        DateTimeOffset until;
        var trimmed = retryAfter.Trim();
        // POLITE2: a whole number of seconds of any size is honoured; anything beyond the cap is clamped below.
        if (trimmed.Length > 0 && trimmed.All(char.IsAsciiDigit))
        {
            var digits = trimmed.TrimStart('0');
            until = digits.Length > 9 ? now + MaximumRetryAfter
                : now.AddSeconds(digits.Length == 0 ? 0 : int.Parse(digits, CultureInfo.InvariantCulture));
        }
        else if (DateTimeOffset.TryParseExact(retryAfter.Trim(), "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) until = date;
        else return;
        if (until > now + MaximumRetryAfter) until = now + MaximumRetryAfter;
        lock (gate)
        {
            if (!nextAllowed.TryGetValue(host, out var at) || until > at) nextAllowed[host] = until;
        }
    }
}
