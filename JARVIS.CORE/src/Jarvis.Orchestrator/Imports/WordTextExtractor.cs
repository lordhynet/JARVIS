using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Imports;

/// <summary>ADR 0083 limits. The defaults are the approved ones; tests may lower them.</summary>
public sealed record ExtractionLimits(int MaxFileBytes = 2 * 1024 * 1024, int MaxEntries = 200, long MaxInflatedBytes = 20L * 1024 * 1024,
    int MaxRatio = 100, int MaxCharacters = 100_000, int MaxDepth = 256, int ChunkBytes = 16 * 1024, int MaxNodeBytes = 64 * 1024)
{
    public static ExtractionLimits Default { get; } = new();
}

/// <summary>
/// ADR 0083 §2: a cooperative processing budget. Every 16 KB read and every XML node calls <see cref="Check"/>, which enforces the
/// deadline and the request token. It is not an interruption of a blocking call: the reader only ever reads owned memory.
/// </summary>
public sealed class ExtractionBudget(TimeProvider clock, TimeSpan allowance, CancellationToken ct)
{
    public const string TooSlow = "The file took too long to read.";
    private readonly DateTimeOffset deadline = clock.GetUtcNow() + allowance;
    /// <summary>Bytes handed to the parsers so far (inflated bytes for compressed parts).</summary>
    public long Delivered { get; internal set; }
    /// <summary>Where the current reader step started; one step may consume at most <see cref="ExtractionLimits.MaxNodeBytes"/>.</summary>
    internal long StepStart { get; set; }
    public void Check()
    {
        ct.ThrowIfCancellationRequested();
        if (clock.GetUtcNow() > deadline) throw new DomainException(422, TooSlow);
    }
}

/// <summary>
/// ADR 0083 slice 1: reads the text of an ordinary Word (.docx) document from owned memory, with no dependency beyond
/// System.IO.Compression and System.Xml. The package is classified by its declared types (E366-2) before any text is read, and only
/// the main document part supplies text. Nothing is written anywhere; errors carry fixed messages and never file content.
/// </summary>
public static class WordTextExtractor
{
    public const string Unsupported = "Only Word .docx documents are supported.";
    public const string PdfLater = "PDF is not supported yet. Paste the text instead.";
    public const string Unreadable = "The file could not be read.";
    public const string TooLarge = "The file is larger than 2 MB.";
    public const string NoText = "No text found.";
    public const string MainType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    private static readonly string[] OfficeDocumentRelationships =
    [
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument",
        "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument"
    ];
    private static readonly string[] WordNamespaces =
    [
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
        "http://purl.oclc.org/ooxml/wordprocessingml/main"
    ];

