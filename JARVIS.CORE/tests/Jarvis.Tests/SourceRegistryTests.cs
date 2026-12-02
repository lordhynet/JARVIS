using Jarvis.Api.Ingestion;
using Jarvis.Orchestrator.Lab;

namespace Jarvis.Tests;

// The source registry's rules (Phase 0 v1.2 supplement §3): link by default; anything more needs approval, a recorded terms check
// and the entry asking for it. Pure; nothing is fetched or enabled.
public sealed class SourceRegistryTests
{
    private const SourceOperation All = SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull | SourceOperation.DeriveExercise;

    private static readonly TermsCheck Terms = new(new Uri("https://example.org/terms"), new DateOnly(2026, 12, 2), "owner",
        "CC BY 4.0", "Footer notice", All, PrivateUseOnly: false);

    private static SourceEntry Entry(SourceState state = SourceState.Approved, SourceOperation requested = All, TermsCheck? terms = null,
        bool neverFetch = false) =>
        new("example-docs", "Example docs", new Uri("https://docs.example.org/"), state, requested, terms ?? Terms, neverFetch);

    [Fact]
    public void Anything_beyond_a_link_needs_approval_terms_and_a_request()
    {
        Assert.Equal(All, SourceRegistryPolicy.Permitted(Entry()));
        Assert.True(SourceRegistryPolicy.MayFetch(Entry()));
        foreach (var state in new[] { SourceState.Proposed, SourceState.Paused })
        {
            Assert.Equal(SourceOperation.Link, SourceRegistryPolicy.Permitted(Entry(state)));
            Assert.False(SourceRegistryPolicy.MayFetch(Entry(state)));
        }
        var noTerms = Entry() with { Terms = null };
        Assert.Equal(SourceOperation.Link, SourceRegistryPolicy.Permitted(noTerms));          // public access isn't a licence
        Assert.False(SourceRegistryPolicy.MayFetch(noTerms));
        // Only what both the terms allow and the entry asks for.
        var narrowTerms = Terms with { Allowed = SourceOperation.Link | SourceOperation.Excerpt };
        Assert.Equal(SourceOperation.Link | SourceOperation.Excerpt, SourceRegistryPolicy.Permitted(Entry(terms: narrowTerms)));
        Assert.Equal(SourceOperation.Link | SourceOperation.StoreFull,
            SourceRegistryPolicy.Permitted(Entry(requested: SourceOperation.Link | SourceOperation.StoreFull)));
        Assert.False(SourceRegistryPolicy.MayFetch(Entry(requested: SourceOperation.Link)));
    }

    [Fact]
    public void Excluded_sources_get_nothing_and_never_fetch_sources_stay_links()
    {
        Assert.Equal(SourceOperation.None, SourceRegistryPolicy.Permitted(Entry(SourceState.Excluded)));
        Assert.False(SourceRegistryPolicy.Allows(Entry(SourceState.Excluded), SourceOperation.Link));
        var neverFetch = Entry(neverFetch: true);
        Assert.Equal(SourceOperation.Link, SourceRegistryPolicy.Permitted(neverFetch));
        Assert.False(SourceRegistryPolicy.MayFetch(neverFetch));
        Assert.True(SourceRegistryPolicy.Allows(neverFetch, SourceOperation.Link));
        Assert.False(SourceRegistryPolicy.Allows(Entry(), SourceOperation.None));
        Assert.False(SourceRegistryPolicy.Allows(Entry(terms: Terms with { Allowed = SourceOperation.Link | SourceOperation.Excerpt }),
            SourceOperation.Excerpt | SourceOperation.StoreFull));                             // a combined request needs every part
    }

    [Theory]
    [InlineData("Example", "https://docs.example.org/")]
    [InlineData("-bad", "https://docs.example.org/")]
    [InlineData("bad-", "https://docs.example.org/")]
    [InlineData("has space", "https://docs.example.org/")]
    [InlineData("", "https://docs.example.org/")]
    [InlineData("ok", "http://docs.example.org/")]
    [InlineData("ok", "https://user@docs.example.org/")]
    [InlineData("ok", "https://docs.example.org/?q=1")]
    [InlineData("ok", "https://docs.example.org/#top")]
    public void Malformed_entries_are_reported(string key, string root)
    {
        var entry = Entry() with { Key = key, Root = new Uri(root) };
        Assert.NotEmpty(SourceRegistryPolicy.Problems(entry));
    }

