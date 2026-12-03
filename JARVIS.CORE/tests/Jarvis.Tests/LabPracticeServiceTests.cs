using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Api.Voice;
using Jarvis.Orchestrator.Coaching;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0049 §3: an accepted lesson's question becomes one recall card in the existing card store, with its provenance, in the same
// transaction as the lesson's change. Re-checked eligibility, the source's topic, deduplication, the bound, replay, the review
// restriction, and the two readers that must never see a Lab card unlabelled.
public sealed class LabPracticeServiceTests
{
    internal static readonly LabActor Owner = new(true, null, null);
    private const string Book = "google-sre-book";
    internal const string Prompt = "How would you set a first reliability target?";

    internal sealed record Lab(JarvisApiFactory Host, LabSourceService Sources, LabPracticeService Practice, ICoreTransaction Store, long Epoch) : IDisposable
    {
        public void Dispose() => Host.Dispose();
        public Task<CoreDataExport> Export() => Host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        public Task<LabPublishResult> Publish(Guid item, Guid request, int revision = 1)
        {
            using (PrivacyContext.Enter(Epoch)) return Practice.PublishAsync(Owner, item, request, revision);
        }
        public Task<LabDerivedItemRecord> Item(Guid id) => Store.ExecuteAsync(async w => (await w.ReadLabDerivedItemAsync(LabSourceService.OwnerScope, id))!);
    }

