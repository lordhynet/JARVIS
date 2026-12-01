using System.Diagnostics;
using System.Text;
using Jarvis.Api.Ingestion;

namespace Jarvis.Tests;

// Page-to-text extraction for fetched learning sources (Phase 0 v1.2 supplement §4.3): readable text only, nothing executable,
// nothing external, bounded output and a content hash for deduplication. Pure; no network.
public sealed class IngestionTextTests
{
    [Fact]
    public void Readable_text_keeps_titles_paragraphs_and_decoded_entities()
    {
        var page = "<!DOCTYPE html><html><head><title>Postmortem &amp; Culture</title><meta charset=utf-8></head><body>" +
                   "<h1>Blameless   postmortems</h1><p>Write them <b>early</b>,<br>share them&nbsp;widely.</p>" +
                   "<ul><li>Owner&#39;s view</li><li>5 &lt; 7</li></ul></body></html>";
        var text = IngestionText.FromHtml(page);
        Assert.Equal("", text.Title);   // the title sits in <head>, which is skipped
        // Blocks are separated by one blank line; <br> is a single line break.
        Assert.Equal("Blameless postmortems\n\nWrite them early ,\nshare them widely.\n\nOwner's view\n\n5 < 7", text.Text);
        Assert.False(text.Truncated);
        var titled = IngestionText.FromHtml("<title>Postmortem &amp; Culture</title><p>Body</p>");
        Assert.Equal("Postmortem & Culture", titled.Title);
        Assert.Equal("Body", titled.Text);
    }

    [Fact]
    public void Scripts_styles_and_embedded_content_never_become_text()
    {
        var page = "<p>Before</p><script>if (a<b) { steal('</p>'); }</script><style>p{color:red}</style>" +
                   "<SCRIPT type=module>alert(1)</SCRIPT ><noscript>enable js</noscript><svg><text>vector</text></svg>" +
                   "<iframe src=\"https://x\">frame</iframe><object>obj</object><template><p>hidden</p></template><p>After</p>";
        var text = IngestionText.FromHtml(page).Text;
        Assert.Equal("Before\n\nAfter", text);
        foreach (var leaked in new[] { "steal", "color", "alert", "enable js", "vector", "frame", "obj", "hidden" })
            Assert.DoesNotContain(leaked, text);
        Assert.Equal("Visible", IngestionText.FromHtml("<p>Visible</p><script>never closed").Text);   // unterminated: the rest is dropped
        Assert.Equal("a\n\nb", IngestionText.FromHtml("<p>a</p><iframe src=x/><p>b</p>").Text);          // self-closing embed
    }

    [Fact]
    public void Attribute_values_never_leak_into_text()
    {
        var text = IngestionText.FromHtml("<a href=\"/x\" title=\"x>y\" onclick='go(\">\")'>Link</a> <img alt=\"a > b\" src=x> done").Text;
        Assert.Equal("Link done", text);
        Assert.DoesNotContain("onclick", text);
        Assert.DoesNotContain("go(", text);
    }

    [Fact]
    public void Comments_declarations_and_cdata_are_dropped_and_a_lone_angle_bracket_stays_text()
    {
        Assert.Equal("kept\n\nalso kept",IngestionText.FromHtml("<!-- secret --><p>kept</p><![CDATA[ raw ]]><?xml version=\"1.0\"?><p>also kept</p>").Text);
        Assert.Equal("open", IngestionText.FromHtml("open<!-- never closed <p>lost</p>").Text);
        Assert.Equal("if a < b then c", IngestionText.FromHtml("if a < b then c").Text);
    }

    [Fact]
    public void Invisible_and_direction_control_characters_are_removed()
    {
        var text = IngestionText.FromHtml("safe​text‮gnirts⁦x⁩ \u0007bell").Text;
        Assert.Equal("safetextgnirtsx bell", text);
    }

    [Fact]
    public void Plain_text_and_charsets_are_decoded_and_byte_order_marks_dropped()
    {
        var plain = IngestionText.FromDocument(Encoding.UTF8.GetBytes("﻿Line one\r\n\r\n\r\nLine two  <b>not a tag</b>"), "text/plain; charset=utf-8");
        Assert.Equal("Line one\n\nLine two <b>not a tag</b>", plain.Text);
        var latin = IngestionText.FromDocument(Encoding.Latin1.GetBytes("<p>café</p>"), "text/html; charset=ISO-8859-1");
        Assert.Equal("café", latin.Text);
        var invalid = IngestionText.FromDocument([0x61, 0xFF, 0x62], "text/html");   // invalid UTF-8 never throws
        Assert.Equal("a�b", invalid.Text);
    }

    [Fact]
    public void The_content_hash_ignores_layout_and_changes_with_content()
    {
        var a = IngestionText.FromHtml("<p>Same   words</p>\n\n<p>here</p>");
        var b = IngestionText.FromHtml("<div>Same words</div><div>here</div>");
        var c = IngestionText.FromHtml("<p>Different words</p><p>here</p>");
        Assert.Equal(a.ContentHash, b.ContentHash);
        Assert.NotEqual(a.ContentHash, c.ContentHash);
        Assert.Equal(64, a.ContentHash.Length);
    }

    [Fact]
    public void Output_is_bounded_and_hostile_markup_is_handled_in_linear_time()
    {
        var big = IngestionText.FromHtml(string.Concat(Enumerable.Repeat("<p>" + new string('x', 1000) + "</p>", 1_200)));
        Assert.True(big.Truncated);
        Assert.Equal(IngestionText.MaxChars, big.Text.Length);
        var timer = Stopwatch.StartNew();
        foreach (var hostile in new[]
                 {
                     string.Concat(Enumerable.Repeat("<a ", 200_000)),
                     string.Concat(Enumerable.Repeat("<", 400_000)),
                     string.Concat(Enumerable.Repeat("<!--", 100_000)),
                     "<a title=\"" + new string('"', 1) + new string('x', 1_000_000),
                     string.Concat(Enumerable.Repeat("<script>", 50_000)),
                 })
            IngestionText.FromHtml(hostile);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), timer.Elapsed.ToString());
    }
}
