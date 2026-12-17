using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Recordings;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// E389-2: deleting a private interview removes the marker that kept its session out of the general readers. The attempts made in that
// session stay out afterwards: in the Lab mistakes, the concept graph, the skill scores and the week. Real deletion paths; memory and
// PostgreSQL, with a restart.
public sealed partial class PostgresSessionTests
{
    [PostgresTheory, InlineData("remembered"), InlineData("recording"), InlineData("transcript")]
    public async Task Attempts_of_a_deleted_private_interview_stay_out_after_a_restart(string kind)
    {
        await using var database = await TestDatabase.CreateAsync(); var files = new RecordingFilesFake();
        using var manual = CoreInvocationContext.Enter(InvocationOrigin.ManualClient); PrivateAttemptDeletionTests.Seeded seeded;
        using (var root = new PostgresApiFactory(database.ConnectionString))
        using (var host = root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IRecordingAudioFiles>(files))))
        {
            seeded = await PrivateAttemptDeletionTests.Seed(host.Services, files, kind);
            await PrivateAttemptDeletionTests.OnlyTheOrdinaryMissCounts(host.Services, seeded);
            await PrivateAttemptDeletionTests.Delete(host.Services, seeded);
            await PrivateAttemptDeletionTests.OnlyTheOrdinaryMissCounts(host.Services, seeded);
        }
        using var nextRoot = new PostgresApiFactory(database.ConnectionString);
        using var next = nextRoot.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IRecordingAudioFiles>(files)));
        await PrivateAttemptDeletionTests.OnlyTheOrdinaryMissCounts(next.Services, seeded);
    }
}

public sealed class PrivateAttemptDeletionTests
{
    private const string Algorithms = "tech.algorithms", Structures = "tech.data-structures", Transactions = "tech.transactions";
    private static readonly LabExercise Sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three");
    private static readonly LabPrediction Wrong = new(Result: [1, 2, 3], Comparisons: 3, Swaps: 1);

    internal sealed record Seeded(string Kind, Guid Source, Guid PrivateSession, TrainingAttempt OrdinaryMiss, TrainingAttempt PrivateMiss, TrainingAttempt PrivatePass,
        TrainingAttempt PrivateAnswer);

    private static Guid Question(int n) => Guid.Parse($"735a3100-44bf-4f9b-8db5-{n:000000000000}");
    private static TrainingAttempt Lab(Guid session, long sequence, LabPrediction prediction, DateTimeOffset at) => new(Guid.NewGuid(), session, Sort.Id, Sort.Version,
        TrainingMode.RapidDrill, sequence, 1, false, at, [], [], Lab: LabExercises.Grade(Sort, prediction));
    private static TrainingAttempt Answer(Guid session, int question, long sequence, DateTimeOffset at)
    {
        var assessment = Guid.NewGuid();
        return new(Guid.NewGuid(), session, Question(question), 1, TrainingMode.RapidDrill, sequence, 1, false, at,
            [new(1, "An answer", "owner", at)], [new(assessment, 1, 1, "self", "self-rubric-v1", [], 1, "UTC", at)], assessment);
    }

