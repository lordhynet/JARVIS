using System.Net;
using System.Text;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Engineering Lab V12-07 (Phase 0 v1.2 supplement): stale content and failed fetches are handled safely. Complements the existing
// SSRF, redirect, bounds, robots, markup, dedupe and licence tests (SafeFetchTests, IngestionPipelineTests, IngestionTextTests,
// LabIngestionServiceTests, LabDerivationServiceTests). Fixture resolver and transport; no network and no model.
public sealed class LabSourceSafetyTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Book = "google-sre-book";
    private const string Chapter = "https://sre.google/sre-book/postmortem-culture/";
    private const string Robots = "https://sre.google/robots.txt";

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Resolver : IIngestionResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse("142.250.187.206") });
    }

    private sealed class Transport : IIngestionTransport
    {
        public readonly Dictionary<string, IngestionResponse> Pages = [];
        public Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct) =>
            Task.FromResult(Pages.TryGetValue(uri.AbsoluteUri, out var page) ? page : new IngestionResponse(404, "text/html", null, [], false));
    }

    private static IngestionResponse Html(string title, string body) =>
        new(200, "text/html; charset=utf-8", null, Encoding.UTF8.GetBytes($"<html><head><title>{title}</title></head><body><p>{body}</p></body></html>"), false);

    private sealed record Lab(JarvisApiFactory Host, LabSourceService Sources, LabIngestionService Ingestion, Transport Transport, Clock Clock) : IDisposable
    {
        public void Dispose() => Host.Dispose();
        public Task<CoreDataExport> Export() => Host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        public void Wait() => Clock.Now += HostPoliteness.MinimumGap;
        // The export never carries stored text, so text is read through the transaction, as the lesson flow does.
        public async Task<string?> Text(int sequence) => (await Host.Services.GetRequiredService<ICoreTransaction>()
            .ExecuteAsync(w => w.ReadLabSourceVersionTextAsync(LabSourceService.OwnerScope, Book, sequence)))?.Text;
        public Task<LabIngestionRequestRecord> Fetch() { Wait(); return Ingestion.FetchAsync(Owner, Guid.NewGuid(), Book, Chapter); }
    }

    private static async Task<Lab> Approved()
    {
        var host = new JarvisApiFactory();
        var clock = new Clock(new DateTimeOffset(2026, 12, 4, 17, 0, 0, TimeSpan.Zero));
        var transport = new Transport();
        var store = host.Services.GetRequiredService<ICoreTransaction>(); var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [LabIngestionService.EnabledKey] = "true" }).Build();
        var lab = new Lab(host, new LabSourceService(store, privacy, clock),
            new LabIngestionService(store, privacy, new IngestionPipeline(new SafeFetcher(new Resolver(), transport), new HostPoliteness(clock), clock), clock, config),
            transport, clock);
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
        return lab;
    }

    // Stale content: a page that changed is stored as a new version; the earlier version and its text are kept, so anything made
    // from it keeps its provenance. An unchanged page adds nothing.
    [Fact]
    public async Task A_changed_page_becomes_a_new_version_and_the_earlier_one_is_kept()
    {
        using var lab = await Approved();
        lab.Transport.Pages[Chapter] = Html("Postmortem Culture", "Blameless postmortems.");
        Assert.Equal(LabIngestionState.Stored, (await lab.Fetch()).State);
        Assert.Equal(LabIngestionState.Unchanged, (await lab.Fetch()).State);
        lab.Transport.Pages[Chapter] = Html("Postmortem Culture", "Blameless postmortems, revised with a new section.");
        Assert.Equal(LabIngestionState.Stored, (await lab.Fetch()).State);
        var versions = (await lab.Export()).LabSourceVersions!.OrderBy(v => v.Sequence).ToArray();
        Assert.Equal([1, 2], versions.Select(v => v.Sequence));
        Assert.All(versions, v => Assert.Equal(LabSourceVersionStatus.Stored, v.Status));
        Assert.NotEqual(versions[0].ContentHash, versions[1].ContentHash);
        Assert.Equal("Blameless postmortems.", await lab.Text(1));                         // the earlier text is untouched
        Assert.Equal("Blameless postmortems, revised with a new section.", await lab.Text(2));
    }

    // A failed fetch (server error, unwanted type, robots failing closed, unreachable page) writes no version and changes nothing that
    // already exists: the stored version keeps its text, and a Lab practice card made earlier stays in practice and due.
    [Theory]
    [InlineData("server-error")]
    [InlineData("wrong-type")]
    [InlineData("robots-fails-closed")]
    [InlineData("not-found")]
    public async Task A_failed_fetch_changes_nothing_and_cached_practice_stays_usable(string failure)
    {
        using var lab = await Approved();
        lab.Transport.Pages[Chapter] = Html("Postmortem Culture", "Blameless postmortems.");
        Assert.Equal(LabIngestionState.Stored, (await lab.Fetch()).State);
        var card = new LearningItem(Guid.NewGuid(), LearningDomain.ProductionDevOps, "Why blameless?", "So people report problems.", 1, 5,
            lab.Clock.Now, lab.Clock.Now, LabProvenance: new LabProvenance(Guid.NewGuid(), "Google SRE book", "Google", "CC BY-NC-ND 4.0", true));
        await lab.Host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.Learning[card.Id] = card; return true; });
        var before = await lab.Export();

        switch (failure)
        {
            case "server-error": lab.Transport.Pages[Chapter] = new(500, "text/html", null, [], false); break;
            case "wrong-type": lab.Transport.Pages[Chapter] = new(200, "application/octet-stream", null, [1, 2, 3], false); break;
            case "robots-fails-closed": lab.Clock.Now += TimeSpan.FromDays(2); lab.Transport.Pages[Robots] = new(503, "text/plain", null, [], false); break;
            case "not-found": lab.Transport.Pages.Remove(Chapter); break;
        }
        var result = await lab.Fetch();
        Assert.NotEqual(LabIngestionState.Stored, result.State);

        var after = await lab.Export();
        Assert.Equal(before.LabSourceVersions!.Select(v => (v.Sequence, v.Status, v.TextBytes, v.ContentHash)),
            after.LabSourceVersions!.Select(v => (v.Sequence, v.Status, v.TextBytes, v.ContentHash)));
        Assert.Equal("Blameless postmortems.", await lab.Text(1));                         // the stored text itself is unchanged
        var kept = await lab.Host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.Learning.GetValueOrDefault(card.Id));
        Assert.Equal(card, kept);
        Assert.True(kept!.DueAt <= lab.Clock.Now);                                         // still due, still reviewable
        var source = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        Assert.Equal(SourceState.Approved, source.State);                                   // a failure doesn't change the approval
    }
}
