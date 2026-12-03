using System.Text.Json;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs.Coaching;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// PF-04, first implementation slice: the practice-turn and language-drill records, and the rule every existing reader and writer of
// training attempts applies to them. Nothing writes a practice turn yet; these tests place one in state directly.
public sealed class LanguagePracticeRecordTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 3, 6, 0, 0, TimeSpan.Zero);
    private static readonly ForgeDrillItem Item = ForgeDrillCatalog.All[0];

    private static PracticeTurnRecord Practice(string locale = "fr-FR", string? key = null, int version = 1) => new(PracticeTurnRecord.Language, locale,
        key ?? Item.Key, version, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version, PracticeTurnRecord.PracticeOnly, Guid.NewGuid());

    private static TrainingAttempt Turn(Guid session, long sequence = 50, Guid? question = null, Guid? drill = null) => new(Guid.NewGuid(), session,
        question ?? Item.Id, Item.Version, TrainingMode.RapidDrill, sequence, 1, false, At, [new(1, "Bonjour, je m'appelle Paul et j'habite à Londres.", "voice", At)], [],
        DrillId: drill, StepIndex: drill is null ? null : 0, Practice: Practice());

    private static TrainingAttempt Interview(Guid session, long sequence = 10) => new(Guid.NewGuid(), session, QuestionBank.All[0].Id, 1, TrainingMode.RapidDrill,
        sequence, 1, false, At, [new(1, "Await the two reads together.", "text_only", At)], []);

    private static async Task<Guid> Session(IServiceProvider services)
    {
        var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Language fixture", SessionStatus.Active, null, null, now, now, []));
        await VoiceToolFixture.OpenAsync(services, id);
        return id;
    }

    private static ProviderFactory Host() => new(_ => throw new InvalidOperationException("No provider call"));

    [Fact]
    public void Existing_records_serialise_exactly_as_before_and_the_new_ones_round_trip()
    {
        var session = Guid.NewGuid();
        var interview = JsonSerializer.Serialize(Interview(session));
        Assert.DoesNotContain("Practice", interview);
        var drill = new TrainingDrill(Guid.NewGuid(), session, TrainingMode.RapidDrill, null, 1, "Active", At, [], []);
        Assert.DoesNotContain("Language", JsonSerializer.Serialize(drill));

        var turn = Turn(session);
        var back = JsonSerializer.Deserialize<TrainingAttempt>(JsonSerializer.Serialize(turn))!;
        Assert.Equal(turn.Practice, back.Practice);
        Assert.Equal("Bonjour, je m'appelle Paul et j'habite à Londres.", back.CurrentAnswer);                     // accents unchanged
        var language = drill with { Language = new("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version) };
        Assert.Equal(language.Language, JsonSerializer.Deserialize<TrainingDrill>(JsonSerializer.Serialize(language))!.Language);
        // A build from before this slice ignores the property it doesn't know; the rest of the row is unchanged.
        Assert.Equal(JsonSerializer.Serialize(turn with { Practice = null }), JsonSerializer.Serialize(back with { Practice = null }));
    }

    [Fact]
    public void A_stored_practice_row_is_checked_for_structure_only_never_against_the_live_catalogue()
    {
        static RuntimeTrainingRow Row(TrainingAttempt attempt) => new() { Kind = nameof(RuntimeState.TrainingAttempts), Id = attempt.Id, Json = JsonSerializer.Serialize(attempt) };
        var session = Guid.NewGuid();
        // A locale, item and version that no longer exist in the code still load.
        var retired = Turn(session) with { Practice = Practice("xx-XX", "an-item-that-was-retired", 99) with { CatalogueVersion = "forge-drill-catalog-v0", ProfilesVersion = "old" } };
        Assert.Equal(retired.Practice, RuntimeTrainingSnapshot.DecodeAttempt(Row(retired)).Practice);
        Assert.Null(RuntimeTrainingSnapshot.DecodeAttempt(Row(Interview(session))).Practice);

        var good = Practice();
        foreach (var malformed in new[] { good with { Kind = "other" }, good with { Outcome = "passed" }, good with { Locale = " " }, good with { ItemKey = "" },
                     good with { ItemVersion = 0 }, good with { CatalogueVersion = "" }, good with { ProfilesVersion = "" }, good with { CaptureId = Guid.Empty } })
            Assert.Throws<InvalidDataException>(() => RuntimeTrainingSnapshot.DecodeAttempt(Row(Turn(session) with { Practice = malformed })));
    }

    [Fact]
    public void A_practice_turn_has_its_own_origin_and_never_feeds_a_card_or_the_authored_exhaustion_rule()
    {
        var session = Guid.NewGuid();
        Assert.Equal("language-practice", TrainingProjection.Summary(Turn(session)).Origin);
        Assert.Null(TrainingProjection.Summary(Interview(session)).Origin);
        Assert.NotEqual(TrainingProjection.GeneratedOrigin, TrainingProjection.LanguagePracticeOrigin);

        // Even a practice turn carrying a bank question's ID is ignored by the card projection.
        var question = QuestionBank.All[0];
        var baseline = new LearningItem(question.Id, question.Domain, question.Prompt, question.Reference, 1, 5, At.AddDays(1), At);
        var assessed = Turn(session, question: question.Id) with
        {
            Assessments = [new(Guid.NewGuid(), 1, 1, "self", "rubric-v1", [new(AssessmentDimension.TechnicalAccuracy, 4, "Bonjour", "Clear")], 4.0, "Europe/London", At)]
        };
        assessed = assessed with { CanonicalAssessmentId = assessed.Assessments[0].Id };
        var projected = TrainingProjection.Project(question.Id, baseline, new HashSet<Guid>(), [], new Dictionary<Guid, long>(), [assessed]);
        Assert.Equal(JsonSerializer.Serialize(baseline), JsonSerializer.Serialize(projected));

        // Practising a language never counts as having attempted an authored question.
        var topic = QuestionBank.All[0].Domain;
        var asPractice = QuestionBank.All.Where(q => q.Domain == topic).Select(q => Turn(session, question: q.Id)).ToArray();
        Assert.False(PracticeOutlines.AuthoredExhausted(asPractice, topic, At.AddMinutes(1), TimeSpan.FromDays(30)));
        Assert.True(PracticeOutlines.AuthoredExhausted(asPractice.Select(a => a with { Practice = null }), topic, At.AddMinutes(1), TimeSpan.FromDays(30)));
    }

    [Fact]
    public async Task Interview_statistics_lists_and_the_session_review_are_identical_with_and_without_practice_turns()
    {
        using var host = Host(); var services = host.Services; var session = await Session(services);
        var store = services.GetRequiredService<IRuntimeStore>();
        var queries = new TrainingQueryHandlers(services.GetRequiredService<IRuntimeReader>(), TimeProvider.System);
        var review = services.GetRequiredService<Jarvis.Orchestrator.Cqrs.IQueryHandler<GetSessionReview, SessionReview>>();
        var interview = Interview(session);
        await store.UpdateAsync(s => { s.TrainingAttempts[interview.Id] = interview; return true; });
        async Task<string> Views() => JsonSerializer.Serialize(new
        {
            Dashboard = await queries.HandleAsync(new GetTrainingDashboard("Europe/London")),
            List = await queries.HandleAsync(new ListTraining(session)),
            Review = (await review.HandleAsync(new GetSessionReview(session))).TechnicalAttempts
        });
        var before = await Views();

        var turn = Turn(session, sequence: 99);
        await store.UpdateAsync(s => { s.TrainingAttempts[turn.Id] = turn; return true; });
        Assert.Equal(before, await Views());
        // It can still be read by its own ID, carrying the marker.
        Assert.Equal(turn.Practice, (await queries.HandleAsync(new GetTraining(turn.Id))).Practice);
        // And it is in the owner's export.
        var export = await services.GetRequiredService<IPrivacyReader>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Contains(export.Training, a => a.Id == turn.Id && a.Practice == turn.Practice);
    }

    [Fact]
    public async Task A_practice_turn_is_never_assessed_or_corrected_and_can_be_deleted_without_a_card()
    {
        using var host = Host(); var services = host.Services; var session = await Session(services);
        var store = services.GetRequiredService<IRuntimeStore>(); var training = services.GetRequiredService<TrainingService>();
        var turn = Turn(session);
        await store.UpdateAsync(s => { s.TrainingAttempts[turn.Id] = turn; return true; });
        Task<string> Snapshot() => store.ReadAsync(s => JsonSerializer.Serialize(new { s.TrainingAttempts, s.TrainingOperations, s.Learning, s.TrainingBaselines, s.Reviews }));
        var before = await Snapshot();

        var self = await Assert.ThrowsAsync<DomainException>(() => training.AssessAsync(turn.Id, new(Guid.NewGuid(), 1, 1,
            [new(AssessmentDimension.TechnicalAccuracy, 2, "", "Fine")]), default));
        Assert.Equal((409, PracticeTurns.Code), (self.StatusCode, self.Code));
        // The AI coach refuses for the same reason, before the generated-question check and with no provider call (the host throws on one).
        var ai = await Assert.ThrowsAsync<DomainException>(() => services.GetRequiredService<AiCoach>().TechnicalAsync(turn.Id, new(Guid.NewGuid(), 1, 1, true), default));
        Assert.Equal((409, PracticeTurns.Code, PracticeTurns.NotAssessed), (ai.StatusCode, ai.Code, ai.Message));
        var corrected = await Assert.ThrowsAsync<DomainException>(() => training.CorrectAsync(turn.Id, new(Guid.NewGuid(), 1, "Bonjour, je m'appelle Pierre."), default));
        Assert.Equal((409, PracticeTurns.Code), (corrected.StatusCode, corrected.Code));
        Assert.Equal(before, await Snapshot());

        Assert.True(await training.DeleteAsync(turn.Id, 1, default));
        var after = await store.ReadAsync(s => (s.TrainingAttempts[turn.Id], s.Learning.Count, s.TrainingBaselines.Count));
        Assert.NotNull(after.Item1.DeletedAt); Assert.Empty(after.Item1.Answers);
        Assert.Equal(turn.Practice, after.Item1.Practice);                                         // the tombstone keeps its marker
        Assert.Equal((0, 0), (after.Item2, after.Item3));
    }

    [Fact]
    public void The_generated_question_purge_never_touches_a_practice_turn_or_a_language_drill()
    {
        var session = Guid.NewGuid(); var state = new RuntimeState();
        var drill = new TrainingDrill(Guid.NewGuid(), session, TrainingMode.RapidDrill, null, 1, "Active", At,
            [new(0, Item.Id, Item.Version, "Language", Item.Instruction, Item.ModelAnswer, "")], [], Language: new("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version));
        var turn = Turn(session, drill: drill.Id);
        state.TrainingDrills[drill.Id] = drill; state.TrainingAttempts[turn.Id] = turn;
        state.TrainingOperations[turn.Id] = new("practice-submit", turn.Id, "fingerprint");
        var before = JsonSerializer.Serialize(new { state.TrainingAttempts, state.TrainingDrills, state.TrainingOperations });
        GeneratedPracticePrivacy.Purge(state, new HashSet<Guid> { Item.Id }, At.AddHours(1));
        Assert.Equal(before, JsonSerializer.Serialize(new { state.TrainingAttempts, state.TrainingDrills, state.TrainingOperations }));
    }

    [Fact]
    public async Task The_ordinary_voice_path_refuses_a_practice_turn_and_a_language_drill()
    {
        using var host = Host(); var services = host.Services; var session = await Session(services);
        var store = services.GetRequiredService<IRuntimeStore>(); var practice = services.GetRequiredService<VoicePracticeService>();
        var sessions = services.GetRequiredService<ISessionStore>();
        async Task<Guid> Say(string text)
        {
            var id = Guid.NewGuid();
            await sessions.UpdateAsync(session, s => s with { Messages = [.. s.Messages ?? [], new(id, ChatRoles.User, text, DateTimeOffset.UtcNow)] });
            return id;
        }
        // The capture's operation ID already holds a practice turn: it is not returned here.
        var said = await Say("Bonjour, je m'appelle Paul.");
        var id = VoicePracticeService.Operation("answer", session, said);
        var turn = Turn(session) with { Id = id };
        await store.UpdateAsync(s => { s.TrainingAttempts[id] = turn; s.TrainingOperations[id] = new("practice-submit", id, "fingerprint"); return true; });
        var replay = await Assert.ThrowsAsync<DomainException>(() => practice.AnswerAsync(session, said, default));
        Assert.Equal((409, PracticeTurns.Code), (replay.StatusCode, replay.Code));

        // An active language drill can't be answered through this path either.
        var drill = new TrainingDrill(Guid.NewGuid(), session, TrainingMode.RapidDrill, null, 1, "Active", DateTimeOffset.UtcNow.AddMinutes(-1),
            [new(0, Item.Id, Item.Version, "Language", Item.Instruction, Item.ModelAnswer, "")], [], Language: new("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version));
        await store.UpdateAsync(s => { s.TrainingDrills[drill.Id] = drill; return true; });
        var answer = await Assert.ThrowsAsync<DomainException>(async () => await practice.AnswerAsync(session, await Say("Je travaille comme ingénieur logiciel."), default));
        Assert.Equal((409, PracticeTurns.Code), (answer.StatusCode, answer.Code));
        Assert.Single(await store.ReadAsync(s => s.TrainingAttempts.Values.ToArray()));              // nothing new was saved
    }
}
