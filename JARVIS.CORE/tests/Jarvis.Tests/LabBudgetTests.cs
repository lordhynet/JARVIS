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
using Jarvis.Orchestrator.Workflows;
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

    // An ask is reserved in the interactive lane alongside every other open reservation there: one that would take the lane past its
    // limit is refused before any call, recorded unpaid with nothing kept. (The budget's own atomicity under concurrent reservations
    // is covered by PaidAiTests and, across hosts, by PostgresBudgetPolicyTests.)
    [Fact]
    public async Task An_ask_counts_against_the_interactive_lane_and_one_past_its_limit_is_refused_unpaid()
    {
        var provider = new GatedProvider(); provider.Release.SetResult();
        using var root = new ProviderFactory(provider.Handle);
        using var host = Host(root, "0.05");
        var services = host.Services; var asks = services.GetRequiredService<LabAskService>();
        var (notebook, incarnation) = await Notebook(services);
        // Other open interactive work already holds $0.03 of the $0.05 lane.
        var budget = services.GetRequiredService<UsageBudget>();
        var limits = services.GetRequiredService<RateCard>().ReadText(LabAskService.Profile, TextCapability.Conversation, ReasoningDataClass.Personal).Limits;
        await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), "gpt-4.1-mini", 0.03m, limits, default, UsageLane.Interactive, "openai");
        // One ask (about $0.015) fits and is answered.
        var first = await asks.AskAsync(Owner, notebook, Input(incarnation, "Question one?"));
        Assert.Equal(LabAskState.Stored, first.State);
        // Hold that ask's cost open again as another in-flight ask would, and a second ask no longer fits.
        await budget.ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), "gpt-4.1-mini", 0.015m, limits, default, UsageLane.Interactive, "openai");
        var second = Input(incarnation, "Question two?");
        var error = await Assert.ThrowsAsync<DomainException>(() => asks.AskAsync(Owner, notebook, second));
        Assert.Equal(429, error.StatusCode);
        Assert.Equal(1, provider.Calls);
        var recorded = await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabAskRequestAsync(LabNotebookService.OwnerScope, second.RequestId));
        Assert.Equal((LabAskState.Refused, false, (Guid?)null, (Guid?)null), (recorded!.State, recorded.Paid, recorded.ReservationId, recorded.OverlayId));
        Assert.Single((await services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow)).LabNotebookOverlays!);
        Assert.False(await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.UsageReservations.ContainsKey(second.RequestId)));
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
