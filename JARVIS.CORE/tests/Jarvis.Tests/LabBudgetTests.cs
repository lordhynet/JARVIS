using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Jarvis.Api;
using Jarvis.Api.Ingestion;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Engineering Lab V12-12 (Phase 0 v1.2 supplement): the Lab's paid path under the shared budget. Concurrent asks never reserve more
// than the lane allows, and the ones refused are recorded unpaid with nothing kept; once the budget is spent, everything the Lab
// already made stays usable without any paid call. All against a fixture provider; nothing reaches a real provider.
public sealed class LabBudgetTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Canvas = "{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5,8]]}],\"removed\":[]}";
    private static readonly string Image = Convert.ToBase64String(ImageInputGatingTests.Png(64, 48, 2_000));

    private sealed class GatedProvider
    {
        public int Calls;
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<HttpResponseMessage> Handle(HttpRequestMessage request)
        {
            Interlocked.Increment(ref Calls);
            await Release.Task;
            var body = JsonSerializer.Serialize(new { status = "completed", usage = new { input_tokens = 900, output_tokens = 30 },
                output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = "Use a queue." } } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static WebApplicationFactory<Program> Host(ProviderFactory root, string interactiveLimitUsd) => root.WithWebHostBuilder(b =>
    {
        b.UseSetting(LabAskService.EnabledKey, "true");
        b.UseSetting("AI:LabAsk:Model", "gpt-4.1-mini"); b.UseSetting("AI:LabAsk:RateCardModel", "gpt-4.1-mini");
        b.UseSetting("AI:LabAsk:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
        b.UseSetting("AI:LabAsk:InputUsdPerMillion", "0.4"); b.UseSetting("AI:LabAsk:OutputUsdPerMillion", "1.6");
        b.UseSetting($"AI:LabAsk:{RateCard.ImageInputTokensMaxKey}", "1600");
        b.UseSetting(ConfigKeys.InteractiveLimitUsd, interactiveLimitUsd);
    });

    private static async Task<(Guid Notebook, Guid Incarnation)> Notebook(IServiceProvider services)
    {
        var id = Guid.NewGuid();
        var created = await services.GetRequiredService<LabNotebookService>().CreateAsync(Owner, new(Guid.NewGuid(), id, "Write path", Canvas));
        return (id, created.Incarnation);
    }

    private static LabAskInput Input(Guid incarnation, string question) => new(Guid.NewGuid(), incarnation, 1, ["a"], question, Image, null);

    [Fact]
    public async Task Concurrent_asks_never_reserve_more_than_the_lane_allows_and_refused_ones_keep_nothing()
    {
        var provider = new GatedProvider();
        using var root = new ProviderFactory(provider.Handle);
        // Each ask reserves about $0.015 (its text bound plus one image at the route's maximum); the lane allows $0.05, so three fit.
        using var host = Host(root, "0.05");
        var services = host.Services; var asks = services.GetRequiredService<LabAskService>();
        var (notebook, incarnation) = await Notebook(services);
        var state = services.GetRequiredService<IRuntimeStore>();
        var refused = 0; var peak = 0m;
        var tasks = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            try { return await asks.AskAsync(Owner, notebook, Input(incarnation, $"Question {i}?")); }
            catch (DomainException error) when (error.StatusCode == 429) { Interlocked.Increment(ref refused); return null; }
        })).ToArray();
        // Every ask either reached the provider (held there, its reservation still open) or was refused; then the peak is measured.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (Volatile.Read(ref provider.Calls) + Volatile.Read(ref refused) < 10 && DateTime.UtcNow < deadline) await Task.Delay(20);
        peak = await state.ReadAsync(s => s.UsageReservations.Values.Where(r => r.ActualUsd is null).Sum(r => r.ReservedUsd));
        provider.Release.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(10, provider.Calls + refused);
        Assert.True(provider.Calls is > 0 and < 10, $"{provider.Calls} asks reached the provider");
        Assert.True(peak <= 0.05m, $"peak reservation {peak}");
        Assert.Equal(provider.Calls, results.Count(r => r is { State: LabAskState.Stored }));
        var export = await services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal(provider.Calls, export.LabNotebookOverlays!.Count);
        // The refused asks are recorded, unpaid, with no reservation and no note.
        var refusedRecords = export.LabAskRequests!.Where(r => r.State == LabAskState.Refused).ToArray();
        Assert.Equal(refused, refusedRecords.Length);
        Assert.All(refusedRecords, r => Assert.Equal((false, (Guid?)null, (Guid?)null), (r.Paid, r.ReservationId, r.OverlayId)));
    }

    [Fact]
    public async Task With_the_budget_spent_everything_the_Lab_already_made_stays_usable()
    {
        var provider = new GatedProvider(); provider.Release.SetResult();
        using var root = new ProviderFactory(provider.Handle);
        using var host = Host(root, "0.000001");                                   // nothing paid can be reserved
        var services = host.Services;
        var (notebook, incarnation) = await Notebook(services);
        var store = services.GetRequiredService<ICoreTransaction>();
        // A note made earlier, and an ordinary practice card.
        var kept = Guid.NewGuid();
        await store.ExecuteAsync(async w =>
        {
            await w.AddLabOverlayAsync(new(LabNotebookService.OwnerScope, kept, notebook, incarnation, Guid.NewGuid(), 1, "Use a queue.", null,
                LabOverlayStatus.Proposed, 1, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return 0;
        });
        LearningItem card;
        using (PrivacyContext.Enter((await services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch))
            card = await services.GetRequiredService<LearningService>().CreateAsync(new CreateLearningRequest(LearningDomain.SystemDesign, "What is a queue for?",
                "Smoothing bursts.", Guid.NewGuid()), default);

        // A new question is refused by the budget before any call, and recorded unpaid.
        var request = Input(incarnation, "Is this right?");
        var error = await Assert.ThrowsAsync<DomainException>(() => services.GetRequiredService<LabAskService>().AskAsync(Owner, notebook, request));
        Assert.Equal(429, error.StatusCode);
        Assert.Contains("Existing results and unpaid practice remain available", error.Message);
        Assert.Equal(0, provider.Calls);
        var recorded = await store.ExecuteAsync(w => w.ReadLabAskRequestAsync(LabNotebookService.OwnerScope, request.RequestId));
        Assert.Equal((LabAskState.Refused, false), (recorded!.State, recorded.Paid));

        // Everything already made still works, with no paid call: the notes, a decision, saving the drawing, and reviewing a card.
        var notes = services.GetRequiredService<LabNoteService>();
        Assert.Equal([kept], (await notes.ListAsync(Owner, notebook)).Select(n => n.Id));
        Assert.Equal(LabOverlayStatus.Accepted, (await notes.DecideAsync(Owner, notebook, kept, Guid.NewGuid(), LabOverlayDecision.Accept, 1)).Note!.Status);
        await services.GetRequiredService<LabNotebookService>().SaveCanvasAsync(Owner, notebook, new(Guid.NewGuid(), incarnation, 1, Canvas));
        using (PrivacyContext.Enter((await services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch))
            await services.GetRequiredService<LearningService>().ReviewAsync(card.Id, new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Good, 3), default);
        Assert.Equal(0, provider.Calls);
        Assert.Empty(await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.UsageReservations.Values.ToArray()));
    }
}