    // An approved source with a stored page under the current terms, a practice topic, and accepted lessons on that page.
    internal static async Task<(Lab Lab, Guid[] Items)> Build(int items = 1, bool topic = true, string prompt = Prompt)
    {
        var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>(); var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var sources = new LabSourceService(store, privacy, TimeProvider.System);
        var lab = new Lab(host, sources, new LabPracticeService(store, TimeProvider.System), store, (await privacy.StatusAsync()).Epoch);
        var book = (await sources.ListAsync(Owner)).Single(x => x.Key == Book);
        book = await sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, book.Revision, Requested: SourceOperation.StoreFull | SourceOperation.DeriveExercise));
        book = await sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
        if (topic) await sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, book.Revision, PracticeDomain: LearningDomain.ProductionDevOps));
        var ids = Enumerable.Range(0, items).Select(_ => Guid.NewGuid()).ToArray();
        await store.ExecuteAsync(async w =>
        {
            var terms = (await w.ReadCurrentLabSourceTermsAsync(LabSourceService.OwnerScope, Book))!;
            await w.AddLabSourceVersionAsync(new(LabSourceService.OwnerScope, Book, 1, "https://sre.google/sre-book/service-level-objectives/", "u1", new string('c', 64),
                "Service Level Objectives", LabStoredMode.Full, "page", 4, DateTimeOffset.UtcNow, terms.Sequence, terms.Licence, terms.PrivateUseOnly, LabSourceVersionStatus.Stored));
            for (var i = 0; i < ids.Length; i++)
                await w.AddLabDerivedItemAsync(new(LabSourceService.OwnerScope, ids[i], Guid.NewGuid(), Book, 1, new string('c', 64), terms.Sequence, terms.Licence,
                    "Site Reliability Engineering, Google (CC BY-NC-ND 4.0) https://sre.google/sre-book/service-level-objectives/", true, "fixture/fixture-model",
                    LabDerivedItemStatus.Accepted, Content(i == 0 ? prompt : $"{prompt} Variant {i}?"), 100, DateTimeOffset.UtcNow, 1));
            return 0;
        });
        return (lab, ids);
    }

    private static string Content(string prompt) => System.Text.Json.JsonSerializer.Serialize(new LabDerivedAnswer(
        new LabDerivedLesson("Reliability targets", [new("p", "q")]),
        new LabDerivedQuestion(prompt, "Start from user journeys; measure; agree a target.", ["Which signal would you alert on?", "How would you review it?"])));

    private static async Task<(int, string)> Refusal(Func<Task> act) { var e = await Assert.ThrowsAsync<DomainException>(act); return (e.StatusCode, e.Message); }

    [Fact]
    public async Task Publishing_makes_one_labelled_card_and_marks_the_lesson_in_practice()
    {
        var (lab, items) = await Build(); using var _ = lab; var request = Guid.NewGuid();
        var result = await lab.Publish(items[0], request);
        var card = result.Card;
        Assert.Equal((LearningDomain.ProductionDevOps, Prompt), (card.Domain, card.Prompt));
        Assert.Equal("Start from user journeys; measure; agree a target.\n\nFollow-ups:\n- Which signal would you alert on?\n- How would you review it?", card.Answer);
        Assert.Equal(new LabProvenance(items[0], "Site Reliability Engineering (2017)", result.Item.Attribution, "CC BY-NC-ND 4.0", true), card.LabProvenance);
        Assert.Null(card.GeneratedQuestionId);
        Assert.Equal((LabDerivedItemStatus.Published, 2, card.Id, request, LearningDomain.ProductionDevOps, LabPracticeService.PromptHash(Prompt)),
            (result.Item.Status, result.Item.Revision, result.Item.CardId!.Value, result.Item.PublishRequestId!.Value, result.Item.PublishedDomain!.Value, result.Item.PromptHash));
        Assert.Equal(result.Item, await lab.Item(items[0]));

        // The card is in the existing store and its creation receipt carries the same provenance.
        var export = await lab.Export();
        Assert.Equal(card, export.Learning!.Single(x => x.Id == card.Id));
        await lab.Store.ExecuteAsync(w => { Assert.Equal(card, w.Runtime.CreationReceipts[request].Result); return Task.FromResult(0); });

        // Replay: the same card, nothing new. A different request for a published lesson is refused.
        Assert.Equal(result, await lab.Publish(items[0], request));
        Assert.Single((await lab.Export()).Learning!, x => x.LabProvenance is not null);
        Assert.Equal((409, "That lesson is already in practice."), await Refusal(() => lab.Publish(items[0], Guid.NewGuid(), 2)));
    }

    [Fact]
    public async Task Only_an_accepted_lesson_at_the_expected_revision_with_an_eligible_source_and_a_topic_is_published()
    {
        var (lab, items) = await Build(items: 2); using var _ = lab;
        Assert.Equal(404, (await Refusal(() => lab.Publish(Guid.NewGuid(), Guid.NewGuid()))).Item1);
        Assert.Equal((409, "That lesson changed. Reload it."), await Refusal(() => lab.Publish(items[0], Guid.NewGuid(), revision: 5)));
        await lab.Store.ExecuteAsync(async w =>
        {
            var item = (await w.ReadLabDerivedItemAsync(LabSourceService.OwnerScope, items[1]))!;
            await w.SaveLabDerivedItemAsync(item with { Status = LabDerivedItemStatus.Draft, Revision = 2 });
            return 0;
        });
        Assert.Equal((409, "Only an accepted lesson can be put into practice."), await Refusal(() => lab.Publish(items[1], Guid.NewGuid(), 2)));
        // A paused source, then a restored-to-proposed one, refuse.
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        book = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Pause, book.Revision));
        Assert.Equal((409, "That lesson's source isn't approved for lessons."), await Refusal(() => lab.Publish(items[0], Guid.NewGuid())));
        Assert.Empty((await lab.Export()).Learning ?? []);
        Assert.Equal(LabDerivedItemStatus.Accepted, (await lab.Item(items[0])).Status);

        var (noTopic, ids) = await Build(topic: false); using var __ = noTopic;
        Assert.Equal((409, "Set this source's practice topic first."), await Refusal(() => noTopic.Publish(ids[0], Guid.NewGuid())));
    }

    [Fact]
    public async Task A_later_terms_check_or_a_purged_page_refuses()
    {
        var (lab, items) = await Build(); using var _ = lab;
        // LPUB-L2: an immaterial terms re-check keeps the source approved, but the lesson was made under the earlier terms.
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        book = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, book.Revision,
            Terms: book.Terms! with { Reviewer = "owner, rechecked", CheckedOn = new DateOnly(2027, 1, 5) }));
        Assert.Equal(SourceState.Approved, book.State);
        Assert.Equal((409, "That lesson's page isn't stored under the current terms."), await Refusal(() => lab.Publish(items[0], Guid.NewGuid())));
        var (purged, ids) = await Build(); using var __ = purged;
        await purged.Store.ExecuteAsync(async w => { await w.PurgeLabSourceTextAsync(LabSourceService.OwnerScope, Book, DateTimeOffset.UtcNow); return 0; });
        Assert.Equal((409, "That lesson's page isn't stored under the current terms."), await Refusal(() => purged.Publish(ids[0], Guid.NewGuid())));
    }

    [Fact]
    public async Task A_request_id_already_used_for_an_ordinary_card_is_refused_and_the_card_is_untouched()
    {
        var (lab, items) = await Build(); using var _ = lab; var request = Guid.NewGuid();
        LearningItem ordinary;
        using (PrivacyContext.Enter(lab.Epoch))
            ordinary = await lab.Host.Services.GetRequiredService<LearningService>().CreateAsync(new CreateLearningRequest(LearningDomain.ProductionDevOps, Prompt,
                "Start from user journeys; measure; agree a target.\n\nFollow-ups:\n- Which signal would you alert on?\n- How would you review it?", request), default);
        Assert.Equal((409, "That request ID was already used."), await Refusal(() => lab.Publish(items[0], request)));
        var kept = (await lab.Export()).Learning!.Single(x => x.Id == ordinary.Id);
        Assert.Null(kept.LabProvenance);
        Assert.Equal(LabDerivedItemStatus.Accepted, (await lab.Item(items[0])).Status);
    }

    [Fact]
    public async Task The_same_question_is_published_once_and_the_bound_refuses()
    {
        var (lab, items) = await Build(items: 2); using var _ = lab;
        await lab.Publish(items[0], Guid.NewGuid());
        // A lesson whose prompt normalises to the same text is a duplicate, whatever its case or punctuation.
        await lab.Store.ExecuteAsync(async w =>
        {
            var item = (await w.ReadLabDerivedItemAsync(LabSourceService.OwnerScope, items[1]))!;
            await w.SaveLabDerivedItemAsync(item with { Content = Content("how WOULD you set a first   reliability target!!"), Revision = 2 });
            return 0;
        });
        Assert.Equal((409, "That question is already in practice."), await Refusal(() => lab.Publish(items[1], Guid.NewGuid(), 2)));
        Assert.Equal(LabPracticeService.PromptHash(Prompt), LabPracticeService.PromptHash("how WOULD you set a first   reliability target!!"));

        // The bound counts published lessons only.
        var (full, ids) = await Build(items: 2); using var __ = full;
        await full.Store.ExecuteAsync(async w =>
        {
            for (var i = 0; i < LabPracticeLimits.PublishedPerOwner; i++)
                await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(Guid.NewGuid(), Guid.NewGuid(), key: "other") with
                    { OwnerScope = LabSourceService.OwnerScope, Status = LabDerivedItemStatus.Published, PromptHash = i.ToString("x64") });
            return 0;
        });
        Assert.Equal(409, (await Refusal(() => full.Publish(ids[0], Guid.NewGuid()))).Item1);
    }

    [Fact]
    public async Task A_request_id_is_bound_to_its_lesson_and_a_removed_card_is_never_recreated()
    {
        var (lab, items) = await Build(items: 2); using var _ = lab; var request = Guid.NewGuid();
        var first = await lab.Publish(items[0], request);
        Assert.Equal((409, "That request was used for another lesson."), await Refusal(() => lab.Publish(items[1], request)));
        // Taken out of practice (the removal slice does this; here the store is changed directly): a replay is refused.
        await lab.Store.ExecuteAsync(async w =>
        {
            w.Runtime.Learning.Remove(first.Card.Id);
            await w.SaveLabDerivedItemAsync(first.Item with { Status = LabDerivedItemStatus.Retired, Revision = 3, PromptHash = null });
            return 0;
        });
        Assert.Equal((410, "That lesson has been taken out of practice."), await Refusal(() => lab.Publish(items[0], request)));
        Assert.Empty((await lab.Export()).Learning ?? []);
    }

    [Fact]
    public async Task Only_the_owner_publishes_and_a_request_id_is_required()
    {
        var (lab, items) = await Build(); using var _ = lab;
        Assert.Equal(403, (await Refusal(() => lab.Practice.PublishAsync(new(false, "lab-phone", "hash", "unlocked"), items[0], Guid.NewGuid(), 1))).Item1);
        Assert.Equal(400, (await Refusal(() => lab.Practice.PublishAsync(Owner, items[0], Guid.Empty, 1))).Item1);
    }

    [Fact]
    public async Task A_lesson_in_practice_cant_be_accepted_or_rejected()
    {
        var (lab, items) = await Build(); using var _ = lab;
        await lab.Publish(items[0], Guid.NewGuid());
        var lessons = new LabDerivationService(lab.Store, lab.Host.Services.GetRequiredService<IPrivacyStore>(), new NoModel(), TimeProvider.System,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.Equal(409, (await Refusal(() => lessons.ReviewAsync(Owner, items[0], 2, accept: false))).Item1);
        Assert.Equal(LabDerivedItemStatus.Published, (await lab.Item(items[0])).Status);
    }

    private sealed class NoModel : Jarvis.Orchestrator.Intelligence.ITextReasoningProvider
    {
        public Task<TextReasoningResult> ReasonAsync(TextReasoningTask task, CancellationToken ct) => throw new InvalidOperationException("No model call is expected.");
    }

    [Fact]
    public async Task A_Lab_card_is_never_chosen_as_context_or_served_in_voice_recall()
    {
        var (lab, items) = await Build(); using var _ = lab;
        var card = (await lab.Publish(items[0], Guid.NewGuid())).Card with { DueAt = DateTimeOffset.UtcNow.AddDays(-1) };
        await lab.Store.ExecuteAsync(w => { w.Runtime.Learning[card.Id] = card; return Task.FromResult(0); });
        var selected = ContextSelector.Select(Array.Empty<Story>(), [card], "reliability target", DateTimeOffset.UtcNow);
        Assert.DoesNotContain(selected.Due, x => x.Id == card.Id);
        // Voice recall, driven as the voice tool drives it: with only the due Lab card, nothing is served; an ordinary due card is.
        var services = lab.Host.Services;
        var session = (await services.GetRequiredService<SessionService>().CreateAsync(new(ActivityType.General, "Recall fixture", null))).Id;
        await VoiceToolFixture.OpenAsync(services, session);
        var recall = services.GetRequiredService<VoiceRecallService>();
        Assert.Null(await recall.RunAsync(session, "start", await Say(services, session, "Let's do my review cards."), "None", default));
        // LPUB1: the voice model's context lookups neither count nor list the Lab card.
        var tools = services.GetRequiredService<CoreVoiceTools>();
        var overview = System.Text.Json.JsonDocument.Parse(await tools.ExecuteAsync("core_context", "{\"section\":\"overview\"}", session, new HashSet<Guid>(), default)).RootElement;
        Assert.True(overview.GetProperty("ok").GetBoolean(), overview.ToString());
        Assert.Equal(0, overview.GetProperty("result").GetProperty("dueCards").GetInt32());
        var due = System.Text.Json.JsonDocument.Parse(await tools.ExecuteAsync("core_context", "{\"section\":\"due\"}", session, new HashSet<Guid>(), default)).RootElement;
        Assert.Equal(0, due.GetProperty("result").GetArrayLength());
        // LPUB-L2: nor does the deterministic practice planner schedule it.
        Assert.DoesNotContain((await new Jarvis.Orchestrator.Workflows.PracticePlanProcessor(services.GetRequiredService<IRuntimeReader>(), TimeProvider.System).BuildAsync()).Steps,
            x => x.ResourceId == card.Id);
        var plain = new LearningItem(Guid.NewGuid(), LearningDomain.ProductionDevOps, "What is toil?", "Repetitive manual work.", 1, 5,
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(-2));
        await lab.Store.ExecuteAsync(w => { w.Runtime.Learning[plain.Id] = plain; return Task.FromResult(0); });
        var served = await recall.RunAsync(session, "start", await Say(services, session, "Review cards please."), "None", default);
        Assert.Equal(plain.Id, served!.CardId);
        // With an ordinary due card, the lookups do count and list it, so the zero above is the Lab exclusion, not an empty store.
        var after = System.Text.Json.JsonDocument.Parse(await tools.ExecuteAsync("core_context", "{\"section\":\"due\"}", session, new HashSet<Guid>(), default)).RootElement;
        Assert.Equal([plain.Id], after.GetProperty("result").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));
    }

    internal static async Task<Guid> Say(IServiceProvider services, Guid session, string text)
    {
        var id = Guid.NewGuid();
        await services.GetRequiredService<VoiceTranscriptService>().RecordAsync(session, id, ChatRoles.User, text, 30, default,
            restricted: false, timing: new(30, 6, SpeechDelivery.PcmQuietMethod));
        return id;
    }

    [Fact]
    public async Task The_route_is_owner_only_needs_the_epoch_and_publishes()
    {
        var (lab, items) = await Build(); using var _ = lab;
        using var owner = lab.Host.CreateClient();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var route = $"{LabEndpoints.Prefix}/lessons/{items[0]}/publish";
        var body = new { requestId = Guid.NewGuid(), expectedRevision = 1 };
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Host.CreateClient().PostAsJsonAsync(route, body)).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await owner.PostAsJsonAsync(route, body)).StatusCode);
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", lab.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await owner.PostAsJsonAsync(route, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<LabPublishResult>(LifeScenarioTests.Json);
        Assert.Equal((LabDerivedItemStatus.Published, Prompt), (result!.Item.Status, result.Card.Prompt));
        Assert.NotNull(result.Card.LabProvenance);
    }
}
