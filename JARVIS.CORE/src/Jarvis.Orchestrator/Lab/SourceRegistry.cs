namespace Jarvis.Orchestrator.Lab;

/// <summary>What JARVIS may do with a source's content (Phase 0 v1.2 supplement §3). Linking is the default and needs no licence.</summary>
[Flags]
public enum SourceOperation
{
    None = 0,
    Link = 1,
    Excerpt = 2,
    StoreFull = 4,
    DeriveExercise = 8,
}

/// <summary>The owner's control over a source: proposed until approved; paused or excluded at any time.</summary>
public enum SourceState { Proposed, Approved, Paused, Excluded }

/// <summary>
/// A recorded terms check (§3): which terms were read, when, by whom, the licence found, the evidence, and the operations it allows.
/// <paramref name="PrivateUseOnly"/> marks licences (such as CC BY-NC-ND) whose derived material must stay owner-private.
/// These are notes, not legal advice.
/// </summary>
public sealed record TermsCheck(Uri TermsUrl, DateOnly CheckedOn, string Reviewer, string Licence, string Evidence,
    SourceOperation Allowed, bool PrivateUseOnly);

/// <summary>
/// One registry entry. <paramref name="Key"/> is a stable lowercase key (CLAUDE.md §5: stable keys, not an enum).
/// <paramref name="NeverFetch"/> marks sources that are only ever linked, whatever else is recorded (LeetCode, HackerRank).
/// </summary>
public sealed record SourceEntry(string Key, string Name, Uri Root, SourceState State, SourceOperation Requested, TermsCheck? Terms,
    bool NeverFetch = false);

/// <summary>
/// The source registry's rules (§3, §18). Pure; nothing here fetches, stores or enables anything.
/// <list type="bullet">
/// <item>An excluded source may not even be linked.</item>
/// <item>Any other source may be linked. Public access is not a licence, so that's all it gets by default.</item>
/// <item>Anything beyond a link needs all three: the owner's approval, a recorded terms check that allows it, and the entry asking
/// for it. A paused or proposed source, or one marked never-fetch, stays link-only.</item>
/// <item>Only a source with a permitted operation beyond linking is ever fetched.</item>
/// </list>
/// </summary>
public static class SourceRegistryPolicy
{
    private const SourceOperation BeyondLink = SourceOperation.Excerpt | SourceOperation.StoreFull | SourceOperation.DeriveExercise;

    public static SourceOperation Permitted(SourceEntry entry)
    {
        if (entry.State == SourceState.Excluded) return SourceOperation.None;
        var permitted = SourceOperation.Link;
        // REG1: a malformed entry or an incomplete terms check fails closed to link-only.
        if (entry.State == SourceState.Approved && entry.Terms is { } terms && !entry.NeverFetch && Problems(entry).Count == 0)
            permitted |= entry.Requested & terms.Allowed & BeyondLink;
        return permitted;
    }

    public static bool Allows(SourceEntry entry, SourceOperation operation) =>
        operation != SourceOperation.None && (Permitted(entry) & operation) == operation;

    /// <summary>Whether the fetcher may retrieve this source at all: only for an operation beyond linking.</summary>
    public static bool MayFetch(SourceEntry entry) => (Permitted(entry) & BeyondLink) != 0;

    /// <summary>Problems that make an entry unusable; empty when it's well formed.</summary>
    public static IReadOnlyList<string> Problems(SourceEntry entry)
    {
        var problems = new List<string>();
        if (entry.Key.Length is 0 or > 64 || !entry.Key.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
            || entry.Key[0] == '-' || entry.Key[^1] == '-')
            problems.Add("The key must be 1 to 64 lowercase letters, digits or inner hyphens.");
        if (string.IsNullOrWhiteSpace(entry.Name)) problems.Add("The source needs a name.");
        if (!PlainHttps(entry.Root)) problems.Add("The root must be a plain https address (no user info, query or fragment).");
        if (entry.Terms is { } terms)
        {
            if (!PlainHttps(terms.TermsUrl)) problems.Add("The terms address must be a plain https address.");
            if (string.IsNullOrWhiteSpace(terms.Reviewer)) problems.Add("A terms check needs its reviewer.");
            if (terms.CheckedOn == default) problems.Add("A terms check needs the date it was made.");
            if (string.IsNullOrWhiteSpace(terms.Licence)) problems.Add("A terms check needs the licence it found.");
            if (string.IsNullOrWhiteSpace(terms.Evidence)) problems.Add("A terms check needs its evidence.");
            if ((terms.Allowed & SourceOperation.Link) == 0) problems.Add("A terms check always allows linking.");
        }
        return problems;
    }

    /// <summary>Checks a whole registry: each entry well formed, keys unique, and no two entries for the same root.</summary>
    public static IReadOnlyList<string> Problems(IReadOnlyCollection<SourceEntry> registry)
    {
        var problems = registry.SelectMany(e => Problems(e).Select(p => $"{e.Key}: {p}")).ToList();
        problems.AddRange(registry.GroupBy(e => e.Key, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: the key is used more than once."));
        // REG1: relative roots are already reported per entry; they're left out of the duplicate check instead of throwing.
        problems.AddRange(registry.Where(e => e.Root.IsAbsoluteUri)
            .GroupBy(e => e.Root.AbsoluteUri, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: more than one entry has this root."));
        return problems;
    }

    private static bool PlainHttps(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}

/// <summary>
/// The seed registry: only the sources whose addresses and terms are recorded in the supplement (§3). Nothing is approved; the
/// owner approves each source. Other §18 candidates are added with their verified addresses when their terms are checked.
/// </summary>
public static class SourceRegistrySeed
{
    private const SourceOperation All = SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull | SourceOperation.DeriveExercise;

    public static IReadOnlyList<SourceEntry> Entries { get; } =
    [
        // Footer independently confirmed on 30 November 2026: CC BY-NC-ND 4.0, so derived material stays owner-private.
        new("google-sre-book", "Site Reliability Engineering (2017)", new Uri("https://sre.google/sre-book/"), SourceState.Proposed, All,
            new TermsCheck(new Uri("https://sre.google/sre-book/"), new DateOnly(2026, 11, 30), "owner", "CC BY-NC-ND 4.0",
                "Footer: \"Copyright © 2017 Google, Inc. Published by O'Reilly Media, Inc. Licensed under CC BY-NC-ND 4.0\"", All,
                PrivateUseOnly: true)),
        // The footer and robots.txt were author-reported, not independently confirmed: no terms check until rechecked.
        new("google-sre-workbook", "The Site Reliability Workbook (2018)", new Uri("https://sre.google/workbook/"), SourceState.Proposed, All, null),
        // No licence notice found: link only.
        new("google-secure-reliable-systems", "Building Secure & Reliable Systems",
            new Uri("https://google.github.io/building-secure-and-reliable-systems/"), SourceState.Proposed, SourceOperation.Link, null),
        // §18: link only, never fetched or copied.
        new("leetcode", "LeetCode", new Uri("https://leetcode.com/"), SourceState.Proposed, SourceOperation.Link, null, NeverFetch: true),
        new("hackerrank", "HackerRank", new Uri("https://www.hackerrank.com/"), SourceState.Proposed, SourceOperation.Link, null, NeverFetch: true),
    ];
}
