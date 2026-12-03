using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0049 §2, §5 and §6: a card leaves practice when the owner retires it, when its source stops allowing lessons (quarantine),
// or when its source is excluded (withdrawal). Every copy of its text goes in the same transaction: the card, baselines, reviews
// (owner answer 3: history is deleted too), voice recalls and the creation receipt, which is retired so a replay never re-creates it.
public sealed class LabPracticeRemovalTests
{
    private static readonly LabActor Owner = LabPracticeServiceTests.Owner;
    private const string Book = "google-sre-book";

    private static async Task<(LabPracticeServiceTests.Lab Lab, Guid Item, Guid Request, LearningItem Card)> Published()
    {
        var (lab, items) = await LabPracticeServiceTests.Build();
        var request = Guid.NewGuid();
        var card = (await lab.Publish(items[0], request)).Card;
        // A review of the card: its result is a full snapshot of the card's text.
        using (PrivacyContext.Enter(lab.Epoch))
            await lab.Host.Services.GetRequiredService<LearningService>().ReviewAsync(card.Id, new ReviewLearningRequest(Guid.NewGuid(), ReviewRating.Good, 4), default);
        return (lab, items[0], request, card);
    }

    // Nothing of the card's text in the card store, reviews or creation receipts, as exported and as held in runtime state.
    private static async Task AssertNoCopies(LabPracticeServiceTests.Lab lab, LearningItem card)
    {
        var export = await lab.Export();
        var json = JsonSerializer.Serialize(new { export.Learning, export.Reviews });
        Assert.DoesNotContain(card.Prompt, json);
        Assert.DoesNotContain(card.Answer, json);
        await lab.Store.ExecuteAsync(w =>
        {
            var s = w.Runtime;
            Assert.False(s.Learning.ContainsKey(card.Id));
            Assert.False(s.TrainingBaselines.ContainsKey(card.Id));
            Assert.DoesNotContain(s.Reviews.Values, r => r.Event.LearningItemId == card.Id);
            Assert.DoesNotContain(s.VoiceRecalls.Values, r => r.CardId == card.Id);
            Assert.DoesNotContain(s.CreationReceipts.Values, r => r.Result?.Id == card.Id);
            Assert.DoesNotContain(card.Prompt, JsonSerializer.Serialize(s.CreationReceipts.Values));
            return Task.FromResult(0);
        });
    }

    private static async Task<(int, string)> Refusal(Func<Task> act) { var e = await Assert.ThrowsAsync<DomainException>(act); return (e.StatusCode, e.Message); }

    [Fact]
    public async Task Retiring_removes_every_copy_and_the_lesson_can_never_be_published_again()
    {
        var (lab, item, request, card) = await Published(); using var _ = lab;
        Assert.Single((await lab.Export()).Reviews!, r => r.Event.LearningItemId == card.Id);   // there was history to delete
        var retired = await lab.Practice.RetireAsync(Owner, item, 2);
        Assert.Equal((LabDerivedItemStatus.Retired, 3, (string?)null, LabPracticeRemoval.OwnerRetired, card.Id, request),
            (retired.Status, retired.Revision, retired.PromptHash, retired.RemovedReason, retired.CardId!.Value, retired.PublishRequestId!.Value));
        await AssertNoCopies(lab, card);
        // The creation receipt is retired, not deleted, so its id can't be reused to make the card again.
        await lab.Store.ExecuteAsync(w => { Assert.Equal(LearningCreationReceipt.Retired, w.Runtime.CreationReceipts[request].Status); return Task.FromResult(0); });
        Assert.Equal(410, (await Refusal(() => lab.Publish(item, request, 3))).Item1);
        Assert.Equal((409, "That lesson is in practice or was taken out of it, so it can't be accepted or rejected now."),
            await Refusal(() => new Jarvis.Api.Ingestion.LabDerivationService(lab.Store, lab.Host.Services.GetRequiredService<IPrivacyStore>(), new NoModel(), TimeProvider.System,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).ReviewAsync(Owner, item, 3, accept: true)));
        Assert.Equal((409, "Only an accepted lesson can be put into practice."), await Refusal(() => lab.Publish(item, Guid.NewGuid(), 3)));
        Assert.Empty((await lab.Export()).Learning ?? []);
    }

    [Fact]
    public async Task Retiring_needs_the_owner_a_published_lesson_and_the_current_revision()
    {
        var (lab, item, _, card) = await Published(); using var _ = lab;
        Assert.Equal(403, (await Refusal(() => lab.Practice.RetireAsync(new(false, "lab-phone", "hash", "unlocked"), item, 2))).Item1);
        Assert.Equal(404, (await Refusal(() => lab.Practice.RetireAsync(Owner, Guid.NewGuid(), 2))).Item1);
        Assert.Equal((409, "That lesson changed. Reload it."), await Refusal(() => lab.Practice.RetireAsync(Owner, item, 1)));
        Assert.Contains((await lab.Export()).Learning!, x => x.Id == card.Id);                  // nothing removed by a refusal
        await lab.Practice.RetireAsync(Owner, item, 2);
        Assert.Equal((409, "That lesson isn't in practice."), await Refusal(() => lab.Practice.RetireAsync(Owner, item, 3)));
    }

