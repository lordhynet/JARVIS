using Jarvis.Api;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// VC2: every write that continues a Forge drill runs the canonical Forge fence in one composite transaction. Fixture route;
// no provider.
public sealed class ForgeDrillFenceTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
    private const long Creating = 3;

    private sealed record World(IServiceProvider Services, VoiceTicket Ticket, ForgeProgramme Programme, TrainingDrill Drill, Guid Window)
    {
        public Guid Session => Ticket.Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public async Task<Guid> Say(string text)
        {
            var id = Guid.NewGuid();
            await Services.GetRequiredService<ISessionStore>().UpdateAsync(Session, s => s with
                { Messages = [.. s.Messages ?? [], new(id, ChatRoles.User, text, DateTimeOffset.UtcNow)] });
            return id;
        }
        public SubmitTrainingAnswerRequest Answer(Guid requestId, string text = "Use an idempotency key at the ledger.") =>
            new(requestId, Session, Drill.Steps[0].QuestionId, Drill.Steps[0].QuestionVersion, Drill.Mode, text, DrillId: Drill.Id, StepIndex: 0);
        public Task<TrainingAttempt> Submit(Guid utterance, Guid? window = null) =>
            Services.GetRequiredService<ForgeDrillWrites>().SubmitAnswerAsync(new(Ticket.Lease, Creating + 1, true), window ?? Window, Drill.Id, utterance);
        // Everything a refused answer must leave untouched.
        public Task<string> Snapshot() => Store.ReadAsync(s => System.Text.Json.JsonSerializer.Serialize(new
        {
            Drill = s.TrainingDrills[Drill.Id], Attempts = s.TrainingAttempts.Keys.Order().ToArray(), Learning = s.Learning.Keys.Order().ToArray(),
            s.NextTrainingSequence, Operations = s.TrainingOperations.Keys.Order().ToArray()
        }));
        public Task<(string Status, int Attempts, string? Reason)> DrillState() => Store.ReadAsync(s =>
            (s.TrainingDrills[Drill.Id].Status, s.TrainingDrills[Drill.Id].AttemptIds.Count, s.TrainingDrills[Drill.Id].Forge!.EndedReason));
    }

    private static async Task<World> Build(ProviderFactory root, bool languagePractice = false)
    {
        var services = root.WithWebHostBuilder(b =>
        {
            b.UseSetting(ConfigKeys.ForgeEnabled, "true");
            if (languagePractice) b.UseSetting(ConfigKeys.ForgeLanguagePracticeEnabled, "true");
        }).Services;
        var ticket = await LockedVoiceBoundaryTests.StartAsync(services, locked: false);
        var programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        var utterance = Guid.NewGuid();
        await services.GetRequiredService<ISessionStore>().UpdateAsync(ticket.Lease.SessionId, s => s with
            { Messages = [.. s.Messages ?? [], new(utterance, ChatRoles.User, "Forge practice system design", DateTimeOffset.UtcNow)] });
        var starts = services.GetRequiredService<ForgePracticeStart>();
        await starts.RequestAsync(new(ticket.Lease, Creating, true), utterance, TrainingMode.DeepDive, LearningDomain.SystemDesign);   // multi-step
        var window = (await services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), ticket.Lease.SessionId, Route.Model, 0.01m,
            new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default, ticket.Lease, Creating + 1)).Reservation;
        var drill = await starts.ConsumeAsync(new(ticket.Lease, Creating + 1, true), window.Id);
        return new World(services, ticket, programme, drill, window.Id);
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));

    [Fact]
    public async Task A_current_Forge_drill_answer_is_saved_once_and_replays()
    {
        using var root = Root();
        var w = await Build(root);
        var utterance = await w.Say("Use an idempotency key at the ledger.");
        var attempt = await w.Submit(utterance);
        Assert.Equal((w.Drill.Id, 0), (attempt.DrillId!.Value, attempt.StepIndex!.Value));
        Assert.Equal(VoicePracticeService.Operation("answer", w.Session, utterance), attempt.Id);
        Assert.Equal("Use an idempotency key at the ledger.", attempt.Answers.Single().Text);   // the captured text, nothing else
        Assert.Equal(attempt.Id, (await w.Submit(utterance)).Id);   // identical retry replays
        Assert.Equal(1, (await w.DrillState()).Attempts);
    }

    // CF1: one capture answers one step. Repeating the same captured answer can never advance the next step, whatever ID a
    // caller would propose; it returns the original attempt and leaves all state as it was.
    [Fact]
    public async Task A_repeated_capture_cannot_answer_the_next_step()
    {
        using var root = Root();
        var w = await Build(root);
        Assert.True(w.Drill.Steps.Count > 1);
        var utterance = await w.Say("I do not know yet.");
        var first = await w.Submit(utterance);
        var before = await w.Snapshot();
        Assert.Equal(first.Id, (await w.Submit(utterance)).Id);
        Assert.Equal(before, await w.Snapshot());
        Assert.Equal(1, (await w.DrillState()).Attempts);
    }

    // CF1: the consumed "Forge practice" request is not an answer, and nothing is written.
    [Fact]
    public async Task The_consumed_start_capture_cannot_answer_the_first_step()
    {
        using var root = Root();
        var w = await Build(root);
        var start = await w.Store.ReadAsync(s => s.TrainingDrills[w.Drill.Id].Id);
        var startUtterance = (await w.Services.GetRequiredService<ISessionStore>().GetAsync(w.Session))!.Messages!.Last(m => m.Role == ChatRoles.User).RequestId;
        Assert.Equal(VoicePracticeService.Operation("start", w.Session, startUtterance), start);
        var before = await w.Snapshot();
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Submit(startUtterance));
        Assert.Contains("not an answer", error.Message);
        Assert.Equal(before, await w.Snapshot());
    }

    // CF1: a valid capture ID can't carry other text; the saved answer is exactly what was captured (the API takes no text), and
    // a capture that is no longer the latest turn refuses with nothing written.
    [Fact]
    public async Task The_saved_answer_is_exactly_the_latest_capture()
    {
        using var root = Root();
        var w = await Build(root);
        var older = await w.Say("I do not know yet.");
        await w.Say("Actually: an idempotency key at the ledger.");
        var before = await w.Snapshot();
        await Assert.ThrowsAsync<DomainException>(() => w.Submit(older));
        Assert.Equal(before, await w.Snapshot());
    }

    // The ordinary answer and resume paths can never continue a Forge drill.
    [Fact]
    public async Task The_ordinary_answer_and_resume_paths_refuse_a_Forge_drill()
    {
        using var root = Root();
        var w = await Build(root);
        var answer = await Assert.ThrowsAsync<DomainException>(() => w.Services.GetRequiredService<TrainingService>().SubmitAsync(w.Answer(Guid.NewGuid()), default));
        Assert.Contains("live Forge voice session", answer.Message);
        var resume = await Assert.ThrowsAsync<DomainException>(() => w.Services.GetRequiredService<TrainingDrillService>().StartAsync(
            new(Guid.NewGuid(), w.Session, w.Drill.Mode, Topic: w.Drill.RequestedTopic), default, resumeActiveInSession: true));
        Assert.Contains("live Forge voice session", resume.Message);
        Assert.Equal(("Active", 0, (string?)null), await w.DrillState());
    }

    public static TheoryData<string> NoWrite => new() { "paused", "deleted-config", "newer-speech", "locked", "private" };

    // A pause, configuration change, disable, newer speech, lock or private conversation refuses with no write at all.
    [Theory]
    [MemberData(nameof(NoWrite))]
    public async Task Authority_or_programme_changes_refuse_the_answer_with_nothing_written(string kind)
    {
        using var root = Root();
        var w = await Build(root);
        var utterance = await w.Say("Use an idempotency key at the ledger.");
        switch (kind)
        {
            case "paused": await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id, new(w.Programme.Revision, true)); break;
            case "deleted-config":
                await w.Store.UpdateAsync(s => { s.TrainingDrills[w.Drill.Id] = s.TrainingDrills[w.Drill.Id] with
                    { Forge = s.TrainingDrills[w.Drill.Id].Forge! with { ConfigurationVersion = w.Programme.ConfigurationVersion + 1 } }; return true; });
                break;
            case "newer-speech": await w.Say("actually, something else"); break;
            case "locked": await w.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Locked = true }; return true; }); break;
            case "private":
                await w.Store.UpdateAsync(s => { var id = Guid.NewGuid(); s.VoiceCoachings[id] = new(id, w.Session, "private-recording", null, null, null,
                    Guid.NewGuid(), DateTimeOffset.UtcNow) { SourceRecordingId = Guid.NewGuid() }; return true; });
                break;
        }
        var before = await w.DrillState();
        await Assert.ThrowsAsync<DomainException>(() => w.Submit(utterance));
        var after = await w.DrillState();
        Assert.Equal(0, after.Attempts);
        Assert.Equal(0, await w.Store.ReadAsync(s => s.TrainingAttempts.Values.Count(a => a.DrillId == w.Drill.Id)));
        Assert.Equal(before, after);   // no partial write
    }

    public static TheoryData<string> EndsDrill => new() { "ordinary-window", "stopped", "availability-lost" };

    // In an ordinary or fallback window, or once Forge practice was stopped, the write refuses and the drill ends with a
    // recorded reason (committed); no answer is written and nothing is relabelled.
    [Theory]
    [MemberData(nameof(EndsDrill))]
    public async Task A_window_or_binding_mismatch_ends_the_drill_with_a_recorded_reason(string kind)
    {
        using var root = Root();
        var w = await Build(root);
        var utterance = await w.Say("Use an idempotency key at the ledger.");
        Guid? window = null;
        switch (kind)
        {
            case "ordinary-window":
                await w.Store.UpdateAsync(s => { s.ForgeRealtimeBindings.Remove(w.Session); return true; });
                window = (await w.Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), w.Session, Route.Model, 0.01m,
                    new(5, 5, 5, 5, 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default)).Reservation.Id;
                break;
            case "stopped": await w.Services.GetRequiredService<ForgePracticeStart>().StopAsync(w.Session); break;
            case "availability-lost":
                await w.Store.UpdateAsync(s => { s.ForgeRealtimeBindings[w.Session] = s.ForgeRealtimeBindings[w.Session] with { AvailabilityGeneration = 99 }; return true; });
                break;
        }
        var error = await Assert.ThrowsAsync<DomainException>(() => w.Submit(utterance, window));
        Assert.Equal(ForgeDrillWrites.DrillEnded, error.Code);
        Assert.Equal(("Cancelled", 0, (string?)ForgeRealtimeAdmission.WindowMismatch), await w.DrillState());
        Assert.Equal(UsageProgrammes.Forge, await w.Store.ReadAsync(s => s.UsageReservations[w.Window].Programme));   // never relabelled
    }

    // Stop is the exception: cancelling a Forge drill never needs the Forge fences.
    [Fact]
    public async Task Cancelling_a_Forge_drill_is_always_allowed()
    {
        using var root = Root();
        var w = await Build(root);
        await w.Services.GetRequiredService<ForgeProgrammeService>().PauseAsync(w.Programme.Id, new(w.Programme.Revision, true));
        var cancelled = await w.Services.GetRequiredService<TrainingDrillService>().CancelAsync(w.Drill.Id, w.Drill.Revision, default);
        Assert.Equal("Cancelled", cancelled.Drill.Status);
    }

    // The Forge path decides a replay from the receipt too, inside its own transaction.
    [Fact]
    public async Task A_Forge_answer_refuses_to_replay_once_its_receipt_is_purged_and_writes_nothing()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No paid calls expected."));
        var w = await Build(host); var utterance = await w.Say("Use an idempotency key at the ledger.");
        var attempt = await w.Submit(utterance);
        Assert.Equal(attempt.Id, (await w.Submit(utterance)).Id);
        await w.Store.UpdateAsync(s => { s.TrainingOperations[attempt.Id] = s.TrainingOperations[attempt.Id] with { Fingerprint = "" }; return true; });
        var before = await w.Snapshot();
        var purged = await Assert.ThrowsAsync<DomainException>(() => w.Submit(utterance));
        Assert.Equal((409, CapturedAnswerReplay.Purged), (purged.StatusCode, purged.Code));
        Assert.Equal(before, await w.Snapshot());
    }

    // ---- Language practice (PF-04 and the S3 design): the same fences, the switch, and the content check. ----

    private static readonly ForgeDrillItem French = ForgeDrillCatalog.All[0], FrenchNext = ForgeDrillCatalog.All[1];

    // Turns the built Forge drill into a language drill in place, keeping its identity, attribution, binding and window.
    private static async Task<World> AsLanguage(World w, string? catalogueVersion = null)
    {
        await w.Store.UpdateAsync(s =>
        {
            var drill = s.TrainingDrills[w.Drill.Id];
            s.TrainingDrills[drill.Id] = drill with
            {
                Mode = TrainingMode.RapidDrill, Revision = drill.Revision + 1, RequestedTopic = null,
                Steps = new[] { French, FrenchNext }.Select((item, index) => new TrainingDrillStep(index, item.Id, item.Version, item.Key, item.Instruction, item.ModelAnswer, "")).ToArray(),
                Language = new("fr-FR", catalogueVersion ?? ForgeDrillCatalog.Version, ForgeLanguageProfiles.Version)
            };
            return true;
        });
        return w with { Drill = await w.Store.ReadAsync(s => s.TrainingDrills[w.Drill.Id]) };
    }

    [Fact]
    public async Task A_language_answer_is_saved_as_a_practice_turn_behind_the_Forge_fences_and_replays()
    {
        using var root = Root();
        var w = await AsLanguage(await Build(root, languagePractice: true));
        var utterance = await w.Say("Bonjour, je m'appelle Paul et j'habite à Londres.");
        var turn = await w.Submit(utterance);
        Assert.Equal((French.Id, "fr-FR", French.Key, PracticeTurnRecord.PracticeOnly, utterance),
            (turn.QuestionId, turn.Practice!.Locale, turn.Practice.ItemKey, turn.Practice.Outcome, turn.Practice.CaptureId));
        Assert.Equal("Bonjour, je m'appelle Paul et j'habite à Londres.", turn.CurrentAnswer);
        var saved = await w.Store.ReadAsync(s => (Receipt: s.TrainingOperations[turn.Id].Kind, Cards: s.Learning.Count, Baselines: s.TrainingBaselines.Count,
            Status: s.TrainingDrills[w.Drill.Id].Status, Steps: s.TrainingDrills[w.Drill.Id].AttemptIds.Count));
        Assert.Equal((LanguagePracticeTurns.SubmitKind, 0, 0, "Active", 1), saved);
        Assert.Equal(turn.Id, (await w.Submit(utterance)).Id);                                     // the same capture replays
        Assert.Equal(1, (await w.DrillState()).Attempts);

        // The Forge fences still decide: an answer in a window that isn't this drill's Forge window ends the drill.
        var next = await w.Say("Je travaille comme ingénieur logiciel.");
        var ended = await Assert.ThrowsAsync<DomainException>(() => w.Submit(next, Guid.NewGuid()));
        Assert.Equal(ForgeDrillWrites.DrillEnded, ended.Code);
        Assert.Equal(("Cancelled", 1, ForgeRealtimeAdmission.WindowMismatch), await w.DrillState());
    }

    [Fact]
    public async Task With_the_language_switch_off_a_language_drill_is_ended_and_nothing_is_saved()
    {
        using var root = Root();
        var w = await AsLanguage(await Build(root));                                               // the switch was never on
        var before = await w.Store.ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.NextTrainingSequence));
        var refused = await Assert.ThrowsAsync<DomainException>(async () => await w.Submit(await w.Say("Bonjour.")));
        Assert.Equal((409, LanguagePracticeTurns.SwitchedOff), (refused.StatusCode, refused.Code));
        Assert.Equal(("Cancelled", 0, LanguagePracticeTurns.SwitchedOff), await w.DrillState());
        Assert.Equal(before, await w.Store.ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.NextTrainingSequence)));
        // Once ended, a further answer is refused without changing anything again.
        var revision = await w.Store.ReadAsync(s => s.TrainingDrills[w.Drill.Id].Revision);
        await Assert.ThrowsAsync<DomainException>(async () => await w.Submit(await w.Say("Bonjour encore.")));
        Assert.Equal(revision, await w.Store.ReadAsync(s => s.TrainingDrills[w.Drill.Id].Revision));
    }

    [Fact]
    public async Task Turning_the_language_switch_off_mid_drill_ends_it_at_the_next_answer()
    {
        using var root = Root();
        var w = await AsLanguage(await Build(root, languagePractice: true));
        await w.Submit(await w.Say("Bonjour, je m'appelle Paul."));
        w.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()[ConfigKeys.ForgeLanguagePracticeEnabled] = "false";
        var refused = await Assert.ThrowsAsync<DomainException>(async () => await w.Submit(await w.Say("Je travaille comme ingénieur logiciel.")));
        Assert.Equal(LanguagePracticeTurns.SwitchedOff, refused.Code);
        Assert.Equal(("Cancelled", 1, LanguagePracticeTurns.SwitchedOff), await w.DrillState());   // the first turn stays saved
    }

    [Fact]
    public async Task A_language_drill_whose_content_changed_is_ended_and_nothing_is_saved()
    {
        using var root = Root();
        var w = await AsLanguage(await Build(root, languagePractice: true), catalogueVersion: "forge-drill-catalog-v0");
        var before = await w.Store.ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.NextTrainingSequence));
        var refused = await Assert.ThrowsAsync<DomainException>(async () => await w.Submit(await w.Say("Bonjour.")));
        Assert.Equal((409, LanguagePracticeTurns.ContentChanged), (refused.StatusCode, refused.Code));
        Assert.Equal(("Cancelled", 0, LanguagePracticeTurns.ContentChanged), await w.DrillState());
        Assert.Equal(before, await w.Store.ReadAsync(s => (s.TrainingAttempts.Count, s.TrainingOperations.Count, s.NextTrainingSequence)));
    }

    [Fact]
    public async Task Deleting_a_practice_turn_clears_its_receipt_so_its_capture_cannot_be_replayed()
    {
        using var root = Root();
        var w = await AsLanguage(await Build(root, languagePractice: true));
        var utterance = await w.Say("Bonjour, je m'appelle Paul.");
        var turn = await w.Submit(utterance);
        Assert.NotEqual("", await w.Store.ReadAsync(s => s.TrainingOperations[turn.Id].Fingerprint));
        Assert.True(await w.Services.GetRequiredService<TrainingService>().DeleteAsync(turn.Id, turn.Revision, default));
        var after = await w.Store.ReadAsync(s => (s.TrainingOperations[turn.Id].Fingerprint, s.TrainingAttempts[turn.Id].DeletedAt is not null, s.Learning.Count));
        Assert.Equal(("", true, 0), after);
        var replay = await Assert.ThrowsAsync<DomainException>(() => w.Submit(utterance));
        Assert.Equal((409, CapturedAnswerReplay.Purged), (replay.StatusCode, replay.Code));
        // Deleting an ordinary answer leaves its receipt as it was.
        using var other = Root();
        var technical = await Build(other);
        var answer = await technical.Submit(await technical.Say("Use an idempotency key at the ledger."));
        var kept = await technical.Store.ReadAsync(s => s.TrainingOperations[answer.Id].Fingerprint);
        Assert.True(await technical.Services.GetRequiredService<TrainingService>().DeleteAsync(answer.Id, answer.Revision, default));
        Assert.Equal(kept, await technical.Store.ReadAsync(s => s.TrainingOperations[answer.Id].Fingerprint));
    }
}
