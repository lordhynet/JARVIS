using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// PF-04: the write of one language practice turn. Pure state tests; the Forge fences and the switch belong to the caller and are
// tested with it. Nothing here is reachable from a route.
public sealed class LanguagePracticeTurnTests
{
    private static readonly Guid Session = Guid.Parse("11111111-1111-1111-1111-111111111111"), DrillId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateTimeOffset At = new(2026, 12, 3, 6, 30, 0, TimeSpan.Zero);
    private static readonly ForgeDrillItem First = ForgeDrillCatalog.All[0], Second = ForgeDrillCatalog.All[1];
    private const string Said = "Bonjour, je m'appelle Paul et j'habite à Londres.";

    private static TrainingDrillStep Step(int index, ForgeDrillItem item) => new(index, item.Id, item.Version, item.Key, item.Instruction, item.ModelAnswer, "");

    private static TrainingDrill Drill(TrainingDrillLanguage? language = null, params ForgeDrillItem[] items) => new(DrillId, Session, TrainingMode.RapidDrill, null, 1,
        "Active", At, (items.Length == 0 ? [First, Second] : items).Select((item, index) => Step(index, item)).ToArray(), [],
        Forge: new(Guid.NewGuid(), "owner", 1), Language: language ?? new("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version));

    private static RuntimeState State(TrainingDrill? drill = null)
    {
        var state = new RuntimeState { NextTrainingSequence = 7 };
        drill ??= Drill(); state.TrainingDrills[drill.Id] = drill;
        return state;
    }

    private static string Snapshot(RuntimeState s) => JsonSerializer.Serialize(new
    {
        s.TrainingAttempts, s.TrainingOperations, s.TrainingDrills, s.NextTrainingSequence, s.Learning, s.TrainingBaselines, s.TrainingBaselineReviews, s.Reviews
    });

    private static TrainingAttempt Save(RuntimeState state, Guid operation, Guid capture, string? text = Said) =>
        LanguagePracticeTurns.Apply(state, operation, state.TrainingDrills[DrillId], capture, text, At.AddMinutes(1));

    private static DomainException Refused(RuntimeState state, Guid operation, Guid capture, string? text = Said)
    {
        var before = Snapshot(state);
        var refusal = Assert.Throws<DomainException>(() => Save(state, operation, capture, text));
        Assert.Equal(before, Snapshot(state));                                                     // a refusal writes nothing
        return refusal;
    }

    [Fact]
    public void A_turn_is_saved_as_practised_with_its_receipt_and_nothing_else()
    {
        var state = State(); var operation = Guid.NewGuid(); var capture = Guid.NewGuid();
        var turn = Save(state, operation, capture, "  " + Said + " ");
        Assert.Equal((operation, Session, First.Id, First.Version, TrainingMode.RapidDrill, 7L, DrillId, 0),
            (turn.Id, turn.SessionId, turn.QuestionId, turn.QuestionVersion, turn.Mode, turn.Sequence, turn.DrillId!.Value, turn.StepIndex!.Value));
        Assert.Equal(Said, turn.CurrentAnswer);                                                    // the captured words, accents unchanged
        Assert.Empty(turn.Assessments); Assert.Null(turn.CanonicalAssessmentId);
        Assert.Equal(new PracticeTurnRecord("language", "fr-FR", First.Key, First.Version, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version, "practice_only", capture),
            turn.Practice);
        Assert.True(turn.Practice!.WellFormed);
        var receipt = state.TrainingOperations[operation];
        Assert.Equal(("practice-submit", operation), (receipt.Kind, receipt.AttemptId));
        Assert.Equal(LanguagePracticeTurns.Fingerprint(Session, DrillId, 0, TrainingMode.RapidDrill, "fr-FR", First.Key, First.Version, ForgeDrillCatalog.Version,
            ForgeLanguageProfiles.Version, capture, Said), receipt.Fingerprint);
        var drill = state.TrainingDrills[DrillId];
        Assert.Equal(("Active", 2, 8L), (drill.Status, drill.Revision, state.NextTrainingSequence));
        Assert.Equal([operation], drill.AttemptIds);
        // No card, baseline or review of any kind.
        Assert.Empty(state.Learning); Assert.Empty(state.TrainingBaselines); Assert.Empty(state.TrainingBaselineReviews); Assert.Empty(state.Reviews);

        // The second and last step completes the drill, still with no card.
        var second = Save(state, Guid.NewGuid(), Guid.NewGuid(), "Je travaille comme ingénieur logiciel.");
        Assert.Equal((Second.Id, 1, "Completed"), (second.QuestionId, second.StepIndex!.Value, state.TrainingDrills[DrillId].Status));
        Assert.Empty(state.Learning);
        Assert.Equal(409, Refused(state, Guid.NewGuid(), Guid.NewGuid()).StatusCode);              // the drill has ended
    }

    [Fact]
    public void The_stored_fingerprint_format_is_fixed()
    {
        var capture = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var json = "{\"Version\":1,\"SessionId\":\"11111111-1111-1111-1111-111111111111\",\"DrillId\":\"33333333-3333-3333-3333-333333333333\",\"StepIndex\":2,\"Mode\":0," +
            "\"Locale\":\"fr-FR\",\"ItemKey\":\"k\",\"ItemVersion\":4,\"CatalogueVersion\":\"c1\",\"ProfilesVersion\":\"p1\"," +
            "\"CaptureId\":\"55555555-5555-5555-5555-555555555555\",\"Text\":\"abc\"}";
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))),
            LanguagePracticeTurns.Fingerprint(Session, DrillId, 2, TrainingMode.RapidDrill, "fr-FR", "k", 4, "c1", "p1", capture, "abc"));
        Assert.Equal("practice-submit", LanguagePracticeTurns.SubmitKind);
        Assert.NotEqual(GeneratedPracticeService.SubmitKind, LanguagePracticeTurns.SubmitKind);
    }

    [Fact]
    public void A_replay_is_decided_from_the_receipt()
    {
        var state = State(); var operation = Guid.NewGuid(); var capture = Guid.NewGuid();
        var turn = Save(state, operation, capture);
        var saved = Snapshot(state);
        Assert.Same(turn, Save(state, operation, capture));                                        // the same capture replays
        Assert.Equal(saved, Snapshot(state));
        // Different words or another capture under the same operation: different input.
        Assert.Equal(409, Refused(state, operation, capture, "Autre chose.").StatusCode);
        Assert.Equal(409, Refused(state, operation, Guid.NewGuid()).StatusCode);

        // Purged (removed and the fingerprint cleared): refused as purged.
        state.TrainingAttempts[operation] = turn with { DeletedAt = At, Answers = [], Revision = 2 };
        state.TrainingOperations[operation] = state.TrainingOperations[operation] with { Fingerprint = "" };
        var purged = Refused(state, operation, capture);
        Assert.Equal((409, CapturedAnswerReplay.Purged), (purged.StatusCode, purged.Code));
        // Removed but not purged: the plain refusal.
        state.TrainingOperations[operation] = state.TrainingOperations[operation] with { Fingerprint = "kept" };
        var removed = Refused(state, operation, capture);
        Assert.Equal((409, null), (removed.StatusCode, removed.Code));

        // An attempt with no receipt is never replayed or overwritten.
        var orphan = State(); orphan.TrainingAttempts[operation] = turn;
        Assert.Equal(409, Refused(orphan, operation, capture).StatusCode);
    }

    [Fact]
    public void An_operation_that_holds_an_ordinary_attempt_is_refused()
    {
        var state = State(); var operation = Guid.NewGuid();
        state.TrainingAttempts[operation] = new(operation, Session, QuestionBank.All[0].Id, 1, TrainingMode.RapidDrill, 1, 1, false, At, [new(1, "An answer.", "text_only", At)], []);
        state.TrainingOperations[operation] = new("submit", operation, "fingerprint");
        var refusal = Refused(state, operation, Guid.NewGuid());
        Assert.Equal((409, PracticeTurns.Code), (refusal.StatusCode, refusal.Code));
    }

    [Fact]
    public void Content_that_no_longer_matches_the_running_code_refuses_as_changed()
    {
        var current = new TrainingDrillLanguage("fr-FR", ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version);
        var changed = new (string Name, TrainingDrill Drill)[]
        {
            ("catalogue version", Drill(current with { CatalogueVersion = "forge-drill-catalog-v0" })),
            ("profiles version", Drill(current with { ProfilesVersion = "forge-language-profiles-v0" })),
            ("a locale that isn't a starter profile", Drill(current with { Locale = "xx-XX" })),
            ("a locale with no such item", Drill(current with { Locale = "es-ES" })),
            ("an unknown item", Drill() with { Steps = [Step(0, First with { Id = Guid.NewGuid() })] }),
            ("a changed item version", Drill() with { Steps = [Step(0, First with { Version = First.Version + 1 })] }),
        };
        foreach (var (name, drill) in changed)
        {
            Assert.Null(LanguagePracticeTurns.CurrentItem(drill, drill.Steps[0]));
            var refusal = Refused(State(drill), Guid.NewGuid(), Guid.NewGuid());
            Assert.True((409, LanguagePracticeTurns.ContentChanged) == (refusal.StatusCode, refusal.Code), name);
        }
        Assert.Same(First, LanguagePracticeTurns.CurrentItem(Drill(), Drill().Steps[0]));
        Assert.Equal("language_content_changed", LanguagePracticeTurns.ContentChanged);
    }

    [Fact]
    public void An_empty_capture_a_drill_that_is_not_a_language_drill_and_missing_identities_are_refused()
    {
        foreach (var empty in new string?[] { null, "", "   " }) Assert.Equal(400, Refused(State(), Guid.NewGuid(), Guid.NewGuid(), empty).StatusCode);
        Assert.Equal(400, Refused(State(), Guid.Empty, Guid.NewGuid()).StatusCode);
        Assert.Equal(400, Refused(State(), Guid.NewGuid(), Guid.Empty).StatusCode);
        var technical = Drill() with { Language = null };
        Assert.Equal(409, Refused(State(technical), Guid.NewGuid(), Guid.NewGuid()).StatusCode);
        Assert.Equal(409, Refused(State(Drill() with { Status = "Cancelled" }), Guid.NewGuid(), Guid.NewGuid()).StatusCode);
    }

    [Fact]
    public void Language_turns_have_their_own_cap_counted_with_tombstones_and_never_block_interview_history_early()
    {
        static TrainingAttempt Row(bool practice, bool removed) => new(Guid.NewGuid(), Session, practice ? First.Id : QuestionBank.All[0].Id, 1, TrainingMode.RapidDrill, 1, 1,
            false, At, [], [], DeletedAt: removed ? At : null,
            Practice: practice ? new("language", "fr-FR", First.Key, 1, ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version, "practice_only", Guid.NewGuid()) : null);
        // One below the language cap, a third of them tombstoned: the next turn is saved.
        var state = State();
        for (var i = 0; i < LanguagePracticeTurns.MaximumTurns - 1; i++) { var row = Row(true, i % 3 == 0); state.TrainingAttempts[row.Id] = row; }
        Save(state, Guid.NewGuid(), Guid.NewGuid());
        // At the cap, tombstoned rows included: refused, although the shared history has room.
        Assert.Equal(LanguagePracticeTurns.MaximumTurns, state.TrainingAttempts.Values.Count(a => a.Practice is not null));
        Assert.True(state.TrainingAttempts.Count < LanguagePracticeTurns.SharedMaximum);
        Assert.Equal(409, Refused(state, Guid.NewGuid(), Guid.NewGuid()).StatusCode);

        // The shared cap also refuses a language turn, when interview history has filled it.
        var full = State();
        for (var i = 0; i < LanguagePracticeTurns.SharedMaximum; i++) { var row = Row(false, false); full.TrainingAttempts[row.Id] = row; }
        Assert.Equal(409, Refused(full, Guid.NewGuid(), Guid.NewGuid()).StatusCode);
        Assert.Equal((3000, 10000), (LanguagePracticeTurns.MaximumTurns, LanguagePracticeTurns.SharedMaximum));
    }
}
