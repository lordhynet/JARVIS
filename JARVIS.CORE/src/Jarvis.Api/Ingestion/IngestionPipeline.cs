using Jarvis.Orchestrator.Lab;

namespace Jarvis.Api.Ingestion;

/// <summary>What happened to one ingestion request.</summary>
public enum IngestionOutcome
{
    /// <summary>Fetched, converted to text and framed as untrusted, attributed data.</summary>
    Ingested,
    /// <summary>The registry doesn't currently clear this source for anything beyond linking (§3).</summary>
    NotPermitted,
    /// <summary>The address (or a redirect hop) isn't under the source's registered root.</summary>
    OutsideSource,
    /// <summary>The site's robots.txt disallows this path (or a redirect hop) for our product token.</summary>
    DisallowedByRobots,
    /// <summary>Too soon after the last request to this host; try again at <see cref="IngestionResult.RetryAt"/>.</summary>
    Deferred,
    /// <summary>The bounded fetcher refused (see <see cref="IngestionResult.Refusal"/>).</summary>
    Refused,
}

public sealed record IngestionResult(IngestionOutcome Outcome, string Detail, SourceFrame.Framed? Framed = null, ExtractedText? Text = null,
    Uri? FinalUri = null, DateTimeOffset? RetryAt = null, FetchRefusal? Refusal = null);

/// <summary>
/// Engineering Lab v1.2 §18, Phase 0 v1.2 supplement §3 and §4: one ingestion request, end to end, from the pieces already reviewed.
/// <list type="number">
/// <item>The source is looked up by key in the current registry (stale permission is refused, §4.1); it must be cleared beyond
/// linking (owner approval, a complete terms check, the entry's request).</item>
/// <item>The address must pass the fetcher's own URL checks and sit under the source's registered root, before any I/O.</item>
/// <item>One request slot per host (<see cref="HostPoliteness"/>); a busy host defers instead of waiting.</item>
/// <item>The host's robots.txt (cached for a day when definitive) must allow the path; an unreachable one fails closed.</item>
/// <item>The bounded fetcher may reach only this source's own origin, and every redirect hop is checked against the root and
/// robots.txt before any DNS lookup or connection.</item>
/// <item>The page becomes plain text (in its declared charset), then a fenced, attributed frame. Nothing is stored and no model
/// is called here.</item>
/// </list>
/// The robots.txt fetch and the page fetch share the host's one request slot.
/// </summary>
public sealed class IngestionPipeline(SafeFetcher fetcher, HostPoliteness politeness, TimeProvider clock)
{
    public static readonly TimeSpan RobotsCacheLifetime = TimeSpan.FromDays(1);

    private readonly object gate = new();
    private readonly Dictionary<string, (RobotsRules Rules, DateTimeOffset At)> robotsCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed class HopRefused(IngestionOutcome outcome, Uri hop, string detail) : Exception(detail)
    {
        public IngestionOutcome Outcome { get; } = outcome;
        public Uri Hop { get; } = hop;
    }

    public async Task<IngestionResult> IngestAsync(SourceEntry entry, IReadOnlyCollection<SourceEntry> registry, string url,
        CancellationToken ct = default)
    {
        // PIPE1: the registry decides, not the caller's copy. Exactly one entry must carry this key, and it must be cleared now.
        var matches = registry.Where(e => string.Equals(e.Key, entry.Key, StringComparison.Ordinal)).Take(2).ToList();
        if (matches.Count != 1 || !SourceRegistryPolicy.MayFetch(matches[0]) || matches[0].Terms is not { } terms)
            return new(IngestionOutcome.NotPermitted, "This source isn't currently cleared for fetching; it can only be linked.");
        var source = matches[0];

        // PIPE1: only this source's own origin is reachable, so no redirect can touch another host.
        ApprovedOrigin[] origins = [new(source.Root.IdnHost.ToLowerInvariant(), source.Root.Port, true)];

        // PIPE3: the fetcher's own URL checks (scheme, user info, fragment, host form, origin) and the root, before any I/O.
        Uri uri;
        try { uri = IngestionDestination.RequireApproved(url, origins); }
        catch (FetchRefusedException refused) { return Refusal(refused, "That address isn't inside this source's registered root."); }
        if (!Within(source.Root, uri))
            return new(IngestionOutcome.OutsideSource, "That address isn't inside this source's registered root.");

        if (!politeness.TryAcquire(uri.IdnHost.ToLowerInvariant(), out var retryAt))
            return new(IngestionOutcome.Deferred, "This site was asked very recently; try again later.", RetryAt: retryAt);

        var robots = await RobotsFor(uri, origins, ct);
        if (!robots.Allows(uri.PathAndQuery))
            return new(IngestionOutcome.DisallowedByRobots, "The site's robots.txt doesn't allow this page.");

        FetchedDocument document;
        try
        {
            // PIPE2: every hop is checked against the root and robots.txt before the fetcher looks it up or connects.
            document = await fetcher.FetchAsync(url, origins, ct, hop =>
            {
                if (!Within(source.Root, hop))
                    throw new HopRefused(IngestionOutcome.OutsideSource, hop, "The page redirected outside this source's registered root.");
                if (!robots.Allows(hop.PathAndQuery))
                    throw new HopRefused(IngestionOutcome.DisallowedByRobots, hop, "The site's robots.txt doesn't allow the page it redirected to.");
            });
        }
        catch (HopRefused stopped) { return new(stopped.Outcome, stopped.Message, FinalUri: stopped.Hop); }
        catch (FetchRefusedException refused) { return Refusal(refused, "The page redirected outside this source's registered root."); }

        var final = document.FinalUri;
        // PIPE4: decode in the charset the page declared.
        var contentType = document.CharSet is { Length: > 0 } charset ? $"{document.ContentType}; charset={charset}" : document.ContentType;
        var text = IngestionText.FromDocument(document.Body, contentType);
        var provenance = new SourceProvenance(final, text.Title.Length > 0 ? text.Title : source.Name, clock.GetUtcNow(),
            terms.Licence, text.ContentHash);
        return new(IngestionOutcome.Ingested, "Fetched and framed.", SourceFrame.Build(provenance, text.Text), text, final);
    }

