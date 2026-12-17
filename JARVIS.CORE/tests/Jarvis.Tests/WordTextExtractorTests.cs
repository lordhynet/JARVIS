using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Imports;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0083 slice 1: Word text from owned memory, classified by declared types (E366-2), with a cooperative processing budget
// checked on every 16 KB read and every node (E366-1). Nothing is stored.
public sealed class WordTextExtractorTests
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    private const string Macro = "application/vnd.ms-word.document.macroEnabled.main+xml";
    private const string Template = "application/vnd.openxmlformats-officedocument.wordprocessingml.template.main+xml";
    private const string MacroTemplate = "application/vnd.ms-word.template.macroEnabledTemplate.main+xml";

    private static string Body(params string[] paragraphs) =>
        $"<w:document xmlns:w=\"{W}\"><w:body>" + string.Concat(paragraphs.Select(p => $"<w:p><w:r><w:t xml:space=\"preserve\">{p}</w:t></w:r></w:p>")) + "</w:body></w:document>";

    private static string Relationships(params (string Type, string Target, string? Mode)[] rels) =>
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + string.Concat(rels.Select((r, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{r.Type}\" Target=\"{r.Target}\"" + (r.Mode is null ? "" : $" TargetMode=\"{r.Mode}\"") + "/>"))
        + "</Relationships>";

    private static string Types(params (string Part, string Type)[] overrides) =>
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/>"
        + string.Concat(overrides.Select(o => $"<Override PartName=\"{o.Part}\" ContentType=\"{o.Type}\"/>")) + "</Types>";

    internal static byte[] Docx(string document, string? types = null, string? rels = null, IDictionary<string, string>? extra = null,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var stream = zip.CreateEntry(name, level).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
            Add("[Content_Types].xml", types ?? Types(("/word/document.xml", WordTextExtractor.MainType)));
            Add("_rels/.rels", rels ?? Relationships((Rel, "word/document.xml", null)));
            Add("word/document.xml", document);
            foreach (var (name, content) in extra ?? new Dictionary<string, string>()) Add(name, content);
        }
        return buffer.ToArray();
    }

    private static ExtractionBudget Budget(TimeSpan? allowance = null, CancellationToken ct = default) =>
        new(TimeProvider.System, allowance ?? TimeSpan.FromSeconds(10), ct);

    private static ExtractedDocumentText Extract(byte[] file, ExtractionLimits? limits = null) => WordTextExtractor.Extract(file, Budget(), limits);

    private static DomainException Refused(byte[] file, ExtractionLimits? limits = null) => Assert.Throws<DomainException>(() => Extract(file, limits));

    private static string RandomText(int length, int seed = 7)
    {
        var random = new Random(seed); var text = new StringBuilder(length);
        for (var i = 0; i < length; i++) text.Append(i % 8 == 7 ? ' ' : (char)('a' + random.Next(26)));
        return text.ToString();
    }

    [Fact]
    public void An_ordinary_document_gives_the_main_text_only()
    {
        var file = Docx(
            $"<w:document xmlns:w=\"{W}\"><w:body><w:p><w:r><w:t>Jane Doe</w:t></w:r></w:p>"
            + "<w:p><w:r><w:t>Engineer</w:t><w:tab/><w:t>Payments</w:t></w:r></w:p><w:p/><w:p/><w:p/>"
            + "<w:p><w:r><w:t>Built a ledger service</w:t><w:br/><w:t>second line</w:t></w:r></w:p></w:body></w:document>",
            types: Types(("/word/document.xml", WordTextExtractor.MainType), ("/word/header1.xml", "application/xml")),
            extra: new Dictionary<string, string>
            {
                ["word/header1.xml"] = $"<w:hdr xmlns:w=\"{W}\"><w:p><w:r><w:t>SECRET HEADER</w:t></w:r></w:p></w:hdr>",
                ["word/comments.xml"] = $"<w:comments xmlns:w=\"{W}\"><w:comment><w:p><w:r><w:t>SECRET COMMENT</w:t></w:r></w:p></w:comment></w:comments>"
            });
        var result = Extract(file);
        Assert.Equal("Jane Doe\nEngineer\tPayments\n\nBuilt a ledger service\nsecond line", result.Text);
        Assert.Equal(result.Text.Length, result.Characters); Assert.False(result.Truncated); Assert.Equal("docx", result.Format);
        Assert.DoesNotContain("SECRET", result.Text, StringComparison.Ordinal);
    }

    public static TheoryData<string> RefusedPackages() => new()
    {
        "macro", "macro-with-vba", "template", "macro-template", "two-office-documents", "external-target", "missing-override",
        "conflicting-overrides", "ordinary-with-vba", "no-relationships", "odt"
    };

    [Theory, MemberData(nameof(RefusedPackages))]
    public void Unsupported_packages_are_refused_by_their_declared_types(string kind)
    {
        var body = Body("Text");
        var file = kind switch
        {
            "macro" => Docx(body, Types(("/word/document.xml", Macro))),
            "macro-with-vba" => Docx(body, Types(("/word/document.xml", Macro)), extra: new Dictionary<string, string> { ["word/vbaProject.bin"] = "x" }),
            "template" => Docx(body, Types(("/word/document.xml", Template))),
            "macro-template" => Docx(body, Types(("/word/document.xml", MacroTemplate))),
            "two-office-documents" => Docx(body, rels: Relationships((Rel, "word/document.xml", null), (Rel, "word/document.xml", null))),
            "external-target" => Docx(body, rels: Relationships((Rel, "https://example.invalid/doc.xml", "External"))),
            "missing-override" => Docx(body, Types()),
            "conflicting-overrides" => Docx(body, Types(("/word/document.xml", WordTextExtractor.MainType), ("/word/document.xml", Macro))),
            "ordinary-with-vba" => Docx(body, extra: new Dictionary<string, string> { ["word/vbaProject.bin"] = "x" }),
            "no-relationships" => Docx(body, rels: Relationships()),
            _ => Docx(body, rels: Relationships(("http://example.invalid/other", "content.xml", null)), extra: new Dictionary<string, string> { ["mimetype"] = "application/vnd.oasis.opendocument.text" })
        };
        var error = Refused(file);
        Assert.Equal(415, error.StatusCode); Assert.Equal(WordTextExtractor.Unsupported, error.Message);
    }

    [Fact]
    public void Random_bytes_old_word_and_pdf_are_refused_with_fixed_messages()
    {
        Assert.Equal(415, Refused(Encoding.ASCII.GetBytes("just some text, not a document")).StatusCode);
        Assert.Equal(415, Refused([0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]).StatusCode);
        var pdf = Refused(Encoding.ASCII.GetBytes("%PDF-1.7\n1 0 obj\n"));
        Assert.Equal(415, pdf.StatusCode); Assert.Equal(WordTextExtractor.PdfLater, pdf.Message);
        Assert.Equal(400, Refused([]).StatusCode);
    }

    [Fact]
    public void A_file_over_the_size_limit_is_413()
    {
        var file = Docx(Body("Text"));
        var error = Refused(file, ExtractionLimits.Default with { MaxFileBytes = file.Length - 1 });
        Assert.Equal(413, error.StatusCode); Assert.Equal(WordTextExtractor.TooLarge, error.Message);
    }

    [Fact]
    public void The_entry_count_is_read_from_the_directory_record_and_over_200_is_refused_before_opening()
    {
        var extra = Enumerable.Range(0, 198).ToDictionary(i => $"word/media/{i}.xml", _ => "<x/>");
        var file = Docx(Body("Text"), extra: extra);
        Assert.Equal(201, WordTextExtractor.DeclaredEntries(file));
        var error = Refused(file); Assert.Equal(422, error.StatusCode); Assert.Equal(WordTextExtractor.Unreadable, error.Message);
        Assert.Null(WordTextExtractor.DeclaredEntries(Encoding.ASCII.GetBytes("PK\u0003\u0004 no directory record here at all....")));
    }

    [Fact]
    public void A_part_compressed_more_than_100_times_is_refused_before_inflating()
    {
        var file = Docx(Body(new string(' ', 1_000_000)));
        Assert.Equal(422, Refused(file).StatusCode);
    }

    [Fact]
    public void Inflation_past_the_total_limit_is_refused()
    {
        var file = Docx(Body(RandomText(200_000)));
        Assert.Equal(422, Refused(file, ExtractionLimits.Default with { MaxInflatedBytes = 64 * 1024 }).StatusCode);
    }

    [Fact]
    public void A_part_that_inflates_past_its_declared_size_is_refused()
    {
        var file = Docx(Body(RandomText(50_000)), level: CompressionLevel.Fastest);
        var name = Encoding.ASCII.GetBytes("word/document.xml");
        var patched = 0;
        for (var i = 0; i + 46 < file.Length; i++)
        {
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(i));
            var (sizeAt, nameLengthAt, nameAt) = signature switch
            {
                0x04034b50 => (22, 26, 30),   // local file header
                0x02014b50 => (24, 28, 46),   // central directory header
                _ => (-1, 0, 0)
            };
            if (sizeAt < 0) continue;
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(i + nameLengthAt));
            if (nameLength != name.Length || !file.AsSpan(i + nameAt, nameLength).SequenceEqual(name)) continue;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(i + sizeAt));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(i + sizeAt), size / 2);
            patched++;
        }
        Assert.Equal(2, patched);
        Assert.Equal(422, Refused(file).StatusCode);
    }

    // E366-1: one text node of several megabytes is consumed 16 KB at a time. A clock that moves one second per check expires the
    // ten-second budget partway through that node; the reader stops having delivered only a few chunks, not the node.
    [Fact]
    public void The_budget_is_checked_inside_one_large_node_and_overshoot_is_one_chunk()
    {
        var limits = ExtractionLimits.Default with { MaxFileBytes = 16 * 1024 * 1024, MaxInflatedBytes = 64L * 1024 * 1024 };
        var node = RandomText(3_000_000);
        var file = Docx(Body(node));
        var clock = new SteppingClock(TimeSpan.FromSeconds(1));
        var budget = new ExtractionBudget(clock, TimeSpan.FromSeconds(10), default);
        var error = Assert.Throws<DomainException>(() => WordTextExtractor.Extract(file, budget, limits));
        Assert.Equal(422, error.StatusCode); Assert.Equal(ExtractionBudget.TooSlow, error.Message);
        // Each passing check releases at most one chunk, so the bytes handed over are bounded by the checks made, not the node.
        Assert.InRange(budget.Delivered, 1, clock.Calls * (long)limits.ChunkBytes);
        Assert.True(budget.Delivered < node.Length / 10, $"delivered {budget.Delivered} of a {node.Length}-character node");
    }

    [Fact]
    public void A_budget_already_spent_stops_at_the_first_check_having_consumed_nothing()
    {
        var budget = Budget(TimeSpan.FromSeconds(-1));
        var error = Assert.Throws<DomainException>(() => WordTextExtractor.Extract(Docx(Body("Text")), budget));
        Assert.Equal(ExtractionBudget.TooSlow, error.Message); Assert.Equal(0, budget.Delivered);
    }

    [Fact]
    public void Request_cancellation_stops_the_reader()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => WordTextExtractor.Extract(Docx(Body("Text")), Budget(ct: cancel.Token)));
    }

    [Fact]
    public void Depth_over_256_is_refused_and_many_small_nodes_are_read()
    {
        var deep = $"<w:document xmlns:w=\"{W}\"><w:body>" + string.Concat(Enumerable.Repeat("<w:sdt>", 300)) + "<w:p><w:r><w:t>x</w:t></w:r></w:p>"
            + string.Concat(Enumerable.Repeat("</w:sdt>", 300)) + "</w:body></w:document>";
        Assert.Equal(422, Refused(Docx(deep)).StatusCode);

        var many = $"<w:document xmlns:w=\"{W}\"><w:body><w:p>" + string.Concat(Enumerable.Range(0, 20_000).Select(i => $"<w:r><w:t>{(char)('a' + i % 26)}</w:t></w:r>")) + "</w:p></w:body></w:document>";
        Assert.Equal(20_000, Extract(Docx(many), ExtractionLimits.Default with { MaxRatio = 1000 }).Characters);
    }

    [Fact]
    public void Output_over_100000_characters_is_cut_and_marked()
    {
        var result = Extract(Docx(Body(RandomText(150_000))));
        Assert.True(result.Truncated); Assert.InRange(result.Characters, 90_000, 100_000);
    }

    [Fact]
    public void A_document_with_no_text_gives_no_text_found()
    {
        var error = Refused(Docx(Body("   ", "  ")));
        Assert.Equal(422, error.StatusCode); Assert.Equal(WordTextExtractor.NoText, error.Message);
    }

    [Fact]
    public void Clean_up_keeps_tabs_and_single_blank_lines()
    {
        Assert.Equal("a\tb\n\n c", WordTextExtractor.Clean("  a\tb  \r\n\n\n\n c\u0000\u0007 \n"));
    }

    [Fact]
    public async Task One_extraction_at_a_time_and_the_slot_is_released_only_after_the_work_ends()
    {
        using var started = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var ok = new ExtractedDocumentText("x", 1, false, "docx");
        var extraction = new DocumentExtraction(TimeProvider.System, (_, _) => { started.Set(); release.Wait(TimeSpan.FromSeconds(30)); return ok; });
        var first = Task.Run(() => extraction.Extract(new byte[] { 1 }, default));
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        var busy = Assert.Throws<DomainException>(() => extraction.Extract(new byte[] { 1 }, default));
        Assert.Equal(429, busy.StatusCode);
        release.Set(); Assert.Equal(ok, await first);
        Assert.Equal(ok, extraction.Extract(new byte[] { 1 }, default));
    }

    [Fact]
    public void Cancellation_and_errors_release_the_slot()
    {
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        var extraction = new DocumentExtraction(TimeProvider.System, (_, budget) => { budget.Check(); return new("x", 1, false, "docx"); });
        Assert.ThrowsAny<OperationCanceledException>(() => extraction.Extract(new byte[] { 1 }, cancel.Token));
        Assert.Equal("x", extraction.Extract(new byte[] { 1 }, default).Text);
        var real = new DocumentExtraction(TimeProvider.System);
        Assert.Equal(415, Assert.Throws<DomainException>(() => real.Extract(Encoding.ASCII.GetBytes("not a document"), default)).StatusCode);
        Assert.Equal("Text", real.Extract(Docx(Body("Text")), default).Text);
    }

    [Fact]
    public async Task The_route_is_owner_only_returns_text_and_stores_nothing()
    {
        using var host = new JarvisApiFactory();
        var file = Docx(Body("Jane Doe", "Engineer"));
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/imports/extract", Content(file))).StatusCode);

        var owner = host.CreateAuthorisedClient();
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var before = await store.ReadAsync(s => s.ImportedDocuments.Count);
        var response = await owner.PostAsync("/api/imports/extract", Content(file));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"text\":\"Jane Doe\\nEngineer\"", body, StringComparison.Ordinal);
        Assert.Contains("\"truncated\":false", body, StringComparison.Ordinal);
        Assert.Equal(before, await store.ReadAsync(s => s.ImportedDocuments.Count));

        var refused = await owner.PostAsync("/api/imports/extract", Content(Encoding.ASCII.GetBytes("secret fixture words")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, refused.StatusCode);
        Assert.DoesNotContain("secret fixture", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var tooLarge = await owner.PostAsync("/api/imports/extract", Content(new byte[2 * 1024 * 1024 + 1]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    // E370-1: one 500,000-character text node is read only as far as the cap plus a small lookahead. The clock expires the budget
    // once 200 KiB have been delivered, so reading the whole node would fail; stopping at the cap returns the retained prefix.
    [Fact]
    public void A_huge_text_node_stops_at_the_output_cap_without_reading_the_rest()
    {
        var node = RandomText(500_000);
        var file = Docx(Body(node));
        var clock = new DeliveredClock(200 * 1024);
        var budget = new ExtractionBudget(clock, TimeSpan.FromSeconds(10), default); clock.Budget = budget;
        var result = WordTextExtractor.Extract(file, budget);
        Assert.True(result.Truncated);
        Assert.Equal(WordTextExtractor.Clean(node[..100_000]), result.Text);
        Assert.True(budget.Delivered < 200 * 1024, $"delivered {budget.Delivered}");
    }

    // E370-1 (R3): XmlReader caches a CDATA node whole, so it cannot stream to the cap. No reader step may consume more than 64 KB,
    // so a 500,000-character CDATA value is refused while it is being read, long before the expiry clock or the whole value.
    [Fact]
    public void A_huge_cdata_node_is_refused_after_one_bounded_step()
    {
        var file = Docx(Body("<![CDATA[" + RandomText(500_000) + "]]>"));
        var clock = new DeliveredClock(200 * 1024);
        var budget = new ExtractionBudget(clock, TimeSpan.FromSeconds(10), default); clock.Budget = budget;
        var error = Assert.Throws<DomainException>(() => WordTextExtractor.Extract(file, budget));
        Assert.Equal(422, error.StatusCode); Assert.Equal(WordTextExtractor.Unreadable, error.Message);
        var bound = ExtractionLimits.Default.MaxNodeBytes + 2L * ExtractionLimits.Default.ChunkBytes;
        Assert.True(budget.Delivered <= bound, $"delivered {budget.Delivered}");
        Assert.Equal(WordTextExtractor.Unreadable, Refused(file).Message);
    }

    [Fact]
    public void Cdata_within_the_step_bound_is_cut_at_the_cap_and_text_outside_w_t_is_skipped_in_chunks()
    {
        var budget = Budget();
        var cut = WordTextExtractor.Extract(Docx(Body("<![CDATA[" + RandomText(50_000) + "]]>")), budget, ExtractionLimits.Default with { MaxCharacters = 10 });
        Assert.True(cut.Truncated); Assert.True(cut.Characters <= 10);
        Assert.True(budget.Delivered <= ExtractionLimits.Default.MaxNodeBytes + 2L * ExtractionLimits.Default.ChunkBytes, $"delivered {budget.Delivered}");

        var field = $"<w:document xmlns:w=\"{W}\"><w:body><w:p><w:r><w:instrText>{RandomText(300_000)}</w:instrText></w:r><w:r><w:t>Visible</w:t></w:r></w:p></w:body></w:document>";
        Assert.Equal("Visible", Extract(Docx(field)).Text);
    }

    [Fact]
    public void Text_exactly_at_the_cap_is_whole_and_one_more_character_is_truncated()
    {
        var letters = new string(RandomText(120_000).Where(c => c != ' ').Take(100_001).ToArray());
        var exact = Extract(Docx(Body(letters[..100_000])));
        Assert.False(exact.Truncated); Assert.Equal(letters[..100_000], exact.Text);
        var over = Extract(Docx(Body(letters)));
        Assert.True(over.Truncated); Assert.Equal(letters[..100_000], over.Text);
    }

    [Fact]
    public void Whitespace_runs_are_kept_and_a_surrogate_pair_is_never_split_by_the_cap()
    {
        var spaced = $"<w:document xmlns:w=\"{W}\"><w:body><w:p><w:r><w:t>a</w:t><w:t xml:space=\"preserve\">   </w:t><w:t>b</w:t></w:r></w:p></w:body></w:document>";
        Assert.Equal("a   b", Extract(Docx(spaced)).Text);

        var file = Docx(Body("abcd\U0001F600e"));
        var cut = Extract(file, ExtractionLimits.Default with { MaxCharacters = 5 });
        Assert.True(cut.Truncated); Assert.Equal("abcd", cut.Text);
        var whole = Extract(file, ExtractionLimits.Default with { MaxCharacters = 6 });
        Assert.True(whole.Truncated); Assert.Equal("abcd\U0001F600", whole.Text);
    }

    // E370-3: CDATA inside a Word text element is text, kept in sequence; comments stay excluded.
    [Fact]
    public void Cdata_text_is_kept_in_order_and_comments_are_not()
    {
        Assert.Equal("only cdata", Extract(Docx(Body("<![CDATA[only cdata]]>"))).Text);
        Assert.Equal("Before important middle After", Extract(Docx(Body("Before <![CDATA[important middle]]> After"))).Text);
        Assert.Equal(Extract(Docx(Body("a &lt; b &amp; c"))).Text, Extract(Docx(Body("<![CDATA[a < b & c]]>"))).Text);
        Assert.Equal("seen", Extract(Docx(Body("<!-- hidden -->seen"))).Text);
        var cut = Extract(Docx(Body("<![CDATA[" + RandomText(5_000) + "]]>")), ExtractionLimits.Default with { MaxCharacters = 10 });
        Assert.True(cut.Truncated); Assert.True(cut.Characters <= 10);
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => WordTextExtractor.Extract(Docx(Body("<![CDATA[x]]>")), Budget(ct: cancel.Token)));
    }

    // E370-2: the slot is taken before the body is read. A busy request never calls its body reader, and a refusal does not
    // release the slot of the request that holds it.
    [Fact]
    public async Task A_busy_extraction_is_refused_before_its_body_is_read()
    {
        var extraction = new DocumentExtraction(TimeProvider.System, (_, _) => new("x", 1, false, "docx"));
        var hold = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = extraction.ExtractAsync(_ => hold.Task, default);
        var reads = 0;
        Task<ReadOnlyMemory<byte>> Tracked(CancellationToken _) { reads++; return Task.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 }); }
        for (var i = 0; i < 2; i++)
            Assert.Equal(429, (await Assert.ThrowsAsync<DomainException>(() => extraction.ExtractAsync(Tracked, default))).StatusCode);
        Assert.Equal(0, reads);
        hold.SetResult(new byte[] { 1 });
        Assert.Equal("x", (await first).Text);
        Assert.Equal("x", (await extraction.ExtractAsync(Tracked, default)).Text);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task Body_failure_cancellation_and_a_slow_upload_release_the_slot()
    {
        var parses = 0;
        var ok = Task.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 });
        var extraction = new DocumentExtraction(TimeProvider.System, (_, budget) => { parses++; budget.Check(); return new("x", 1, false, "docx"); },
            TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAsync<IOException>(() => extraction.ExtractAsync(_ => throw new IOException("reset"), default));
        using (var cancel = new CancellationTokenSource())
        {
            var pending = extraction.ExtractAsync(async token => { await Task.Delay(Timeout.Infinite, token); return default; }, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        var timeout = await Assert.ThrowsAsync<DomainException>(() =>
            extraction.ExtractAsync(async token => { await Task.Delay(Timeout.Infinite, token); return default; }, default));
        Assert.Equal(408, timeout.StatusCode); Assert.Equal(DocumentExtraction.SlowUpload, timeout.Message);
        Assert.Equal(0, parses);
        // A parse that fails also releases it.
        using (var spent = new CancellationTokenSource())
        {
            await spent.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extraction.ExtractAsync(_ => ok, spent.Token));
        }
        Assert.Equal("x", (await extraction.ExtractAsync(_ => ok, default)).Text);
    }

    // E370-2 through the route handler itself (the in-process test server waits for a request body before answering, so it cannot
    // show this): while the slot is held, a second request gets 429 without its body being touched, and the slot it did not take
    // stays held. After the holder ends, the next request is admitted and its body is read.
    [Fact]
    public async Task The_route_handler_returns_429_while_busy_without_reading_the_body()
    {
        var extraction = new DocumentExtraction(TimeProvider.System);
        var hold = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = extraction.ExtractAsync(_ => hold.Task, default);
        var untouched = new TrackedStream([]);
        for (var i = 0; i < 2; i++)
        {
            var busy = await Assert.ThrowsAsync<DomainException>(() => Jarvis.Api.Endpoints.ImportEndpoints.ExtractAsync(Request(untouched), extraction, default));
            Assert.Equal(429, busy.StatusCode);
        }
        Assert.Equal(0, untouched.Reads);
        hold.SetResult(Docx(Body("Held")));
        Assert.Equal("Held", (await held).Text);
        var next = new TrackedStream(Docx(Body("Text")));
        Assert.Equal("Text", (await Jarvis.Api.Endpoints.ImportEndpoints.ExtractAsync(Request(next), extraction, default)).Text);
        Assert.True(next.Reads > 0);
    }

    private static HttpRequest Request(Stream body)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Body = body;
        return context.Request;
    }

    private sealed class TrackedStream(byte[] content) : MemoryStream(content)
    {
        public int Reads { get; private set; }
        public override int Read(byte[] buffer, int offset, int count) { Reads++; return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { Reads++; return base.Read(buffer); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { Reads++; return base.ReadAsync(buffer, cancellationToken); }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { Reads++; return base.ReadAsync(buffer, offset, count, cancellationToken); }
    }

    private sealed class DeliveredClock(long expiresAfter) : TimeProvider
    {
        private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-16T08:00:00Z");
        public ExtractionBudget? Budget { get; set; }
        public override DateTimeOffset GetUtcNow() => Budget is { } b && b.Delivered > expiresAfter ? Start.AddHours(1) : Start;
    }

    private static ByteArrayContent Content(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes); content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.Parse("2026-12-16T08:00:00Z");
        public int Calls { get; private set; }
        public override DateTimeOffset GetUtcNow() { Calls++; var current = now; now += step; return current; }
    }
}