    public static ExtractedDocumentText Extract(ReadOnlyMemory<byte> file, ExtractionBudget budget, ExtractionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(budget);
        limits ??= ExtractionLimits.Default;
        Guard.Require(file.Length > 0, 400, "Choose a file to read.");
        Guard.Require(file.Length <= limits.MaxFileBytes, 413, TooLarge);
        var span = file.Span;
        Guard.Require(!span.StartsWith("%PDF-"u8), 415, PdfLater);
        Guard.Require(span.StartsWith("PK\u0003\u0004"u8), 415, Unsupported);
        budget.Check();
        // The entry count comes from the end-of-central-directory record, before ZipArchive parses the directory.
        Guard.Require(DeclaredEntries(span) is int declared && declared <= limits.MaxEntries, 422, Unreadable);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(file.ToArray(), writable: false), ZipArchiveMode.Read);
            budget.Check();
            Guard.Require(archive.Entries.Count <= limits.MaxEntries, 422, Unreadable);
            var inflated = new long[1];
            var main = MainPart(archive, budget, limits, inflated);
            return Text(Open(main, budget, limits, inflated), budget, limits);
        }
        catch (DomainException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is InvalidDataException or XmlException or IOException or NotSupportedException
            or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new DomainException(422, Unreadable);
        }
    }

    /// <summary>The total entry count from the end-of-central-directory record, or null when it is missing or zip64.</summary>
    public static int? DeclaredEntries(ReadOnlySpan<byte> file)
    {
        const int minimum = 22;
        if (file.Length < minimum) return null;
        var start = Math.Max(0, file.Length - minimum - ushort.MaxValue);
        for (var i = file.Length - minimum; i >= start; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(file[i..]) != 0x06054b50) continue;
            var total = BinaryPrimitives.ReadUInt16LittleEndian(file[(i + 10)..]);
            return total == ushort.MaxValue ? null : total;
        }
        return null;
    }

    private static ZipArchiveEntry MainPart(ZipArchive archive, ExtractionBudget budget, ExtractionLimits limits, long[] inflated)
    {
        // No VBA part may be present, whatever the declared types say.
        Guard.Require(!archive.Entries.Any(e => e.FullName.Contains("vba", StringComparison.OrdinalIgnoreCase)), 415, Unsupported);
        var relationships = Entry(archive, "_rels/.rels") ?? throw new DomainException(415, Unsupported);
        string? target = null; var count = 0;
        using (var reader = Xml(Open(relationships, budget, limits, inflated)))
            while (Read(reader, budget, limits))
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship") continue;
                if (!OfficeDocumentRelationships.Contains(reader.GetAttribute("Type"))) continue;
                count++;
                Guard.Require(!string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase), 415, Unsupported);
                target = reader.GetAttribute("Target");
            }
        Guard.Require(count == 1 && !string.IsNullOrWhiteSpace(target) && !target.Contains("://", StringComparison.Ordinal), 415, Unsupported);
        var part = target!.TrimStart('/');
        Guard.Require(!part.Contains("..", StringComparison.Ordinal), 415, Unsupported);

        var types = Entry(archive, "[Content_Types].xml") ?? throw new DomainException(415, Unsupported);
        var declared = new List<string>();
        using (var reader = Xml(Open(types, budget, limits, inflated)))
            while (Read(reader, budget, limits))
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Override"
                    && string.Equals(reader.GetAttribute("PartName")?.TrimStart('/'), part, StringComparison.OrdinalIgnoreCase))
                    declared.Add(reader.GetAttribute("ContentType") ?? "");
        // Exactly one declaration, and it must be the ordinary document type: macro-enabled, template and conflicting are refused.
        Guard.Require(declared.Count == 1 && declared[0] == MainType, 415, Unsupported);
        return Entry(archive, part) ?? throw new DomainException(415, Unsupported);
    }

    private static ZipArchiveEntry? Entry(ZipArchive archive, string name)
    {
        var matches = archive.Entries.Where(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        Guard.Require(matches.Count <= 1, 415, Unsupported);
        return matches.FirstOrDefault();
    }

    private static Stream Open(ZipArchiveEntry entry, ExtractionBudget budget, ExtractionLimits limits, long[] inflated)
    {
        // The declared sizes are checked before inflating; the counted bytes are checked again while inflating.
        Guard.Require(entry.Length <= limits.MaxInflatedBytes - inflated[0], 422, Unreadable);
        Guard.Require(entry.Length == 0 || entry.CompressedLength > 0 && entry.Length / entry.CompressedLength <= limits.MaxRatio, 422, Unreadable);
        budget.Check();
        return new BudgetStream(entry.Open(), budget, limits, inflated, entry.Length, entry.CompressedLength);
    }

    private static XmlReader Xml(Stream input) => XmlReader.Create(input, new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true,
        MaxCharactersFromEntities = 0, CloseInput = true
    });

    private static bool Read(XmlReader reader, ExtractionBudget budget, ExtractionLimits limits)
    {
        budget.Check();
        budget.StepStart = budget.Delivered;
        if (!reader.Read()) return false;
        Guard.Require(reader.Depth <= limits.MaxDepth, 422, Unreadable);
        return true;
    }

    private static ExtractedDocumentText Text(Stream main, ExtractionBudget budget, ExtractionLimits limits)
    {
        var text = new StringBuilder(); var truncated = false; var inText = false;
        var chunk = new char[4096];
        // Structural separators with no room left are dropped without marking truncation; only lost text marks it.
        void Separator(char c) { if (text.Length < limits.MaxCharacters) text.Append(c); }
        // E370-1/E370-3: text and whitespace stream in bounded chunks, never as one whole value. Each request asks for the remaining
        // room plus one character of lookahead (two at least, so a surrogate pair can always be returned), so reading stops at the
        // output cap instead of inflating the discarded suffix. CDATA is the exception: XmlReader caches a CDATA node whole while
        // moving to it, so it is bounded instead by MaxNodeBytes per reader step (a larger CDATA node is refused while being read).
        void Value(XmlReader reader)
        {
            if (!reader.CanReadValueChunk) { Append(reader.Value.AsSpan()); return; }
            int n;
            while (!truncated && (n = Chunk(reader, Math.Clamp(limits.MaxCharacters - text.Length + 1, 2, chunk.Length))) > 0)
                Append(chunk.AsSpan(0, n));
        }
        int Chunk(XmlReader reader, int count)
        {
            budget.Check();
            budget.StepStart = budget.Delivered;
            return reader.ReadValueChunk(chunk, 0, count);
        }
        // Text outside w:t (field codes, deleted text) is skipped in chunks too, so the next step never has to consume it whole.
        void Skip(XmlReader reader)
        {
            if (reader.CanReadValueChunk) while (Chunk(reader, chunk.Length) > 0) { }
        }
        void Append(ReadOnlySpan<char> value)
        {
            var room = limits.MaxCharacters - text.Length;
            if (value.Length > room)
            {
                var kept = value[..Math.Max(0, room)];
                // A surrogate pair split by the cap is dropped whole rather than leaving half a character.
                if (kept.Length > 0 && char.IsHighSurrogate(kept[^1])) kept = kept[..^1];
                text.Append(kept); truncated = true;
            }
            else text.Append(value);
        }
        using (var reader = Xml(main))
            while (!truncated && Read(reader, budget, limits))
            {
                var word = WordNamespaces.Contains(reader.NamespaceURI);
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element when word && reader.LocalName == "t":
                        inText = !reader.IsEmptyElement; break;
                    case XmlNodeType.Element when word && reader.LocalName == "p" && reader.IsEmptyElement: Separator('\n'); break;
                    case XmlNodeType.Element when word && reader.LocalName == "tab": Separator('\t'); break;
                    case XmlNodeType.Element when word && reader.LocalName is "br" or "cr": Separator('\n'); break;
                    case XmlNodeType.EndElement when word && reader.LocalName == "t": inText = false; break;
                    case XmlNodeType.EndElement when word && reader.LocalName == "p": Separator('\n'); break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText:
                        Value(reader); break;
                    case XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                        Skip(reader); break;
                }
            }
        var clean = Clean(text.ToString());
        Guard.Require(clean.Length > 0, 422, NoText);
        return new(clean, clean.Length, truncated, "docx");
    }

    /// <summary>Control characters go except newline and tab; line ends are trimmed; runs of blank lines collapse to one.</summary>
    public static string Clean(string raw)
    {
        var kept = new StringBuilder(raw.Length);
        foreach (var c in raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'))
            if (c is '\n' or '\t' || !char.IsControl(c)) kept.Append(c);
        var lines = kept.ToString().Split('\n').Select(l => l.TrimEnd());
        var result = new StringBuilder(); var blank = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0) { if (++blank > 1) continue; } else blank = 0;
            result.Append(line).Append('\n');
        }
        return result.ToString().Trim();
    }

    /// <summary>
    /// Every byte the parsers consume passes here: at most one chunk per read, with the budget, the inflated total, the declared size
    /// and the ratio checked before each chunk is returned.
    /// </summary>
    private sealed class BudgetStream(Stream inner, ExtractionBudget budget, ExtractionLimits limits, long[] inflated, long declared,
        long compressed) : Stream
    {
        private long read;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            budget.Check();
            var n = inner.Read(buffer[..Math.Min(buffer.Length, limits.ChunkBytes)]);
            read += n; inflated[0] += n; budget.Delivered += n;
            Guard.Require(read <= declared, 422, Unreadable);
            Guard.Require(inflated[0] <= limits.MaxInflatedBytes, 422, Unreadable);
            Guard.Require(read <= Math.Max(compressed, 1) * limits.MaxRatio, 422, Unreadable);
            // E370-1 (R3): XmlReader materialises some nodes whole (CDATA, attribute values) before any caller can see them. No single
            // reader step may consume more than MaxNodeBytes, so such a node is refused while it is being read, not after.
            Guard.Require(budget.Delivered - budget.StepStart <= limits.MaxNodeBytes, 422, Unreadable);
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}