    [Fact]
    public void A_terms_check_must_be_complete_and_always_allow_linking()
    {
        Assert.Empty(SourceRegistryPolicy.Problems(Entry()));
        foreach (var bad in new[]
                 {
                     Terms with { Reviewer = " " }, Terms with { Licence = "" }, Terms with { Evidence = "" },
                     Terms with { TermsUrl = new Uri("http://example.org/terms") }, Terms with { Allowed = SourceOperation.Excerpt },
                 })
            Assert.NotEmpty(SourceRegistryPolicy.Problems(Entry(terms: bad)));
    }

    [Fact]
    public void A_registry_has_unique_keys_and_roots()
    {
        var a = Entry();
        Assert.Empty(SourceRegistryPolicy.Problems([a]));
        Assert.Contains(SourceRegistryPolicy.Problems([a, a with { Root = new Uri("https://other.example.org/") }]), p => p.Contains("key"));
        Assert.Contains(SourceRegistryPolicy.Problems([a, a with { Key = "other" }]), p => p.Contains("root"));
        Assert.Contains(SourceRegistryPolicy.Problems([a, a with { Key = "other", Root = new Uri("https://DOCS.example.org/") }]), p => p.Contains("root"));
    }

    [Fact]
    public void The_seed_registry_is_well_formed_and_nothing_in_it_is_enabled()
    {
        var seed = SourceRegistrySeed.Entries;
        Assert.Empty(SourceRegistryPolicy.Problems(seed));
        Assert.All(seed, e => Assert.Equal(SourceState.Proposed, e.State));                   // the owner approves each source
        Assert.All(seed, e => Assert.False(SourceRegistryPolicy.MayFetch(e)));
        // Only the 2017 SRE book has a recorded terms check, and it keeps derived material private.
        var book = Assert.Single(seed, e => e.Terms is not null);
        Assert.Equal("google-sre-book", book.Key);
        Assert.True(book.Terms!.PrivateUseOnly);
        Assert.Equal("CC BY-NC-ND 4.0", book.Terms.Licence);
        // Approving it would allow fetching; approving the workbook (terms unconfirmed) would not.
        Assert.True(SourceRegistryPolicy.MayFetch(book with { State = SourceState.Approved }));
        Assert.False(SourceRegistryPolicy.MayFetch(seed.Single(e => e.Key == "google-sre-workbook") with { State = SourceState.Approved }));
        // LeetCode and HackerRank stay links even if approved with terms.
        foreach (var key in new[] { "leetcode", "hackerrank" })
            Assert.Equal(SourceOperation.Link,
                SourceRegistryPolicy.Permitted(seed.Single(e => e.Key == key) with { State = SourceState.Approved, Requested = All, Terms = Terms }));
    }

    // REG1: a malformed entry or an incomplete terms check fails closed to link-only, even when approved.
    [Fact]
    public void A_malformed_approved_entry_is_never_cleared_to_fetch()
    {
        foreach (var bad in new[]
                 {
                     Entry(terms: Terms with { Reviewer = "" }), Entry(terms: Terms with { Licence = " " }),
                     Entry(terms: Terms with { Evidence = "" }), Entry(terms: Terms with { CheckedOn = default }),
                     Entry(terms: Terms with { TermsUrl = new Uri("http://example.org/terms") }),
                     Entry() with { Root = new Uri("http://docs.example.org/") }, Entry() with { Key = "Bad Key" },
                 })
        {
            Assert.NotEmpty(SourceRegistryPolicy.Problems(bad));
            Assert.Equal(SourceOperation.Link, SourceRegistryPolicy.Permitted(bad));
            Assert.False(SourceRegistryPolicy.MayFetch(bad));
        }
        Assert.Contains(SourceRegistryPolicy.Problems(Entry(terms: Terms with { CheckedOn = default })), p => p.Contains("date"));
    }

    // REG1: a relative root is reported, never thrown, when a whole registry is checked.
    [Fact]
    public void A_relative_root_is_reported_not_thrown()
    {
        var relative = Entry() with { Key = "rel", Root = new Uri("/relative", UriKind.Relative) };
        var problems = SourceRegistryPolicy.Problems([Entry(), relative, relative with { Key = "rel-two" }]);
        Assert.Contains(problems, p => p.StartsWith("rel:", StringComparison.Ordinal));
        Assert.False(SourceRegistryPolicy.MayFetch(relative with { State = SourceState.Approved }));
    }
}
