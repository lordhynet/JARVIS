using System.Net;
using System.Text;
using System.Text.Json;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0048 through the real shared paid path (TextReasoningService and the OpenAI adapter, ADR 0044 reservation and settlement), with a
// fixture HTTP handler standing in for the provider: no network and no paid call. LDERIV1 and LDERIV2.
public sealed class LabDerivationPaidPathTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Book = "google-sre-book";
    private const string Page = "Service level objectives give a team a shared target for reliability. Monitoring should alert on symptoms that users notice, " +
        "not on every internal cause. Toil is repetitive manual work that scales with the size of the service.";

    private sealed class Provider
    {
        public int Calls;
        public int? MaxOutputTokens;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Reply = LabDerivationServiceTests.Good();
        public Task<HttpResponseMessage> Handle(HttpRequestMessage request)
        {
            Calls++;
            if (request.Content is not null) {
                using var sent = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                MaxOutputTokens = sent.RootElement.TryGetProperty("max_output_tokens", out var cap) ? cap.GetInt32() : null;
            }
            var body = JsonSerializer.Serialize(new
            {
                status = "completed", usage = new { input_tokens = 900, output_tokens = 400 },
                output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = Reply } } } }
            });
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Status == HttpStatusCode.OK ? body : "{\"error\":\"upstream\"}", Encoding.UTF8, "application/json") });
        }
    }

    private sealed record Lab(ProviderFactory Root, WebApplicationFactory<Program> Host, Provider Provider) : IDisposable
    {
        public LabDerivationService Lessons => Host.Services.GetRequiredService<LabDerivationService>();
        public IRuntimeStore Runtime => Host.Services.GetRequiredService<IRuntimeStore>();
        public Task<CoreDataExport> Export() => Host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        public void Dispose() { Host.Dispose(); Root.Dispose(); }
    }

    private static async Task<Lab> Build(Action<Microsoft.AspNetCore.Hosting.IWebHostBuilder>? extra = null)
    {
        var provider = new Provider();
        var root = new ProviderFactory(provider.Handle);
        var host = root.WithWebHostBuilder(b =>
        {
            b.UseSetting(LabDerivationService.EnabledKey, "true");
            b.UseSetting("AI:LabDerivation:Model", "gpt-4.1-mini"); b.UseSetting("AI:LabDerivation:RateCardModel", "gpt-4.1-mini");
            b.UseSetting("AI:LabDerivation:RateCardDate", TestBudgetSource.RateCardDate);
            b.UseSetting("AI:LabDerivation:InputUsdPerMillion", "0.4"); b.UseSetting("AI:LabDerivation:OutputUsdPerMillion", "1.6");
            extra?.Invoke(b);
        });
        var sources = host.Services.GetRequiredService<LabSourceService>();
        var book = (await sources.ListAsync(Owner)).Single(x => x.Key == Book);
        book = await sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, book.Revision, Requested: SourceOperation.StoreFull | SourceOperation.DeriveExercise));
        await sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
        await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w =>
        {
            var terms = (await w.ReadCurrentLabSourceTermsAsync(LabSourceService.OwnerScope, Book))!;
            await w.AddLabSourceVersionAsync(new(LabSourceService.OwnerScope, Book, 1, "https://sre.google/sre-book/service-level-objectives/", "u1", new string('c', 64),
                "Service Level Objectives", LabStoredMode.Full, Page, Encoding.UTF8.GetByteCount(Page), DateTimeOffset.UtcNow, terms.Sequence, terms.Licence,
                terms.PrivateUseOnly, LabSourceVersionStatus.Stored));
            return 0;
        });
        return new(root, host, provider);
    }

    private static async Task<string> Everything(Lab lab) =>
        JsonSerializer.Serialize(await lab.Export()) + JsonSerializer.Serialize(await lab.Runtime.ReadAsync(s => s.ProviderResults));

    // GSG-M1: the lesson keeps its 2,000-token request by default, and an owner-reviewed profile cap (for a thinking model) governs.
    [Theory]
    [InlineData(null, 2000)]
    [InlineData("16384", 16384)]
    public async Task The_lesson_output_cap_is_the_reviewed_profile_cap_when_one_is_set(string? configured, int expected)
    {
        using var lab = await Build(b => { if (configured is not null) b.UseSetting("AI:LabDerivation:MaxOutputTokens", configured); });
        await lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1);
        Assert.Equal(expected, lab.Provider.MaxOutputTokens);
    }

    [Fact]
    public async Task A_stored_lesson_is_paid_from_its_settled_reservation_and_leaves_no_raw_reply_behind()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        var done = await lab.Lessons.DeriveAsync(Owner, id, Book, 1);
        var reservation = await lab.Runtime.ReadAsync(s => s.UsageReservations[id]);
        Assert.Equal((LabDerivationState.Stored, true, (Guid?)id), (done.State, done.Paid, done.ReservationId));
        Assert.True(reservation.ActualUsd > 0m);
        Assert.False(await lab.Runtime.ReadAsync(s => s.ProviderResults.ContainsKey(id)));             // LDERIV2: nothing cached
        Assert.Contains("Reliability targets", await Everything(lab));                                  // only in the stored lesson
        // Excluding the source withdraws the lesson, and then its text is nowhere.
        var sources = lab.Host.Services.GetRequiredService<LabSourceService>();
        var book = (await sources.ListAsync(Owner)).Single(x => x.Key == Book);
        await sources.ApplyAsync(Owner, Book, new(LabSourceAction.Exclude, book.Revision));
        Assert.DoesNotContain("Reliability targets", await Everything(lab));
        Assert.Equal(1, lab.Provider.Calls);
    }

    [Fact]
    public async Task A_rejected_answer_is_paid_but_none_of_its_text_is_kept_anywhere()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        lab.Provider.Reply = LabDerivationServiceTests.Good("Toil is repetitive manual work that scales with the size of the service, copied straight from the page.");
        var done = await lab.Lessons.DeriveAsync(Owner, id, Book, 1);
        Assert.Equal((LabDerivationState.Rejected, "Originality", true), (done.State, done.RejectedCheck, done.Paid));
        var everything = await Everything(lab);
        Assert.DoesNotContain("copied straight from the page", everything);
        Assert.DoesNotContain("Reliability targets", everything);
        Assert.False(await lab.Runtime.ReadAsync(s => s.ProviderResults.ContainsKey(id)));
    }

    [Fact]
    public async Task A_provider_failure_after_the_reservation_stays_dispatched_and_a_replay_is_a_conflict()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        lab.Provider.Status = HttpStatusCode.BadGateway;
        await Assert.ThrowsAsync<DomainException>(() => lab.Lessons.DeriveAsync(Owner, id, Book, 1));
        var (attempt, reservation) = await lab.Runtime.ReadAsync(s => (s.ProviderAttempts[id], s.UsageReservations.GetValueOrDefault(id)));
        var recorded = await lab.Host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabDerivationRequestAsync(LabSourceService.OwnerScope, id));
        // The shared path holds the worst case until reconciliation; the request says it isn't finished.
        Assert.Equal(ProviderAttemptOutcome.Uncertain, attempt.Outcome);
        Assert.NotNull(reservation); Assert.Null(reservation!.ActualUsd);
        Assert.Equal((LabDerivationState.Dispatched, (DateTimeOffset?)null, (Guid?)id, false), (recorded!.State, recorded.CompletedAt, recorded.ReservationId, recorded.Paid));
        var replay = await Assert.ThrowsAsync<DomainException>(() => lab.Lessons.DeriveAsync(Owner, id, Book, 1));
        Assert.Equal(409, replay.StatusCode);
        Assert.Equal(1, lab.Provider.Calls);
    }

    [Fact]
    public async Task The_global_paid_pause_refuses_before_any_reservation_and_is_recorded_unpaid()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        await lab.Runtime.UpdateAsync(s => { s.AgentControls = s.AgentControls with { PaidAiPaused = true }; return true; });
        await Assert.ThrowsAsync<DomainException>(() => lab.Lessons.DeriveAsync(Owner, id, Book, 1));
        var recorded = await lab.Host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabDerivationRequestAsync(LabSourceService.OwnerScope, id));
        Assert.Equal((LabDerivationState.Refused, false, (Guid?)null), (recorded!.State, recorded.Paid, recorded.ReservationId));
        Assert.NotNull(recorded.CompletedAt);
        Assert.Equal(0, lab.Provider.Calls);
        Assert.False(await lab.Runtime.ReadAsync(s => s.UsageReservations.ContainsKey(id)));
    }
}