    /// <summary>An ordinary miss, then a private miss and pass on the same exercise and a weak private answer, in one private session.</summary>
    internal static async Task<Seeded> Seed(IServiceProvider services, RecordingFilesFake files, string kind)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow(); var session = Guid.NewGuid(); Guid source; Guid? recording = null, record = null;
        if (kind == "remembered")
        {
            var remembered = new InterviewRecord(InterviewRecords.OwnerScope, Guid.NewGuid(), Guid.NewGuid(), "Acme", "Backend", new DateOnly(2026, 12, 4), "technical", null, "unknown", now, now, 1);
            await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w => { await w.SaveInterviewRecordAsync(remembered); return 0; });
            record = source = remembered.Id;
        }
        else
        {
            var seed = await RecordedInterviewFixture.Seed(services, files); recording = seed.Recording; source = kind == "recording" ? seed.Recording : seed.Document;
        }
        await services.GetRequiredService<ISessionStore>().AddAsync(new(session, ActivityType.General, "Private practice", SessionStatus.Active, null, null, now, now, []));
        var at = now.AddMinutes(-30);
        var seeded = new Seeded(kind, source, session, Lab(Guid.NewGuid(), 1, Wrong, at), Lab(session, 2, Wrong, at.AddMinutes(1)),
            Lab(session, 3, LabExercises.Solution(Sort), at.AddMinutes(2)), Answer(session, 5, 4, at.AddMinutes(3)));
        await services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            foreach (var a in new[] { seeded.OrdinaryMiss, seeded.PrivateMiss, seeded.PrivatePass, seeded.PrivateAnswer, Answer(Guid.NewGuid(), 15, 5, at.AddMinutes(4)) })
                s.TrainingAttempts[a.Id] = a;
            var practice = new VoiceCoaching(Guid.NewGuid(), session, "interview-debrief", null, null, null, Guid.NewGuid(), now, SourceRecordingId: recording, InterviewRecordId: record);
            s.VoiceCoachings[practice.Id] = practice; return 0;
        });
        return seeded;
    }

    internal static async Task Delete(IServiceProvider services, Seeded seeded)
    {
        Assert.True(seeded.Kind switch
        {
            "remembered" => await services.GetRequiredService<InterviewRecordPrivacy>().DeleteRecordAsync(seeded.Source, 1),
            "recording" => await services.GetRequiredService<RecordingService>().DeleteAsync(seeded.Source, 1),
            _ => await Transcript(services, seeded.Source),
        });
        await services.GetRequiredService<IRuntimeStore>().ReadAsync(s =>
        {
            Assert.Empty(s.VoiceCoachings); Assert.False(RecordedPracticePrivacy.PrivateSession(s, seeded.PrivateSession));        // the marker really is gone
            Assert.All(new[] { seeded.PrivateMiss, seeded.PrivatePass, seeded.PrivateAnswer }, a => Assert.Null(s.TrainingAttempts[a.Id].DeletedAt)); // and the attempts aren't
            return 0;
        });
    }
    private static async Task<bool> Transcript(IServiceProvider services, Guid document) { await services.GetRequiredService<ImportService>().DeleteAsync(document, 1); return true; }

    internal static Task OnlyTheOrdinaryMissCounts(IServiceProvider services, Seeded seeded) => services.GetRequiredService<IRuntimeStore>().ReadAsync(s =>
    {
        // The private miss adds no count, time or id, and the private pass doesn't close the ordinary miss.
        var miss = seeded.OrdinaryMiss; var expected = new LabOpenMistake("Swaps", 1, miss.SubmittedAt, miss.Id);
        Assert.Equal(expected, Assert.Single(Assert.Single(LabMistakes.List(s)).Open));
        var skills = ForgeConcepts.Build(s, miss.SubmittedAt.AddDays(1)).Skills.ToDictionary(x => x.Key);
        Assert.Equal(expected, Assert.Single(Assert.Single(skills[Algorithms].LabMistakes).Open));
        Assert.Equal([Structures], skills[Algorithms].StartHere);                                                                   // from ordinary evidence only
        Assert.Empty(skills[Transactions].Revisit);                                                                                  // the weak private answer
        return 0;
    });

    [Theory, InlineData("remembered"), InlineData("recording"), InlineData("transcript")]
    public async Task Attempts_of_a_deleted_private_interview_stay_out(string kind)
    {
        var files = new RecordingFilesFake(); using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IRecordingAudioFiles>(files)));
        using var manual = CoreInvocationContext.Enter(InvocationOrigin.ManualClient);
        var seeded = await Seed(host.Services, files, kind); await OnlyTheOrdinaryMissCounts(host.Services, seeded);
        await Delete(host.Services, seeded); await OnlyTheOrdinaryMissCounts(host.Services, seeded);

        using var owner = host.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey); TestOwnerManagement.Authorize(owner);
        var entry = Assert.Single((await owner.GetFromJsonAsync<LabMistakeEntry[]>(LabEndpoints.Prefix + "/labs/mistakes", LifeScenarioTests.Json))!);
        Assert.Equal(seeded.OrdinaryMiss.Id, Assert.Single(entry.Open).LastMissedAttemptId);
    }

    [Fact]
    public async Task A_deleted_private_interviews_answers_stay_out_of_the_week()
    {
        using var host = new ForgeApiFactory(); var now = ForgeTodayReviewTests.Now;
        await host.Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid()));
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var week = host.Services.GetRequiredService<ForgeTodayService>();
        var hidden = Answer(Guid.NewGuid(), 5, 1, now.AddHours(-2)); var ordinary = Answer(Guid.NewGuid(), 6, 2, now.AddHours(-1));
        var practice = new VoiceCoaching(Guid.NewGuid(), hidden.SessionId, "interview-debrief", null, null, null, Guid.NewGuid(), now, InterviewRecordId: Guid.NewGuid());
        await store.UpdateAsync(s => { s.TrainingAttempts[hidden.Id] = hidden; s.TrainingAttempts[ordinary.Id] = ordinary; s.VoiceCoachings[practice.Id] = practice; return 0; });
        Assert.Equal(1, (await week.BuildWeekAsync(now))!.TrainingAnswers);
        await store.UpdateAsync(s => { RecordedPracticePrivacy.PurgeSession(s, practice, now); return 0; });
        Assert.Equal(1, (await week.BuildWeekAsync(now))!.TrainingAnswers);
    }

    // The rule relies on this: retention never retires an ordinary session while leaving its attempts live.
    [Fact]
    public void Retention_retires_an_ordinary_session_only_together_with_its_attempts()
    {
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero); var state = new RuntimeState(); var old = now.AddDays(-40);
        var ended = new ConversationSession(Guid.NewGuid(), ActivityType.General, "Old", SessionStatus.Ended, null, null, old, old, []);
        var recent = Lab(ended.Id, 1, Wrong, now.AddDays(-1)); var kept = Lab(Guid.NewGuid(), 2, Wrong, now.AddDays(-1));
        state.TrainingAttempts[recent.Id] = recent; state.TrainingAttempts[kept.Id] = kept;
        var policy = new RetentionPolicy(Enabled: true, SessionDays: 30);
        PrivacyData.RetainRuntime(state, policy, now, PrivacyData.Select(state, [ended], [], policy, now));
        Assert.Contains(ended.Id, state.RetiredSessions);
        Assert.All(state.TrainingAttempts.Values.Where(a => state.RetiredSessions.Contains(a.SessionId)), a => Assert.NotNull(a.DeletedAt));
        Assert.Equal(kept.Id, Assert.Single(Assert.Single(LabMistakes.List(state)).Open).LastMissedAttemptId);
    }
}
