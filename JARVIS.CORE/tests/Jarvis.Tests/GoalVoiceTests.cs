using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0062: goals by voice. Only cloud-consented Active or Paused goals are listed; a change is read by Core from the owner's own
// separate, fresh, single-use captured words; it alters only the status or the review date; a snooze starts from now for an overdue
// goal and never reaches the deadline; a restricted session or locked audio refuses both actions.
public sealed class GoalVoiceTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Fixture : IDisposable
    {
        public required JarvisApiFactory Host { get; init; }
        public required HttpClient Owner { get; init; }
        public IRuntimeStore Store => Host.Services.GetRequiredService<IRuntimeStore>();
        public GoalVoiceService Voice => Host.Services.GetRequiredService<GoalVoiceService>();
        public DateTimeOffset Now => Host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        public Guid Session { get; } = Guid.NewGuid();
        public void Dispose() { Owner.Dispose(); Host.Dispose(); }

        public static async Task<Fixture> Create()
        {
            var host = new JarvisApiFactory(); var f = new Fixture { Host = host, Owner = host.CreateAuthorisedClient() };
            await f.Store.UpdateAsync(s => { s.AudioLease = new(f.Session, "voice-fixture", 1, f.Now.AddMinutes(5)); return true; });
            return f;
        }

        public async Task<PersonalGoal> Goal(string title, bool cloud = true, double reviewDays = 2, double deadlineDays = 30, string status = GoalStatus.Active) =>
            await LifeScenarioTests.Post<PersonalGoal>(Owner, "/api/goals", new SaveGoalRequest(Guid.NewGuid(), null, title, "Brief for " + title,
                "practice-reminder", cloud, Now.AddDays(reviewDays), Now.AddDays(deadlineDays), status));

        public async Task<Guid> Say(string text, bool restricted = false)
        {
            var id = Guid.NewGuid(); var at = Now;
            await Store.UpdateAsync(s => { s.VoiceTurns[id] = new(id, Session, ChatRoles.User, text, null, at, Restricted: restricted); return true; });
            return id;
        }

        public async Task<JsonElement> List()
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            return JsonSerializer.SerializeToElement(await Voice.VoiceAsync("list", Session, Guid.Empty, _ => Task.FromResult(true), default), Web);
        }

        public async Task<JsonElement> Change(Guid utterance)
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            return JsonSerializer.SerializeToElement(await Voice.VoiceAsync("change", Session, utterance, _ => Task.FromResult(true), default), Web);
        }

        public async Task<int> Refused(Guid utterance)
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            var error = await Assert.ThrowsAsync<DomainException>(() => Voice.VoiceAsync("change", Session, utterance, _ => Task.FromResult(true), default));
            return error.StatusCode;
        }

        public Task<PersonalGoal> Read(Guid id) => Store.ReadAsync(s => s.Goals[id]);
    }

    // ADR 0062 slice 2: the tool's own description is its voice guidance; it is offered only on an unlocked window.
    [Fact]
    public void The_tool_is_offered_unlocked_with_its_guidance_and_hidden_when_locked()
    {
        static string[] Names(bool locked) => Jarvis.Api.Voice.CoreVoiceTools.DefinitionsFor(locked).Select(t => JsonSerializer.SerializeToElement(t).GetProperty("name").GetString()!).ToArray();
        Assert.Contains("core_goal", Names(false));
        Assert.DoesNotContain("core_goal", Names(true));
        var description = Jarvis.Api.Voice.CoreVoiceTools.DefinitionsFor(false).Select(t => JsonSerializer.SerializeToElement(t))
            .Single(t => t.GetProperty("name").GetString() == "core_goal").GetProperty("description").GetString()!;
        Assert.Contains("Use list first", description);
        Assert.Contains("never pick a goal or an operation yourself", description);
    }

    [Fact]
    public void Only_the_fixed_spoken_forms_are_understood()
    {
        Assert.Equal(new GoalVoiceService.Change("pause", 2, null), GoalVoiceService.Parse("Pause goal two."));
        Assert.Equal(new GoalVoiceService.Change("resume", 1, null), GoalVoiceService.Parse("resume the first goal"));
        Assert.Equal(new GoalVoiceService.Change("complete", 3, null), GoalVoiceService.Parse("please complete goal 3"));
        Assert.Equal(new GoalVoiceService.Change("snooze", 1, 7), GoalVoiceService.Parse("snooze goal one for a week"));
        Assert.Equal(new GoalVoiceService.Change("snooze", 5, 14), GoalVoiceService.Parse("Snooze the fifth goal for two weeks!"));
        foreach (var text in new[] { "snooze goal one", "pause goal one for a week", "pause goal six", "delete goal one", "never mind",
                     "change the deadline of goal one", "pause goal one and delete goal two" })
            Assert.Null(GoalVoiceService.Parse(text));
    }

    [Fact]
    public async Task The_list_shows_only_cloud_consented_active_or_paused_goals_and_a_change_alters_only_the_status()
    {
        using var f = await Fixture.Create();
        var first = await f.Goal("Ship the payments demo", reviewDays: 1);
        var paused = await f.Goal("Read the SRE book", reviewDays: 2, status: GoalStatus.Paused);
        var hidden = await f.Goal("Private health goal", cloud: false, reviewDays: 0.5);
        var listed = await f.List();
        Assert.Equal(["Ship the payments demo", "Read the SRE book"], listed.GetProperty("goals").EnumerateArray().Select(g => g.GetProperty("title").GetString()));
        Assert.DoesNotContain("Private health goal", listed.GetRawText());

        var before = await f.Read(first.Id);
        var result = await f.Change(await f.Say("Pause goal one."));
        Assert.Equal("paused", result.GetProperty("status").GetString());
        var after = await f.Read(first.Id);
        Assert.Equal(GoalStatus.Paused, after.Status);
        Assert.Equal((before.Title, before.Brief, before.Workflow, before.AllowCloudProcessing, before.NextReviewAt, before.Deadline, before.DivisionKey),
            (after.Title, after.Brief, after.Workflow, after.AllowCloudProcessing, after.NextReviewAt, after.Deadline, after.DivisionKey));
        Assert.Equal(before.Revision + 1, after.Revision);

        // A paused goal can be resumed after listing again; the hidden goal is never reachable.
        await f.List();
        await f.Change(await f.Say("resume goal two"));
        Assert.Equal(GoalStatus.Active, (await f.Read(paused.Id)).Status);
        Assert.Equal(GoalStatus.Active, (await f.Read(hidden.Id)).Status);
    }

    [Fact]
    public async Task An_utterance_works_once_even_across_a_new_list_and_unrelated_speech_changes_nothing()
    {
        using var f = await Fixture.Create();
        var goal = await f.Goal("Practise system design");
        await f.List();
        var said = await f.Say("snooze goal one for a day");
        await f.Change(said);
        var once = await f.Read(goal.Id);
        Assert.Equal(409, await f.Refused(said));
        await f.List();                                                              // ADR62-L2: a re-list keeps it spent
        Assert.Equal(403, await f.Refused(said));                                     // older than the new list
        // Even if that utterance were dated after the new list, it is still spent: the single-use record survives the re-list.
        await f.Store.UpdateAsync(s => { s.VoiceTurns[said] = s.VoiceTurns[said] with { At = f.Now }; return true; });
        Assert.Equal(409, await f.Refused(said));
        Assert.Equal(once.Revision, (await f.Read(goal.Id)).Revision);

        Assert.Equal(400, await f.Refused(await f.Say("never mind")));
        Assert.Equal(400, await f.Refused(await f.Say("change the deadline of goal one")));
        Assert.Equal(once.Revision, (await f.Read(goal.Id)).Revision);
    }

    [Fact]
    public async Task A_change_needs_a_fresh_list_a_turn_after_it_and_an_unchanged_goal()
    {
        using var f = await Fixture.Create();
        var goal = await f.Goal("Mock interview prep");
        var early = await f.Say("pause goal one");                                    // said before any list
        Assert.Equal(403, await f.Refused(early));
        await f.List();
        Assert.Equal(409, await f.Refused(await f.Say("pause goal two")));           // not in the list
        // A browser edit after the list makes the spoken number stale.
        await LifeScenarioTests.Post<PersonalGoal>(f.Owner, "/api/goals", new SaveGoalRequest(goal.Id, goal.Revision, goal.Title, "Edited in the browser",
            goal.Workflow, goal.AllowCloudProcessing, goal.NextReviewAt, goal.Deadline, goal.Status));
        Assert.Equal(409, await f.Refused(await f.Say("pause goal one")));
        Assert.Equal(GoalStatus.Active, (await f.Read(goal.Id)).Status);
        // Wrong status for the operation.
        await f.List();
        Assert.Equal(409, await f.Refused(await f.Say("resume goal one")));
    }

    [Fact]
    public async Task Snooze_starts_from_now_when_overdue_and_never_reaches_the_deadline()
    {
        using var f = await Fixture.Create();
        var overdue = await f.Goal("Overdue goal", reviewDays: 1);
        await f.Store.UpdateAsync(s => { s.Goals[overdue.Id] = s.Goals[overdue.Id] with { NextReviewAt = f.Now.AddDays(-10) }; return true; });
        var near = await f.Goal("Near deadline", reviewDays: 2, deadlineDays: 4);
        await f.List();                                                              // overdue first, then near
        var start = f.Now;
        await f.Change(await f.Say("snooze goal one for three days"));
        var snoozed = await f.Read(overdue.Id);
        Assert.InRange(snoozed.NextReviewAt, start.AddDays(3).AddMinutes(-1), f.Now.AddDays(3).AddMinutes(1));

        await f.List();
        var nearNumber = 1;                                                           // near is now first (overdue moved 3 days ahead)
        Assert.Equal(409, await f.Refused(await f.Say($"snooze goal {nearNumber} for a week")));
        var unchanged = await f.Read(near.Id);
        Assert.Equal((near.NextReviewAt, near.Deadline, near.Revision), (unchanged.NextReviewAt, unchanged.Deadline, unchanged.Revision));
    }

    [Fact]
    public async Task Locked_audio_or_a_restricted_turn_refuses_and_writes_nothing()
    {
        using var f = await Fixture.Create();
        var goal = await f.Goal("Weekly review");
        await f.List();
        Assert.Equal(403, await f.Refused(await f.Say("pause goal one", restricted: true)));
        await f.Store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Locked = true }; return true; });
        Assert.Equal(403, await f.Refused(await f.Say("pause goal one")));
        using (CoreInvocationContext.Enter(InvocationOrigin.Voice))
            await Assert.ThrowsAsync<DomainException>(() => f.Voice.VoiceAsync("list", f.Session, Guid.Empty, _ => Task.FromResult(true), default));
        Assert.Equal((GoalStatus.Active, goal.Revision), ((await f.Read(goal.Id)).Status, (await f.Read(goal.Id)).Revision));
    }
    // VGT-L1: through the voice tools' real dispatch, which only lets a change use the latest captured utterance of the window.
    [Fact]
    public async Task The_voice_tools_dispatch_lists_and_changes_only_with_the_latest_captured_utterance()
    {
        using var f = await Fixture.Create();
        var goal = await f.Goal("Dispatch goal");
        var tools = f.Host.Services.GetRequiredService<Jarvis.Api.Voice.CoreVoiceTools>();
        async Task<JsonElement> Run(string action, Guid source, Guid latest, params Guid[] window)
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            var json = await tools.ExecuteAsync("core_goal", JsonSerializer.Serialize(new { action, utterance_id = source == Guid.Empty ? "" : source.ToString() }),
                f.Session, new HashSet<Guid>([latest, .. window]), default, latest, _ => Task.FromResult(true));
            using var document = JsonDocument.Parse(json); return document.RootElement.Clone();
        }
        var listed = await Run("list", Guid.Empty, Guid.NewGuid());
        Assert.Contains("Dispatch goal", listed.GetRawText());

        var older = await f.Say("pause goal one"); var latest = await f.Say("thanks");
        // VGDT-L1: the older utterance is in this window, so only the latest-utterance rule can refuse it.
        var refused = await Run("change", older, latest, older);
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("Use the latest captured spoken request.", refused.GetProperty("error").GetString());
        Assert.Equal(GoalStatus.Active, (await f.Read(goal.Id)).Status);

        var said = await f.Say("pause goal one");
        var done = await Run("change", said, said);
        Assert.Contains("paused", done.GetRawText());
        Assert.Equal(GoalStatus.Paused, (await f.Read(goal.Id)).Status);
    }

    [Fact]
    public async Task Complete_works_from_active_or_paused_and_resuming_an_overdue_goal_says_its_workflow_may_run()
    {
        using var f = await Fixture.Create();
        var active = await f.Goal("Finish the course", reviewDays: 1);
        var paused = await f.Goal("Old habit", reviewDays: 2, status: GoalStatus.Paused);
        await f.List();
        await f.Change(await f.Say("complete goal one"));
        Assert.Equal(GoalStatus.Completed, (await f.Read(active.Id)).Status);
        await f.List();                                                                 // completed goals drop out of the list
        await f.Change(await f.Say("complete goal one"));
        Assert.Equal(GoalStatus.Completed, (await f.Read(paused.Id)).Status);

        var overdue = await f.Goal("Overdue paused", reviewDays: 1, status: GoalStatus.Paused);
        await f.Store.UpdateAsync(s => { s.Goals[overdue.Id] = s.Goals[overdue.Id] with { NextReviewAt = f.Now.AddDays(-2) }; return true; });
        await f.List();
        var resumed = await f.Change(await f.Say("resume goal one"));
        Assert.Equal(GoalStatus.Active, (await f.Read(overdue.Id)).Status);
        Assert.Contains("next planning pass", resumed.GetProperty("note").GetString());
    }
}
