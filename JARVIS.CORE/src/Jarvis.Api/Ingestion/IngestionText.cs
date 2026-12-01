using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Jarvis.Api.Ingestion;

/// <summary>Readable text extracted from one fetched document, with a hash of the normalised text for deduplication.</summary>
public sealed record ExtractedText(string Title, string Text, string ContentHash, bool Truncated);

/// <summary>
/// Engineering Lab v1.2 §18, Phase 0 v1.2 supplement §4.3: turns fetched HTML or plain text into readable text. A single linear
/// pass over the input (no regular expressions, so no catastrophic backtracking), no script execution, no external entity or
/// resource loading, and a hard bound on the output. The result is untrusted data, never instructions.
/// </summary>
public static class IngestionText
{
    public const int MaxChars = 1_000_000;

    // Content inside these elements is never text: scripts, styles and embedded or templated content.
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
        { "script", "style", "noscript", "template", "iframe", "object", "embed", "svg", "math", "canvas", "head" };
    // These elements start a new line so paragraphs, list items and headings stay apart.
    private static readonly HashSet<string> Breaks = new(StringComparer.Ordinal)
    {
        "p", "br", "div", "li", "ul", "ol", "h1", "h2", "h3", "h4", "h5", "h6", "tr", "table", "section", "article",
        "header", "footer", "blockquote", "pre", "dt", "dd", "hr", "figure", "figcaption", "main", "nav", "aside",
    };

    /// <summary>Decodes <paramref name="body"/> by the content type's charset (UTF-8 unless it names ISO-8859-1/Latin-1 or US-ASCII).</summary>
    public static ExtractedText FromDocument(byte[] body, string contentType)
    {
        var charset = contentType.Split(';').Skip(1).Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))
            ?["charset=".Length..].Trim('"', '\'').ToLowerInvariant();
        var encoding = charset switch
        {
            "iso-8859-1" or "latin1" or "latin-1" => Encoding.Latin1,
            "us-ascii" or "ascii" => Encoding.ASCII,
            _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
        };
        var text = encoding.GetString(body);
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var mediaType = contentType.Split(';')[0].Trim().ToLowerInvariant();
        return mediaType == "text/plain" ? Finish("", text) : FromHtml(text);
    }

    public static ExtractedText FromHtml(string html)
    {
        var output = new StringBuilder(Math.Min(html.Length, MaxChars));
        var title = new StringBuilder();
        var inTitle = false;
        var i = 0;
        while (i < html.Length && output.Length <= MaxChars)
        {
            if (html[i] != '<')
            {
                var end = html.IndexOf('<', i);
                if (end < 0) end = html.Length;
                var chunk = html.AsSpan(i, end - i);
                if (inTitle) title.Append(chunk); else output.Append(chunk);
                i = end;
                continue;
            }
            // Comments and CDATA are skipped whole; an unterminated one ends the document.
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0) { i = SkipPast(html, i + 4, "-->"); continue; }
            if (string.CompareOrdinal(html, i, "<![CDATA[", 0, 9) == 0) { i = SkipPast(html, i + 9, "]]>"); continue; }
            var close = TagEnd(html, i + 1);
            if (close < 0)
            {
                // No '>' follows: an unterminated tag ends the document (its attributes never become text); a lone '<' is text.
                if (i + 1 < html.Length && (char.IsAsciiLetter(html[i + 1]) || html[i + 1] is '/' or '!' or '?')) break;
                output.Append('<'); i++;
                continue;
            }
            var tag = TagName(html, i + 1, close, out var closing);
            if (tag.Length == 0)
            {
                // Not a tag ("a < b" in text, <!DOCTYPE>, <?xml?>): a lone '<' stays text, declarations are dropped.
                if (i + 1 < html.Length && html[i + 1] is not ('!' or '?' or '/')) { output.Append('<'); i++; } else i = close + 1;
                continue;
            }
            i = close + 1;
            if (tag == "title") { inTitle = !closing; continue; }
            if (!closing && Skipped.Contains(tag) && html[close - 1] != '/')
            {
                // Everything up to this element's own closing tag is skipped, whatever it contains ("a<b" in a script, say).
                var end = html.IndexOf("</" + tag, i, StringComparison.OrdinalIgnoreCase);
                if (end < 0) break;
                var after = TagEnd(html, end + 2);
                i = after < 0 ? html.Length : after + 1;
                output.Append(' ');
                continue;
            }
            output.Append(Breaks.Contains(tag) ? '\n' : ' ');
        }
        return Finish(Normalise(WebUtility.HtmlDecode(title.ToString())), WebUtility.HtmlDecode(output.ToString()));
    }

    /// <summary>The '>' that ends a tag starting at <paramref name="from"/>, ignoring any '>' inside quoted attribute values.</summary>
    private static int TagEnd(string html, int from)
    {
        char quote = '\0';
        for (var j = from; j < html.Length; j++)
        {
            var ch = html[j];
            if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
            if (ch is '"' or '\'') quote = ch;
            else if (ch == '>') return j;
            else if (ch == '<' && j > from) return j - 1;          // a new '<' before any '>': treat the earlier one as text
        }
        return -1;
    }

    private static int SkipPast(string html, int from, string terminator)
    {
        var end = html.IndexOf(terminator, from, StringComparison.Ordinal);
        return end < 0 ? html.Length : end + terminator.Length;
    }

    private static string TagName(string html, int start, int end, out bool closing)
    {
        closing = start < end && html[start] == '/';
        var j = closing ? start + 1 : start;
        var from = j;
        while (j < end && (char.IsAsciiLetterOrDigit(html[j]) || html[j] == '-')) j++;
        // A tag name starts with a letter; anything else (like "< 3" in text) isn't a tag.
        return j > from && char.IsAsciiLetter(html[from]) ? html[from..j].ToLowerInvariant() : "";
    }

    private static ExtractedText Finish(string title, string raw)
    {
        var text = Normalise(raw);
        var truncated = text.Length > MaxChars;
        if (truncated) text = text[..MaxChars];
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return new ExtractedText(title, text, hash, truncated);
    }

    /// <summary>Removes control characters, collapses spaces within lines and keeps at most one blank line between paragraphs.</summary>
    private static string Normalise(string raw)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        var blank = 0;
        void EndLine()
        {
            var value = line.ToString().Trim();
            line.Clear();
            if (value.Length == 0) { if (lines.Count > 0 && blank++ == 0) lines.Add(""); return; }
            blank = 0;
            lines.Add(value);
        }
        foreach (var ch in raw)
        {
            if (ch == '\n') { EndLine(); continue; }
            if (ch == '\t' || ch == '\r' || ch == ' ' || char.IsWhiteSpace(ch)) { if (line.Length > 0 && line[^1] != ' ') line.Append(' '); continue; }
            if (char.IsControl(ch) || ch is '​' or '‎' or '‏' or '‪' or '‫' or '‬' or '‭' or '‮' or '⁦' or '⁧' or '⁨' or '⁩')
                continue;                                          // invisible and bidirectional-control characters are dropped
            line.Append(ch);
        }
        EndLine();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines);
    }
}
