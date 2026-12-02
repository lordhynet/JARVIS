namespace Jarvis.Api.Ingestion;

/// <summary>What happened to one ingestion request.</summary>
public enum IngestionOutcome
{
    /// <summary>Fetched, converted to text and framed as untrusted, attributed data.</summary>
    Ingested,
    /// <summary>The registry doesn't clear this source for anything beyond linking (§3).</summary>
    NotPermitted,
    /// <summary>The address (or where it redirected) isn't under the source's registered root.</summary>
    OutsideSource,
    /// <summary>The site's robots.txt disallows this path for our product token.</summary>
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
/// <item>The source registry must clear the source beyond linking (owner approval, a complete terms check, the entry's request).</item>
/// <item>The address must be an absolute https URL under the source's registered root (same host and port, path inside the root).</item>
/// <item>One request slot per host (<see cref="HostPoliteness"/>); a busy host defers instead of waiting.</item>
/// <item>The host's robots.txt (cached for a day when definitive) must allow the path; an unreachable one fails closed.</item>
/// <item>The bounded fetcher retrieves the page from approved origins only; where it ends up must still be inside the root and
/// allowed by robots.txt.</item>
/// <item>The page becomes plain text, then a fenced, attributed frame. Nothing is stored and no model is called here.</item>
/// </list>
/// The robots.txt fetch and the page fetch share the host's one request slot.
/// </summary>
public sealed class IngestionPipeline(SafeFetcher fetcher, HostPoliteness politeness, TimeProvider clock)
{
    public static readonly TimeSpan RobotsCacheLifetime = TimeSpan.FromDays(1);

    private readonly object gate = new();
    private readonly Dictionary<string, (RobotsRules Rules, DateTimeOffset At)> robotsCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IngestionResult> IngestAsync(SourceEntry entry, IReadOnlyCollection<SourceEntry> registry, string url,
        CancellationToken ct = default)
    {
        if (!SourceRegistryPolicy.MayFetch(entry) || entry.Terms is null)
            return new(IngestionOutcome.NotPermitted, "This source isn't cleared for fetching; it can only be linked.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Within(entry.Root, uri))
            return new(IngestionOutcome.OutsideSource, "That address isn't inside this source's registered root.");

        // Only sources cleared for fetching are origins the fetcher may reach (redirects included).
        var origins = registry.Where(SourceRegistryPolicy.MayFetch)
            .Select(e => new ApprovedOrigin(e.Root.IdnHost.ToLowerInvariant(), e.Root.Port, true)).Distinct().ToList();

        if (!politeness.TryAcquire(uri.IdnHost.ToLowerInvariant(), out var retryAt))
            return new(IngestionOutcome.Deferred, "This site was asked very recently; try again later.", RetryAt: retryAt);

        var robots = await RobotsFor(uri, origins, ct);
        if (!robots.Allows(uri.PathAndQuery))
            return new(IngestionOutcome.DisallowedByRobots, "The site's robots.txt doesn't allow this page.");

        FetchedDocument document;
        try { document = await fetcher.FetchAsync(uri.AbsoluteUri, origins, ct); }
        catch (FetchRefusedException refused)
        {
            return new(IngestionOutcome.Refused, refused.Message, Refusal: refused.Reason);
        }

        var final = document.FinalUri;
        if (!Within(entry.Root, final))
            return new(IngestionOutcome.OutsideSource, "The page redirected outside this source's registered root.", FinalUri: final);
        if (!robots.Allows(final.PathAndQuery))
            return new(IngestionOutcome.DisallowedByRobots, "The site's robots.txt doesn't allow the page it redirected to.", FinalUri: final);

        var text = IngestionText.FromDocument(document.Body, document.ContentType);
        var provenance = new SourceProvenance(final, text.Title.Length > 0 ? text.Title : entry.Name, clock.GetUtcNow(),
            entry.Terms.Licence, text.ContentHash);
        return new(IngestionOutcome.Ingested, "Fetched and framed.", SourceFrame.Build(provenance, text.Text), text, final);
    }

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
