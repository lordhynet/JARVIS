using System.Text.Json;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0048: one owner request for a lesson from one stored page. A fixture reasoning provider stands in for the model: no paid call.
public sealed class LabDerivationServiceTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Book = "google-sre-book";
    private const string Page = "Service level objectives give a team a shared target for reliability. Monitoring should alert on symptoms that users notice, " +
        "not on every internal cause. Toil is repetitive manual work that scales with the size of the service.";
    private static readonly ModelRoute Route = new("fixture", "fixture-model", "LabDerivation", "p1", "r1", new DateOnly(2026, 12, 1), 1, 1, 4000);

    private sealed class Model : ITextReasoningProvider
    {
        public int Calls;
        public string Reply = Good();
        public Func<Task>? During;
        public Exception? Throw;
        public Task<TextReasoningResult> ReasonAsync(TextReasoningTask task, CancellationToken ct) => Run(task);
        private async Task<TextReasoningResult> Run(TextReasoningTask task)
        {
            Calls++;
            Assert.Equal((LabDerivationService.Profile, ReasoningDataClass.Public, UsageLane.Background), (task.Profile, task.DataClass, task.Lane));
            Assert.Equal(string.Join(" ", LabDerivationPrompt.Instruction), task.Instructions);
            Assert.Contains(Page, Assert.Single(task.Messages).Text);                     // only the framed page is sent
            if (During is not null) await During();
            if (Throw is not null) throw Throw;
            return new(Reply, [], Route);
        }
    }

    internal static string Good(string outline = "Start from user journeys; measure; agree a target with product.") => JsonSerializer.Serialize(new
    {
        lesson = new { title = "Reliability targets", keyPoints = new[]
        {
            new { point = "Teams agree a reliability goal together.", quote = "Service level objectives give a team a shared target for reliability." },
            new { point = "Pages follow what users feel.", quote = "Monitoring should alert on symptoms that users notice" },
            new { point = "Repetitive work grows with the service.", quote = "Toil is repetitive manual work" },
        } },
        question = new { prompt = "How would you set a first reliability target?", referenceOutline = outline,
            followUps = new[] { "Which signal would you alert on?", "How would you review the target?" } },
    });

    private sealed record Lab(JarvisApiFactory Host, LabSourceService Sources, LabDerivationService Lessons, Model Model, ICoreTransaction Store) : IDisposable
    {
        public void Dispose() => Host.Dispose();
        public Task<CoreDataExport> Export() => Host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
    }

    private static async Task<Lab> Build(bool enabled = true, SourceOperation requested = SourceOperation.StoreFull | SourceOperation.DeriveExercise, bool approve = true)
    {
        var host = new JarvisApiFactory();
        var store = host.Services.GetRequiredService<ICoreTransaction>(); var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [LabDerivationService.EnabledKey] = enabled ? "true" : "false" }).Build();
        var model = new Model();
        var lab = new Lab(host, new LabSourceService(store, privacy, TimeProvider.System), new LabDerivationService(store, privacy, model, TimeProvider.System, config), model, store);
        var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
        book = await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.SetRequested, book.Revision, Requested: requested));
        if (approve) await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, book.Revision));
        // One stored page under the current terms, as a fetch would have stored it.
        await store.ExecuteAsync(async w =>
        {
            var terms = (await w.ReadCurrentLabSourceTermsAsync(LabSourceService.OwnerScope, Book))!;
            await w.AddLabSourceVersionAsync(new(LabSourceService.OwnerScope, Book, 1, "https://sre.google/sre-book/service-level-objectives/", "u1", new string('c', 64),
                "Service Level Objectives", LabStoredMode.Full, Page, System.Text.Encoding.UTF8.GetByteCount(Page), DateTimeOffset.UtcNow, terms.Sequence,
                terms.Licence, terms.PrivateUseOnly, LabSourceVersionStatus.Stored));
            return 0;
        });
        return lab;
    }

    private static Task<(int Requests, int Items, int Checks)> Counts(Lab lab) => lab.Store.ExecuteAsync(async w =>
        (await w.CountLabDerivationRequestsAsync(LabSourceService.OwnerScope), await w.CountLabDerivedItemsAsync(LabSourceService.OwnerScope),
         (await lab.Export()).LabValidationRecords?.Count ?? 0));

    private static async Task<int> Refusal(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task A_passing_answer_is_stored_as_a_private_draft_with_its_checks_and_a_replay_never_calls_again()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        var done = await lab.Lessons.DeriveAsync(Owner, id, Book, 1);
        Assert.Equal((LabDerivationState.Stored, true, "fixture/fixture-model", (string?)null), (done.State, done.Paid, done.ModelRoute, done.RejectedCheck));
        var export = await lab.Export();
        var item = Assert.Single(export.LabDerivedItems!);
        Assert.Equal((id, Book, 1, LabDerivedItemStatus.Draft, true, 1), (item.RequestId, item.SourceKey, item.VersionSequence, item.Status, item.PrivateUseOnly, item.Revision));
        Assert.Contains("CC BY-NC-ND", item.Attribution);
        Assert.Equal("Reliability targets", JsonSerializer.Deserialize<LabDerivedAnswer>(item.Content!)!.Lesson!.Title);
        Assert.Equal(4, export.LabValidationRecords!.Count);
        Assert.All(export.LabValidationRecords!, c => Assert.Equal((true, item.Id), (c.Passed, c.DerivedItemId)));
        // Replay: the recorded outcome, and the model is never called twice.
        Assert.Equal(done, await lab.Lessons.DeriveAsync(Owner, id, Book, 1));
        Assert.Equal(1, lab.Model.Calls);
    }

    [Fact]
    public async Task A_failing_answer_is_rejected_paid_and_none_of_its_text_is_kept()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        lab.Model.Reply = Good("Toil is repetitive manual work that scales with the size of the service, copied straight from the page.");
        var done = await lab.Lessons.DeriveAsync(Owner, id, Book, 1);
        Assert.Equal((LabDerivationState.Rejected, true, "Originality"), (done.State, done.Paid, done.RejectedCheck));
        var export = await lab.Export();
        Assert.Null(export.LabDerivedItems);
        Assert.Equal(4, export.LabValidationRecords!.Count);
        Assert.All(export.LabValidationRecords!, c => Assert.Null(c.DerivedItemId));
        Assert.DoesNotContain("copied straight from the page", JsonSerializer.Serialize(export));   // the rejected text is nowhere
        Assert.DoesNotContain("Reliability targets", JsonSerializer.Serialize(export));
        // A malformed reply is rejected by the schema check.
        lab.Model.Reply = "Sure! Here is the lesson.";
        Assert.Equal((LabDerivationState.Rejected, "SchemaAndBounds"), await Map(lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1)));
    }

    private static async Task<(LabDerivationState, string?)> Map(Task<LabDerivationRequestRecord> request) { var r = await request; return (r.State, r.RejectedCheck); }

    [Fact]
    public async Task The_switch_the_owner_and_the_request_are_checked_before_anything_is_recorded()
    {
        using var off = await Build(enabled: false);
        Assert.Equal(503, await Refusal(() => off.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1)));
        using var lab = await Build();
        Assert.Equal(403, await Refusal(() => lab.Lessons.DeriveAsync(new(false, "phone", "hash"), Guid.NewGuid(), Book, 1)));
        Assert.Equal(400, await Refusal(() => lab.Lessons.DeriveAsync(Owner, Guid.Empty, Book, 1)));
        Assert.Equal(400, await Refusal(() => lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 0)));
        Assert.Equal((0, 0, 0), await Counts(lab)); Assert.Equal((0, 0, 0), await Counts(off));
        Assert.Equal(0, lab.Model.Calls + off.Model.Calls);
    }

    [Fact]
    public async Task Each_eligibility_rule_refuses_before_any_spend()
    {
        using var unapproved = await Build(approve: false);
        Assert.Equal(409, await Refusal(() => unapproved.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1)));
        using var storeOnly = await Build(requested: SourceOperation.StoreFull);                     // approved, but not to derive
        Assert.Equal(409, await Refusal(() => storeOnly.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1)));
        using var lab = await Build();
        Assert.Equal(409, await Refusal(() => lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 2)));        // no such version
        Assert.Equal(409, await Refusal(() => lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), "no-such-source", 1)));
        foreach (var l in new[] { unapproved, storeOnly, lab }) { Assert.Equal((0, 0, 0), await Counts(l)); Assert.Equal(0, l.Model.Calls); }
    }

    [Fact]
    public async Task The_bounds_refuse_before_any_spend()
    {
        using var lab = await Build();
        await lab.Store.ExecuteAsync(async w =>
        {
            for (var i = 0; i < LabDerivationLimits.ItemsPerVersion; i++)
                await w.AddLabDerivedItemAsync(LabDerivationStorageTests.Item(Guid.NewGuid(), Guid.NewGuid(), version: 1) with { OwnerScope = LabSourceService.OwnerScope });
            return 0;
        });
        Assert.Equal(409, await Refusal(() => lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1)));
        Assert.Equal(0, lab.Model.Calls);
        Assert.Equal(0, (await Counts(lab)).Requests);
    }

    [Fact]
    public async Task A_reused_or_interrupted_request_id_is_a_conflict_and_nothing_is_dispatched()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        await lab.Lessons.DeriveAsync(Owner, id, Book, 1);
        // The same id for another version.
        await lab.Store.ExecuteAsync(async w =>
        {
            var terms = (await w.ReadCurrentLabSourceTermsAsync(LabSourceService.OwnerScope, Book))!;
            await w.AddLabSourceVersionAsync(new(LabSourceService.OwnerScope, Book, 2, "https://sre.google/x/", "u2", new string('d', 64), "X", LabStoredMode.Full, Page, 10,
                DateTimeOffset.UtcNow, terms.Sequence, terms.Licence, terms.PrivateUseOnly, LabSourceVersionStatus.Stored));
            return 0;
        });
        Assert.Equal(409, await Refusal(() => lab.Lessons.DeriveAsync(Owner, id, Book, 2)));
        // A request left dispatched (interrupted, outcome unknown) is never retried.
        var interrupted = Guid.NewGuid();
        await lab.Store.ExecuteAsync(async w =>
        {
            await w.SaveLabDerivationRequestAsync(new(LabSourceService.OwnerScope, interrupted, Book, 1, LabDerivationState.Dispatched, 0, DateTimeOffset.UtcNow));
            return 0;
        });
        Assert.Equal(409, await Refusal(() => lab.Lessons.DeriveAsync(Owner, interrupted, Book, 1)));
        Assert.Equal(1, lab.Model.Calls);
    }

    [Fact]
    public async Task Excluding_the_source_during_the_call_discards_the_answer_and_excluding_withdraws_stored_lessons()
    {
        using var lab = await Build();
        await lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1);                                      // one stored lesson
        lab.Model.During = async () =>
        {
            var book = (await lab.Sources.ListAsync(Owner)).Single(x => x.Key == Book);
            await lab.Sources.ApplyAsync(Owner, Book, new(LabSourceAction.Exclude, book.Revision));
        };
        var done = await lab.Lessons.DeriveAsync(Owner, Guid.NewGuid(), Book, 1);
        Assert.Equal((LabDerivationState.Discarded, true), (done.State, done.Paid));
        var item = Assert.Single((await lab.Export()).LabDerivedItems!);
        // ADR 0048 (owner answer 3): exclusion withdrew the earlier lesson and deleted its text.
        Assert.Equal((LabDerivedItemStatus.Withdrawn, (string?)null, 0L), (item.Status, item.Content, item.ContentBytes));
    }

    [Fact]
    public async Task A_refusal_from_the_shared_paid_path_is_recorded_unpaid_and_reported()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        lab.Model.Throw = new DomainException(503, "Configure AI:Profiles:LabDerivation to enable AI.");
        Assert.Equal(503, await Refusal(() => lab.Lessons.DeriveAsync(Owner, id, Book, 1)));
        var recorded = (await lab.Store.ExecuteAsync(w => w.ReadLabDerivationRequestAsync(LabSourceService.OwnerScope, id)))!;
        Assert.Equal((LabDerivationState.Refused, false), (recorded.State, recorded.Paid));
        Assert.Contains("LabDerivation", recorded.Reason);
        Assert.Null((await lab.Export()).LabDerivedItems);
    }

    [Fact]
    public async Task An_erasure_during_the_call_means_nothing_is_written_afterwards()
    {
        using var lab = await Build(); var id = Guid.NewGuid();
        var privacy = lab.Host.Services.GetRequiredService<IPrivacyStore>();
        lab.Model.During = async () =>
        {
            var status = await privacy.StatusAsync();
            await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        };
        await Assert.ThrowsAnyAsync<Exception>(() => lab.Lessons.DeriveAsync(Owner, id, Book, 1));
        var reopened = await privacy.ReopenAsync(new((await privacy.StatusAsync()).Revision, PrivacyData.ReopenPhrase), new string('b', 64));
        using (PrivacyContext.Enter(reopened.Epoch))
        {
            var export = await privacy.ExportAsync(DateTimeOffset.UtcNow);
            Assert.Null(export.LabDerivedItems); Assert.Null(export.LabDerivationRequests); Assert.Null(export.LabValidationRecords);
        }
    }
}