    // An address on another host or port is outside this source; every other refusal keeps its reason.
    private static IngestionResult Refusal(FetchRefusedException refused, string outsideDetail) =>
        refused.Reason is FetchRefusal.NotRegistered or FetchRefusal.WrongPort or FetchRefusal.IpLiteral
            ? new(IngestionOutcome.OutsideSource, outsideDetail)
            : new(IngestionOutcome.Refused, refused.Message, Refusal: refused.Reason);

    /// <summary>Whether <paramref name="uri"/> is an https address on the root's host and port, with a path inside the root's path.</summary>
    public static bool Within(Uri root, Uri uri)
    {
        if (!root.IsAbsoluteUri || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || root.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.Equals(root.IdnHost, uri.IdnHost, StringComparison.OrdinalIgnoreCase) || root.Port != uri.Port) return false;
        if (uri.UserInfo.Length > 0) return false;
        var rootPath = root.AbsolutePath.EndsWith('/') ? root.AbsolutePath : root.AbsolutePath + "/";
        var path = uri.AbsolutePath;
        // Dot segments are already removed by Uri; an encoded slash or dot could still smuggle a different path, so refuse them.
        if (uri.OriginalString.Contains("%2f", StringComparison.OrdinalIgnoreCase) || uri.OriginalString.Contains("%2e", StringComparison.OrdinalIgnoreCase))
            return false;
        return path.StartsWith(rootPath, StringComparison.Ordinal) || path + "/" == rootPath;
    }

    private async Task<RobotsRules> RobotsFor(Uri uri, IReadOnlyCollection<ApprovedOrigin> origins, CancellationToken ct)
    {
        var key = $"{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (robotsCache.TryGetValue(key, out var cached) && now - cached.At < RobotsCacheLifetime && now >= cached.At) return cached.Rules;
        }
        RobotsRules rules;
        var definitive = true;
        try
        {
            var robots = await fetcher.FetchAsync($"https://{uri.IdnHost}:{uri.Port}/robots.txt", origins, ct);
            // RFC 9309: robots.txt is text/plain. Anything else (an HTML error page, say) isn't rules: fail closed, not cached.
            if (robots.ContentType == "text/plain") rules = RobotsRules.FromResponse(200, System.Text.Encoding.UTF8.GetString(robots.Body));
            else { rules = RobotsRules.DisallowAll; definitive = false; }
        }
        catch (FetchRefusedException refused) when (refused.Reason == FetchRefusal.HttpError && refused.Status is { } status)
        {
            rules = RobotsRules.FromResponse(status, null);
            definitive = status is >= 400 and < 500;       // a server error isn't cached: it's retried on the next request
        }
        catch (FetchRefusedException)
        {
            rules = RobotsRules.DisallowAll;                  // unreachable, oversized or unexpected: fail closed, not cached
            definitive = false;
        }
        if (definitive) lock (gate) robotsCache[key] = (rules, now);
        return rules;
    }
}

/// <summary>ADR 0054: notes use the fetcher's own under-root rule for video URLs.</summary>
public sealed class IngestionRootRule : Jarvis.Orchestrator.Lab.ILabSourceRootRule
{
    public bool Within(Uri root, Uri uri) => IngestionPipeline.Within(root, uri);
}
