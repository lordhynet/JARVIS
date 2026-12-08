using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Ingestion;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0050 §1–§5: select-and-ask through the real paid path against a fixture provider. One explicit request; everything is
// checked and recorded before any spend; the answer becomes one proposed note against the asked revision, or is discarded with
// nothing kept when the drawing changed, the notebook went, a bound was reached or the reply isn't a short plain-text note.
public sealed class LabAskServiceTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Canvas = "{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5,8]]},{\"id\":\"c\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5,8]]}],\"removed\":[]}";
    private static readonly byte[] Image = ImageInputGatingTests.Png(400, 300, 5_000);

    private sealed class Provider
    {
        public int Calls;
        public string Reply = "Put a queue between the API and the writer so bursts don't block.";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public Func<Task>? During;
        public JsonElement Last;
        public async Task<HttpResponseMessage> Handle(HttpRequestMessage request)
        {
            Calls++;
            Last = (await request.Content!.ReadFromJsonAsync<JsonElement>()).Clone();
            if (During is not null) await During();
            if (Status != HttpStatusCode.OK) return new HttpResponseMessage(Status) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            var body = JsonSerializer.Serialize(new { status = "completed", usage = new { input_tokens = 900, output_tokens = 30 },
                output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = Reply } } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed record Lab(ProviderFactory Root, WebApplicationFactory<Program> Host, Provider Provider, LabAskService Asks, LabNotebookService Notebooks,
        Guid Notebook, Guid Incarnation) : IDisposable
    {
        public void Dispose() { Host.Dispose(); Root.Dispose(); }
        public LabAskInput Input(Guid? request = null, string question = "Is this the right shape for the write path?", long revision = 1,
            string[]? strokes = null, string? image = null) =>
            new(request ?? Guid.NewGuid(), Incarnation, revision, strokes ?? ["c", "a"], question, image ?? Convert.ToBase64String(Image), new(10, 20, 300, 120));
        public Task<LabAskResult> Ask(LabAskInput input) => Asks.AskAsync(Owner, Notebook, input);
        public Task<LabAskRequestRecord?> Request(Guid id) => Host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabAskRequestAsync(LabNotebookService.OwnerScope, id));
        public Task<IReadOnlyList<LabOverlayRecord>> Notes() => Host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ListLabOverlaysAsync(LabNotebookService.OwnerScope, Notebook));
    }

    private static async Task<Lab> Build(bool enabled = true)
    {
        var provider = new Provider();
        var root = new ProviderFactory(provider.Handle);
        var host = root.WithWebHostBuilder(b =>
        {
            b.UseSetting(LabAskService.EnabledKey, enabled ? "true" : "false");
            b.UseSetting("AI:LabAsk:Model", "gpt-4.1-mini"); b.UseSetting("AI:LabAsk:RateCardModel", "gpt-4.1-mini");
            b.UseSetting("AI:LabAsk:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
            b.UseSetting("AI:LabAsk:InputUsdPerMillion", "0.4"); b.UseSetting("AI:LabAsk:OutputUsdPerMillion", "1.6");
            b.UseSetting($"AI:LabAsk:{RateCard.ImageInputTokensMaxKey}", "1600");
        });
        var notebooks = host.Services.GetRequiredService<LabNotebookService>();
        var id = Guid.NewGuid();
        var created = await notebooks.CreateAsync(Owner, new(Guid.NewGuid(), id, "Write path", Canvas));
        return new(root, host, provider, host.Services.GetRequiredService<LabAskService>(), notebooks, id, created.Incarnation);
    }

    private static async Task<(int, string)> Refusal(Func<Task> act) { var e = await Assert.ThrowsAsync<DomainException>(act); return (e.StatusCode, e.Message); }

    // ADR 0075 (RLT-L1): once retention retires a request to a tombstone, the same request id is refused with 410 and never calls again.
    [Fact]
    public async Task A_retired_ask_request_id_is_refused_with_410_and_never_calls_the_model_again()
    {
        using var lab = await Build(); var input = lab.Input();
        await lab.Ask(input);
        Assert.Equal(1, lab.Provider.Calls);
        var transaction = lab.Host.Services.GetRequiredService<ICoreTransaction>();
        await transaction.ExecuteAsync(async w =>
        {
            var recorded = (await w.ReadLabAskRequestAsync(LabNotebookService.OwnerScope, input.RequestId))!;
            await w.SaveLabAskRequestAsync(recorded with { State = LabAskState.Retired, Origin = null, ModelRoute = null, Reason = null });
            return true;
        });
        Assert.Equal((410, Jarvis.Orchestrator.Lab.LabRetention.RetiredRequest), await Refusal(() => lab.Ask(input)));
        Assert.Equal(410, (await Refusal(() => lab.Ask(input with { Question = "A different question?" }))).Item1);   // whatever is sent
        Assert.Equal(1, lab.Provider.Calls);
        Assert.Equal(LabAskState.Retired, (await lab.Request(input.RequestId))!.State);
    }

    [Fact]
    public async Task An_ask_sends_the_question_and_image_and_stores_one_proposed_note_and_a_replay_never_calls_again()
    {
        using var lab = await Build(); var input = lab.Input();
        var result = await lab.Ask(input);
        Assert.Equal((LabAskState.Stored, LabOverlayStatus.Proposed, 1L, new LabOverlayAnchor(10, 20, 300, 120)),
            (result.State, result.Note!.Status, result.Note.ProposedAgainstRevision, result.Note.Anchor!));
        Assert.Equal(lab.Provider.Reply, result.Note.Text);
        // What was sent: the fixed instruction, the question and the image at high detail; nothing else of the notebook.
        Assert.Equal(LabAskService.Instruction, lab.Provider.Last.GetProperty("instructions").GetString());
        var parts = lab.Provider.Last.GetProperty("input").EnumerateArray().Last().GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal("Is this the right shape for the write path?", parts[0].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Image), parts[1].GetProperty("image_url").GetString());
        Assert.DoesNotContain("strokes", lab.Provider.Last.GetRawText());
        var recorded = (await lab.Request(input.RequestId))!;
        Assert.Equal((LabAskState.Stored, true, "openai/gpt-4.1-mini", result.Note.Id, (string?)null),
            (recorded.State, recorded.Paid, recorded.ModelRoute, recorded.OverlayId!.Value, recorded.Origin));
        Assert.Equal(LabAskService.SelectionHash(["a", "c"], input.Question, Image), recorded.SelectionHash);
        // Replay: the recorded outcome, never a second call. The same id for another question is a conflict.
        Assert.Equal(result, await lab.Ask(input));
        Assert.Equal(1, lab.Provider.Calls);
        Assert.Equal(409, (await Refusal(() => lab.Ask(input with { Question = "Something else?" }))).Item1);
        // Nothing of the image is kept.
        var everything = JsonSerializer.Serialize(await lab.Host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow)) +
            await lab.Host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => JsonSerializer.Serialize(s));
        Assert.DoesNotContain(Convert.ToBase64String(Image)[..40], everything);
    }

    [Fact]
    public async Task Every_refusal_comes_before_anything_is_recorded_or_spent()
    {
        using var off = await Build(enabled: false);
        Assert.Equal(503, (await Refusal(() => off.Ask(off.Input()))).Item1);
        using var lab = await Build();
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input(question: "")))).Item1);
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input(question: new string('q', 501))))).Item1);
        Assert.Equal((400, "A selected stroke ID is missing."), await Refusal(() => lab.Ask(lab.Input(strokes: ["a", ""]))));   // LCINV-L1
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input(strokes: ["a", "zz"])))).Item1);                  // not in the drawing
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input(image: "not base64!")))).Item1);
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input(image: Convert.ToBase64String(ImageInputGatingTests.Png(2000, 10)))))).Item1);
        Assert.Equal((409, "Your drawing changed since you selected. Select again."), await Refusal(() => lab.Ask(lab.Input(revision: 2))));
        Assert.Equal(410, (await Refusal(() => lab.Asks.AskAsync(Owner, lab.Notebook, lab.Input() with { Incarnation = Guid.NewGuid() }))).Item1);
        // LASK-L1: an oversized base64 string is refused before decoding, and the anchor must be a real box.
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input(image: new string('A', LabAskService.MaximumImageBase64 + 4))))).Item1);
        Assert.Equal((400, "The note's position isn't a valid box."), await Refusal(() => lab.Ask(lab.Input() with { Anchor = new(0, 0, 0, 10) })));
        Assert.Equal(400, (await Refusal(() => lab.Ask(lab.Input() with { Anchor = new(float.NaN, 0, 10, 10) }))).Item1);
        Assert.Equal(403, (await Refusal(() => lab.Asks.AskAsync(new(false, "lab-phone", "hash", LabProtocol.Unlocked), lab.Notebook, lab.Input()))).Item1);
        Assert.Equal(0, lab.Provider.Calls);
        Assert.Null((await lab.Host.Services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow)).LabAskRequests);
        Assert.Empty(await lab.Host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.UsageReservations.Values.ToArray()));
    }

    // LASK1: a replay returns its recorded answer whatever the drawing holds now; a fresh ask on a deleted notebook is 410.
    [Fact]
    public async Task A_replay_returns_its_answer_after_the_strokes_are_erased_or_the_notebook_deleted()
    {
        using var lab = await Build(); var input = lab.Input();
        var first = await lab.Ask(input);
        const string Erased = "{\"v\":1,\"strokes\":[{\"id\":\"c\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5,8]]}],\"removed\":[\"a\"]}";
        await lab.Notebooks.SaveCanvasAsync(Owner, lab.Notebook, new(Guid.NewGuid(), lab.Incarnation, 1, Erased));
        var afterErase = await lab.Ask(input);
        Assert.Equal((LabAskState.Stored, first.Note!.Id), (afterErase.State, afterErase.Note!.Id));
        Assert.Equal(LabOverlayStatus.Stale, afterErase.Note.Status);                                    // the save staled it
        await lab.Notebooks.DeleteAsync(Owner, lab.Notebook, new(Guid.NewGuid(), lab.Incarnation, 2));
        var afterDelete = await lab.Ask(input);
        Assert.Equal((LabAskState.Stored, (LabNoteView?)null), (afterDelete.State, afterDelete.Note));      // its note went with the notebook
        Assert.Equal(1, lab.Provider.Calls);
        Assert.Equal((410, "This notebook was deleted."), await Refusal(() => lab.Ask(lab.Input(revision: 3))));
    }

    [Fact]
    public async Task Twenty_waiting_notes_refuse_another_question_before_any_spend()
    {
        using var lab = await Build();
        await lab.Host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w =>
        {
            for (var i = 0; i < LabAskLimits.ProposedPerNotebook; i++)
                await w.AddLabOverlayAsync(new(LabNotebookService.OwnerScope, Guid.NewGuid(), lab.Notebook, lab.Incarnation, Guid.NewGuid(), 1, $"Note {i}", null,
                    LabOverlayStatus.Proposed, 1, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return 0;
        });
        Assert.Equal(409, (await Refusal(() => lab.Ask(lab.Input()))).Item1);
        Assert.Equal(0, lab.Provider.Calls);
    }

    [Fact]
    public async Task A_save_during_the_call_discards_the_answer_with_nothing_kept()
    {
        using var lab = await Build(); var input = lab.Input();
        lab.Provider.During = () => lab.Notebooks.SaveCanvasAsync(Owner, lab.Notebook, new(Guid.NewGuid(), lab.Incarnation, 1, Canvas));
        var result = await lab.Ask(input);
        Assert.Equal((LabAskState.Discarded, "Your drawing changed during the question.", (LabNoteView?)null), (result.State, result.Reason, result.Note));
        Assert.Empty(await lab.Notes());
        Assert.True((await lab.Request(input.RequestId))!.Paid);
    }

    [Fact]
    public async Task Deleting_the_notebook_during_the_call_discards_the_answer()
    {
        using var lab = await Build();
        lab.Provider.During = () => lab.Notebooks.DeleteAsync(Owner, lab.Notebook, new(Guid.NewGuid(), lab.Incarnation, 1));
        var result = await lab.Ask(lab.Input());
        Assert.Equal((LabAskState.Discarded, (LabNoteView?)null), (result.State, result.Note));
        Assert.Empty(await lab.Notes());
    }

    [Theory]
    [InlineData("<b>Use a queue</b>")]
    [InlineData("LONG")]
    public async Task A_reply_that_isnt_a_short_plain_text_note_is_discarded(string reply)
    {
        using var lab = await Build(); lab.Provider.Reply = reply == "LONG" ? new string('x', LabAskLimits.NoteMax + 1) : reply;
        var result = await lab.Ask(lab.Input());
        Assert.Equal((LabAskState.Discarded, (LabNoteView?)null), (result.State, result.Note));
        Assert.Empty(await lab.Notes());
    }

    [Fact]
    public async Task An_unknown_provider_outcome_stays_open_and_is_never_retried()
    {
        using var lab = await Build(); lab.Provider.Status = HttpStatusCode.InternalServerError; var input = lab.Input();
        await Assert.ThrowsAsync<DomainException>(() => lab.Ask(input));
        Assert.Equal(LabAskState.Dispatched, (await lab.Request(input.RequestId))!.State);
        Assert.Equal(409, (await Refusal(() => lab.Ask(input))).Item1);
        Assert.Equal(1, lab.Provider.Calls);
        Assert.Empty(await lab.Notes());
    }

    [Fact]
    public async Task The_route_needs_the_epoch_and_answers_with_the_note()
    {
        using var lab = await Build();
        using var owner = lab.Host.CreateClient();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var route = $"{LabEndpoints.Prefix}/notebooks/{lab.Notebook}/ask";
        Assert.Equal((HttpStatusCode)428, (await owner.PostAsJsonAsync(route, lab.Input())).StatusCode);
        var status = await lab.Host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await owner.PostAsJsonAsync(route, lab.Input());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(LabAskState.Stored, (await response.Content.ReadFromJsonAsync<LabAskResult>(LifeScenarioTests.Json))!.State);
    }
}
