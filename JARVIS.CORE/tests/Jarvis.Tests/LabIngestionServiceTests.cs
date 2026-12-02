using System.Net;
using System.Text;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0047: one owner-requested fetch stored as a source version. Fixture resolver and transport; no network and no model.
public sealed class LabIngestionServiceTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Book = "google-sre-book";
    private const string Robots = "https://sre.google/robots.txt";
    private const string Chapter = "https://sre.google/sre-book/postmortem-culture/";

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Resolver : IIngestionResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse("142.250.187.206") });
    }

    private sealed class Transport(Dictionary<string, IngestionResponse> pages) : IIngestionTransport
    {
        public readonly List<string> Requests = [];
        public Func<string, Task>? OnRequest;
        public async Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct)
        {
            Requests.Add(uri.AbsoluteUri);
            if (OnRequest is not null) await OnRequest(uri.AbsoluteUri);
            return pages.TryGetValue(uri.AbsoluteUri, out var page) ? page : new IngestionResponse(404, "text/html", null, [], false);
        }
    }

    private static IngestionResponse Html(string body) => new(200, "text/html; charset=utf-8", null, Encoding.UTF8.GetBytes(body), false);

    private sealed record Lab(JarvisApiFactory Host, LabSourceService Sources, LabIngestionService Ingestion, Transport Transport, Clock Clock) : IDisposable
    {
        public void Dispose() => Host.Dispose();
        public Task<CoreDataExport> Export() => Host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        public void Wait() => Clock.Now += HostPoliteness.MinimumGap;
    }

    private static Lab Build(Dictionary<string, IngestionResponse>? pages = null, bool enabled = true)
    {
        var host = new JarvisApiFactory();
        var clock = new Clock(new DateTimeOffset(2026, 12, 2, 19, 0, 0, TimeSpan.Zero));
        var transport = new Transport(pages ?? new() { [Chapter] = Html("<html><head><title>Postmortem Culture</title></head><body><p>Blameless postmortems.</p></body></html>") });
        var store = host.Services.GetRequiredService<ICoreTransaction>(); var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [LabIngestionService.EnabledKey] = enabled ? "true" : "false" }).Build();
        var pipeline = new IngestionPipeline(new SafeFetcher(new Resolver(), transport), new HostPoliteness(clock), clock);
        return new(host, new LabSourceService(store, privacy, clock), new LabIngestionService(store, privacy, pipeline, clock, config), transport, clock);
    }

    private static async Task<LabSourceView> Approve(Lab lab, SourceOperation? requested = null)
    {
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        if (requested is { } ops) book = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, book.Revision, Requested: ops));
        return await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
    }

    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task An_approved_page_is_stored_once_with_its_provenance_and_replays_never_fetch_again()
    {
        using var lab = Build(); await Approve(lab); var id = Guid.NewGuid();
        var stored = await lab.Ingestion.FetchAsync(Owner, id, Book, Chapter);
        Assert.Equal((LabIngestionState.Stored, LabStoredMode.Full, 1), (stored.State, stored.StorageMode, stored.TermsSequence));
        Assert.Equal([Robots, Chapter], lab.Transport.Requests);
        var version = Assert.Single((await lab.Export()).LabSourceVersions!);
        Assert.Equal((1, Chapter, "Postmortem Culture", LabSourceVersionStatus.Stored, "CC BY-NC-ND 4.0", true),
            (version.Sequence, version.Url, version.Title, version.Status, version.Licence, version.PrivateUseOnly));
        Assert.Equal(Encoding.UTF8.GetByteCount("Blameless postmortems."), version.TextBytes);
        Assert.Equal(PrivacyData.Hash(Chapter), version.UrlHash);
        // The same request again returns its outcome without fetching; the same id for another page is refused.
        Assert.Equal(LabIngestionState.Stored, (await lab.Ingestion.FetchAsync(Owner, id, Book, Chapter)).State);
        Assert.Equal(409, await Status(() => lab.Ingestion.FetchAsync(Owner, id, Book, Chapter + "other")));
        Assert.Equal(2, lab.Transport.Requests.Count);
        // A new request for the unchanged page stores nothing new; the approval's revision is untouched by fetching.
        lab.Wait();
        Assert.Equal(LabIngestionState.Unchanged, (await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)).State);
        Assert.Single((await lab.Export()).LabSourceVersions!);
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        Assert.Equal((SourceState.Approved, 2L), (book.State, book.Revision));
    }

    [Fact]
    public async Task Nothing_is_fetched_or_written_when_switched_off_or_not_cleared()
    {
        using var off = Build(enabled: false); await Approve(off);
        Assert.Equal(503, await Status(() => off.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)));
        Assert.Empty(off.Transport.Requests);
        Assert.Null((await off.Export()).LabIngestionRequests);

        using var lab = Build();
        await lab.Sources.ListAsync(Owner);                                                              // seeded, still proposed
        Assert.Equal(409, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)));
        Assert.Equal(404, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), "missing", Chapter)));
        Assert.Equal(403, await Status(() => lab.Ingestion.FetchAsync(new LabActor(false, "phone", "hash", "unlocked"), Guid.NewGuid(), Book, Chapter)));
        await Approve(lab);
        Assert.Equal(400, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, "https://sre.google/workbook/x/")));
        Assert.Equal(400, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, "not a url")));
        // ING2: addresses the fetcher itself would refuse are bad requests here, with nothing recorded.
        foreach (var bad in new[] { Chapter + "#intro", " " + Chapter, "https://user@sre.google/sre-book/postmortem-culture/",
                     "https://@sre.google/sre-book/postmortem-culture/", "http://sre.google/sre-book/postmortem-culture/", "https://evil.example.com/sre-book/x/" })
            Assert.Equal(400, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, bad)));
        Assert.Equal(400, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.Empty, Book, Chapter)));
        Assert.Empty(lab.Transport.Requests);
        Assert.Null((await lab.Export()).LabIngestionRequests);                                          // refused requests leave no record
    }

    // A source cleared only to derive exercises passes the pipeline's own check, so the request step must refuse it itself.
    [Fact]
    public async Task A_source_without_a_storage_permission_is_never_fetched()
    {
        using var lab = Build();
        var approved = await Approve(lab, SourceOperation.Link | SourceOperation.DeriveExercise);
        Assert.True(approved.MayFetch);
        Assert.Equal(409, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)));
        Assert.Empty(lab.Transport.Requests);
    }

    [Fact]
    public async Task An_excerpt_only_source_stores_two_thousand_characters_and_is_not_quarantined_for_it()
    {
        var longText = string.Join(' ', Enumerable.Repeat("reliability", 600));                          // 7,199 characters
        using var lab = Build(new() { [Chapter] = Html($"<p>{longText}</p>") });
        await Approve(lab, SourceOperation.Link | SourceOperation.Excerpt);
        var request = await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter);
        Assert.Equal((LabIngestionState.Stored, LabStoredMode.Excerpt), (request.State, request.StorageMode));
        var version = Assert.Single((await lab.Export()).LabSourceVersions!);
        Assert.Equal((LabSourceVersionStatus.Stored, LabStoredMode.Excerpt, (long)LabIngestionService.ExcerptChars), (version.Status, version.StoredMode, version.TextBytes));
        Assert.Equal(IngestionText.FromHtml($"<p>{longText}</p>").ContentHash, version.ContentHash);    // the hash of the full text
        // Widening to full text later stores fresh text for the same content.
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        var widened = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, book.Revision, Requested: SourceOperation.Link | SourceOperation.Excerpt | SourceOperation.StoreFull));
        await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, widened.Revision));
        lab.Wait();
        Assert.Equal(LabIngestionState.Stored, (await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)).State);
        Assert.Equal([LabStoredMode.Excerpt, LabStoredMode.Full], (await lab.Export()).LabSourceVersions!.Select(x => x.StoredMode));
    }

    [Fact]
    public async Task An_unreadable_page_is_quarantined_without_text_and_a_refused_fetch_writes_no_version()
    {
        using var lab = Build(new() { [Chapter] = Html("<script>only script</script>") });
        await Approve(lab);
        Assert.Equal(LabIngestionState.Quarantined, (await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)).State);
        var version = Assert.Single((await lab.Export()).LabSourceVersions!);
        Assert.Equal((LabSourceVersionStatus.Quarantined, 0L, "The page had no readable text."), (version.Status, version.TextBytes, version.QuarantineReason));
        lab.Wait();
        var refused = await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter + "missing");   // 404 from the site
        Assert.Equal(LabIngestionState.Refused, refused.State);
        Assert.Single((await lab.Export()).LabSourceVersions!);
        // A busy host is also a refusal with a reason, and replaying it returns that reason without another request.
        var busy = Guid.NewGuid();
        Assert.Equal(LabIngestionState.Refused, (await lab.Ingestion.FetchAsync(Owner, busy, Book, Chapter)).State);
        var before = lab.Transport.Requests.Count;
        Assert.Equal(LabIngestionState.Refused, (await lab.Ingestion.FetchAsync(Owner, busy, Book, Chapter)).State);
        Assert.Equal(before, lab.Transport.Requests.Count);
    }

    [Fact]
    public async Task A_pause_or_terms_change_during_the_fetch_discards_the_result()
    {
        foreach (var change in new[] { "pause", "terms", "narrow" })
        {
            using var lab = Build(); var approved = await Approve(lab);
            lab.Transport.OnRequest = async address =>
            {
                if (address != Chapter) return;
                if (change == "pause") await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Pause, approved.Revision));
                if (change == "terms") await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, approved.Revision, Terms: approved.Terms! with { Reviewer = "rechecked" }));
                if (change == "narrow") await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, approved.Revision, Requested: SourceOperation.Link | SourceOperation.Excerpt));
            };
            var request = await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter);
            Assert.Equal(LabIngestionState.Discarded, request.State);
            Assert.Null((await lab.Export()).LabSourceVersions);
        }
    }

    [Fact]
    public async Task An_erasure_during_the_fetch_writes_nothing_at_all()
    {
        using var lab = Build(); await Approve(lab);
        var privacy = lab.Host.Services.GetRequiredService<IPrivacyStore>(); var before = await privacy.StatusAsync();
        lab.Transport.OnRequest = async address =>
        {
            if (address == Chapter) await privacy.EraseAsync(new(Guid.NewGuid(), before.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        };
        using (PrivacyContext.Enter(before.Epoch))
            await Assert.ThrowsAsync<DomainException>(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter));
        var export = await lab.Export();
        Assert.Null(export.LabSourceVersions); Assert.Null(export.LabIngestionRequests);
    }

    // ING1: the request fences itself to the epoch it started in, even when the caller set none: an erase AND reopen during the
    // fetch still writes nothing into the new epoch.
    [Fact]
    public async Task An_erase_and_reopen_during_the_fetch_writes_nothing_even_without_a_caller_epoch()
    {
        using var lab = Build(); await Approve(lab);
        var privacy = lab.Host.Services.GetRequiredService<IPrivacyStore>(); var before = await privacy.StatusAsync();
        lab.Transport.OnRequest = async address =>
        {
            if (address != Chapter) return;
            var erased = await privacy.EraseAsync(new(Guid.NewGuid(), before.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
            await privacy.ReopenAsync(new(erased.Revision, PrivacyData.ReopenPhrase), new string('b', 64));
        };
        Assert.Null(PrivacyContext.Epoch);                                                               // no outer fence
        Assert.Equal(409, await Status(() => lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)));
        Assert.Null(PrivacyContext.Epoch);                                                               // and none left behind
        var export = await lab.Export();
        Assert.Null(export.LabSourceVersions); Assert.Null(export.LabIngestionRequests);
    }

    // The excerpt never ends on half a character (a lone UTF-16 high surrogate).
    [Fact]
    public async Task An_excerpt_never_splits_a_character()
    {
        var text = new string('a', LabIngestionService.ExcerptChars - 1) + "😀 and more text after the emoji";
        using var lab = Build(new() { [Chapter] = Html($"<p>{text}</p>") });
        await Approve(lab, SourceOperation.Link | SourceOperation.Excerpt);
        Assert.Equal(LabIngestionState.Stored, (await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)).State);
        Assert.Equal(LabIngestionService.ExcerptChars - 1L, Assert.Single((await lab.Export()).LabSourceVersions!).TextBytes);   // the emoji is left out whole
    }

    [Fact]
    public async Task Excluding_a_source_deletes_its_stored_text_and_a_later_fetch_stores_it_again()
    {
        using var lab = Build(); var approved = await Approve(lab);
        await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter);
        var excluded = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Exclude, approved.Revision));
        var purged = Assert.Single((await lab.Export()).LabSourceVersions!);
        Assert.Equal((LabSourceVersionStatus.Purged, 0L), (purged.Status, purged.TextBytes));
        var restored = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.RestoreToProposed, excluded.Revision));
        await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, restored.Revision));
        lab.Wait();
        Assert.Equal(LabIngestionState.Stored, (await lab.Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter)).State);   // not "unchanged"
        Assert.Equal([(1, LabSourceVersionStatus.Purged), (2, LabSourceVersionStatus.Stored)],
            (await lab.Export()).LabSourceVersions!.Select(x => (x.Sequence, x.Status)));
    }
}