    public static TheoryData<string> Triggers => ["Pause", "RestoreToProposed", "SetRequested", "SetNeverFetch", "MaterialTerms"];

    [Theory]
    [MemberData(nameof(Triggers))]
    public async Task A_source_that_stops_allowing_lessons_quarantines_its_cards_in_the_same_change(string trigger)
    {
        var (lab, item, _, card) = await Published(); using var _ = lab;
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        LabSourceCommand command = trigger switch
        {
            "Pause" => new(LabSourceAction.Pause, book.Revision),
            "RestoreToProposed" => new(LabSourceAction.RestoreToProposed, book.Revision),
            "SetRequested" => new(LabSourceAction.SetRequested, book.Revision, Requested: SourceOperation.StoreFull),
            "SetNeverFetch" => new(LabSourceAction.SetNeverFetch, book.Revision),
            _ => new(LabSourceAction.RecordTerms, book.Revision, Terms: book.Terms! with { Licence = "CC BY 4.0", CheckedOn = new DateOnly(2027, 1, 5) }),
        };
        await lab.Sources.ApplyAsync(Owner, Book, command);
        var quarantined = await lab.Item(item);
        var reason = trigger switch
        {
            "Pause" => LabPracticeRemoval.SourcePaused,
            "SetRequested" or "SetNeverFetch" => LabPracticeRemoval.PermissionRemoved,
            "MaterialTerms" => LabPracticeRemoval.TermsChanged,
            _ => LabPracticeRemoval.SourceNotApproved,
        };
        Assert.Equal((LabDerivedItemStatus.Quarantined, 3, (string?)null, reason), (quarantined.Status, quarantined.Revision, quarantined.PromptHash, quarantined.RemovedReason));
        Assert.NotNull(quarantined.Content);                                                        // the lesson itself stays for the owner to read
        await AssertNoCopies(lab, card);
    }

    [Fact]
    public async Task An_immaterial_terms_change_or_a_topic_change_keeps_the_card_in_practice()
    {
        var (lab, item, _, card) = await Published(); using var _ = lab;
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        book = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.RecordTerms, book.Revision,
            Terms: book.Terms! with { Reviewer = "owner, rechecked", CheckedOn = new DateOnly(2027, 1, 5) }));
        Assert.Equal(SourceState.Approved, book.State);
        await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, book.Revision, PracticeDomain: LearningDomain.SystemDesign));
        Assert.Equal(LabDerivedItemStatus.Published, (await lab.Item(item)).Status);
        var kept = (await lab.Export()).Learning!.Single(x => x.Id == card.Id);
        Assert.Equal(LearningDomain.ProductionDevOps, kept.Domain);                                // a later topic doesn't move a published card
    }

    [Fact]
    public async Task Excluding_the_source_withdraws_the_lesson_and_removes_every_copy()
    {
        var (lab, item, request, card) = await Published(); using var _ = lab;
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Exclude, book.Revision));
        var withdrawn = await lab.Item(item);
        Assert.Equal((LabDerivedItemStatus.Withdrawn, (string?)null, (string?)null), (withdrawn.Status, withdrawn.Content, withdrawn.PromptHash));
        await AssertNoCopies(lab, card);
        Assert.Equal(410, (await Refusal(() => lab.Publish(item, request, 3))).Item1);
    }

    [Fact]
    public async Task The_retire_route_is_owner_only_and_needs_the_epoch()
    {
        var (lab, item, _, card) = await Published(); using var _ = lab;
        using var owner = lab.Host.CreateClient();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var route = $"{LabEndpoints.Prefix}/lessons/{item}/retire";
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Host.CreateClient().PostAsJsonAsync(route, new { expectedRevision = 2 })).StatusCode);
        Assert.Equal((HttpStatusCode)428, (await owner.PostAsJsonAsync(route, new { expectedRevision = 2 })).StatusCode);
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", lab.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await owner.PostAsJsonAsync(route, new { expectedRevision = 2 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(LabDerivedItemStatus.Retired, (await response.Content.ReadFromJsonAsync<LabDerivedItemRecord>(LifeScenarioTests.Json))!.Status);
        await AssertNoCopies(lab, card);
    }

    private sealed class NoModel : Jarvis.Orchestrator.Intelligence.ITextReasoningProvider
    {
        public Task<TextReasoningResult> ReasonAsync(TextReasoningTask task, CancellationToken ct) => throw new InvalidOperationException("No model call is expected.");
    }
}
