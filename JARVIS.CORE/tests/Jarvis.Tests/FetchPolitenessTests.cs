using System.Diagnostics;
using Jarvis.Api.Ingestion;

namespace Jarvis.Tests;

// robots.txt rules and per-host politeness for the ingestion fetcher (Phase 0 v1.2 supplement §4.2). Pure; fake clock; no network.
public sealed class FetchPolitenessTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void The_star_group_applies_with_longest_match_and_allow_winning_ties()
    {
        var rules = RobotsRules.Parse("""
            # comment
            User-agent: *
            Disallow: /private/
            Allow: /private/public/
            Disallow: /*.pdf$
            Disallow: /search
            Allow: /search$
            Disallow:
            """);
        Assert.True(rules.Allows("/sre-book/toc/"));
        Assert.False(rules.Allows("/private/notes"));
        Assert.True(rules.Allows("/private/public/page"));           // the longer Allow wins
        Assert.False(rules.Allows("/files/report.pdf"));
        Assert.True(rules.Allows("/files/report.pdf?x=1"));          // "$" anchors to the end
        Assert.False(rules.Allows("/search?q=x"));
        Assert.True(rules.Allows("/search"));                        // equal length: Allow wins
        Assert.True(rules.Allows("/robots.txt"));                    // robots.txt itself is always readable
        // A genuine tie (equal-length Allow and Disallow): Allow wins, whichever order they're written in.
        Assert.True(RobotsRules.Parse("User-agent: *\nDisallow: /page\nAllow: /page\n").Allows("/page/1"));
        Assert.True(RobotsRules.Parse("User-agent: *\nAllow: /page\nDisallow: /page\n").Allows("/page/1"));
    }

    [Fact]
    public void Our_own_group_takes_precedence_over_the_star_group()
    {
        var ours = RobotsRules.Parse("User-agent: *\nDisallow: /\n\nUser-agent: Googlebot\nUser-agent: JARVIS-Ingestion\nDisallow: /drafts/\n");
        Assert.True(ours.Allows("/sre-book/"));                      // the star group's "Disallow: /" doesn't apply to us
        Assert.False(ours.Allows("/drafts/x"));
        var emptyOurs = RobotsRules.Parse("User-agent: *\nDisallow: /\n\nUser-agent: jarvis-ingestion\n");
        Assert.True(emptyOurs.Allows("/anything"));                  // our group exists with no rules: everything allowed
        var others = RobotsRules.Parse("User-agent: Googlebot\nDisallow: /\n");
        Assert.True(others.Allows("/anything"));                     // no group for us or "*": nothing disallowed
        var rulesBeforeAgent = RobotsRules.Parse("Disallow: /\nUser-agent: *\nAllow: /\n");
        Assert.True(rulesBeforeAgent.Allows("/x"));                  // rules before any user-agent line are ignored
    }

    [Fact]
    public void Unreadable_or_unavailable_robots_fails_closed_but_a_missing_one_allows()
    {
        Assert.True(RobotsRules.FromResponse(404, null).Allows("/x"));
        Assert.True(RobotsRules.FromResponse(410, null).Allows("/x"));
        Assert.False(RobotsRules.FromResponse(503, null).Allows("/x"));
        Assert.False(RobotsRules.FromResponse(500, "User-agent: *\nAllow: /\n").Allows("/x"));
        Assert.False(RobotsRules.FromResponse(200, null).Allows("/x"));
        Assert.False(RobotsRules.Parse("User-agent: *\nAllow: /\n" + new string('#', RobotsRules.MaxBytes)).Allows("/x"));   // oversized
        Assert.True(RobotsRules.FromResponse(200, "User-agent: *\nDisallow: /private\n").Allows("/public"));
    }

    [Fact]
    public void Hostile_patterns_are_matched_in_linear_time()
    {
        var body = "User-agent: *\n" + string.Concat(Enumerable.Range(0, 2_000).Select(i => $"Disallow: /{new string('*', 50)}a{i}$\n"));
        var rules = RobotsRules.Parse(body);
        var timer = Stopwatch.StartNew();
        Assert.True(rules.Allows("/" + new string('a', 10_000) + "b"));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), timer.Elapsed.ToString());
    }

    [Fact]
    public void Each_host_gets_one_request_per_gap_and_Retry_After_is_honoured()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 1, 22, 0, 0, TimeSpan.Zero));
        var polite = new HostPoliteness(clock);
        Assert.True(polite.TryAcquire("sre.google", out _));
        Assert.False(polite.TryAcquire("SRE.GOOGLE", out var retryAt));         // host names compare case-insensitively
        Assert.Equal(clock.Now + HostPoliteness.MinimumGap, retryAt);
        Assert.True(polite.TryAcquire("docs.example.org", out _));             // other hosts are independent
        clock.Now += HostPoliteness.MinimumGap;
        Assert.True(polite.TryAcquire("sre.google", out _));

        polite.RecordRetryAfter("sre.google", "120");                          // seconds
        clock.Now += TimeSpan.FromSeconds(60);
        Assert.False(polite.TryAcquire("sre.google", out retryAt));
        clock.Now = retryAt;
        Assert.True(polite.TryAcquire("sre.google", out _));

        polite.RecordRetryAfter("docs.example.org", (clock.Now + TimeSpan.FromHours(2)).ToString("r"));   // HTTP date
        Assert.False(polite.TryAcquire("docs.example.org", out retryAt));
        Assert.Equal(clock.Now + TimeSpan.FromHours(2), retryAt);

        polite.RecordRetryAfter("slow.example.org", "999999999");              // bounded to a day
        Assert.False(polite.TryAcquire("slow.example.org", out retryAt));
        Assert.Equal(clock.Now + HostPoliteness.MaximumRetryAfter, retryAt);

        polite.RecordRetryAfter("odd.example.org", "soon");                    // unreadable: ignored
        polite.RecordRetryAfter("odd.example.org", "-5");
        Assert.True(polite.TryAcquire("odd.example.org", out _));
    }

    // POLITE1: a byte-order mark doesn't hide the first group, and the size limit is in UTF-8 bytes.
    [Fact]
    public void A_byte_order_mark_or_multibyte_padding_never_opens_a_closed_site()
    {
        var bom = ((char)0xFEFF).ToString();
        Assert.False(RobotsRules.Parse(bom + "User-agent: *\r\nDisallow: /\r\n").Allows("/secret"));
        Assert.False(RobotsRules.Parse(bom + "User-agent: jarvis-ingestion\nDisallow: /\n").Allows("/secret"));
        var padded = "User-agent: *\nAllow: /\n#" + new string((char)0xE9, 300_000);   // fewer chars than the limit, more UTF-8 bytes
        Assert.True(padded.Length < RobotsRules.MaxBytes);
        Assert.False(RobotsRules.Parse(padded).Allows("/x"));
    }

    // POLITE2: a Retry-After too large for an int is clamped to the one-day cap, not ignored; leading zeros are still small.
    [Fact]
    public void A_huge_Retry_After_is_clamped_not_ignored()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        var polite = new HostPoliteness(clock);
        polite.RecordRetryAfter("huge.example.org", "3000000000");
        Assert.False(polite.TryAcquire("huge.example.org", out _));
        clock.Now += HostPoliteness.MaximumRetryAfter - TimeSpan.FromSeconds(1);
        Assert.False(polite.TryAcquire("huge.example.org", out _));
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.True(polite.TryAcquire("huge.example.org", out _));
        polite.RecordRetryAfter("zeros.example.org", "00000000000005");
        clock.Now += TimeSpan.FromSeconds(5);
        Assert.True(polite.TryAcquire("zeros.example.org", out _));
    }
}