/// <summary>
/// ADR 0083 §4: one extraction at a time in the process. A second request gets 429 straight away, before its body is read
/// (E370-2), and the slot is held through the body read and the parse, released only after both have returned or thrown, so it
/// always matches work that is actually running.
/// </summary>
public sealed class DocumentExtraction(TimeProvider clock, Func<ReadOnlyMemory<byte>, ExtractionBudget, ExtractedDocumentText>? reader = null,
    TimeSpan? bodyAllowance = null)
{
    public static readonly TimeSpan Allowance = TimeSpan.FromSeconds(10);
    /// <summary>How long the upload itself may take while holding the slot.</summary>
    public static readonly TimeSpan BodyAllowance = TimeSpan.FromSeconds(30);
    public const string Busy = "Another file is being read. Try again in a moment.";
    public const string SlowUpload = "The file took too long to arrive.";
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly Func<ReadOnlyMemory<byte>, ExtractionBudget, ExtractedDocumentText> read = reader ?? ((file, budget) => WordTextExtractor.Extract(file, budget));

    /// <summary>Takes the slot first, then reads the body with <paramref name="body"/>, then parses it.</summary>
    public async Task<ExtractedDocumentText> ExtractAsync(Func<CancellationToken, Task<ReadOnlyMemory<byte>>> body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!slot.Wait(0)) throw new DomainException(429, Busy);
        try
        {
            ReadOnlyMemory<byte> file;
            using (var upload = new CancellationTokenSource(bodyAllowance ?? BodyAllowance, clock))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, upload.Token))
            {
                try { file = await body(linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (upload.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new DomainException(408, SlowUpload);
                }
            }
            return read(file, new ExtractionBudget(clock, Allowance, ct));
        }
        finally { slot.Release(); }
    }

    public ExtractedDocumentText Extract(ReadOnlyMemory<byte> file, CancellationToken ct) =>
        ExtractAsync(_ => Task.FromResult(file), ct).GetAwaiter().GetResult();
}
