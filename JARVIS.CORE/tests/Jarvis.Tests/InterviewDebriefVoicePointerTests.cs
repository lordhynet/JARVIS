using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 5c: core_interview_debrief in an ordinary conversation only says how to start the private debrief on the interview page.
// It is advertised read-only, takes no arguments, writes nothing (no record, session, practice or message), and is refused inside a
// private interview conversation like every tool other than its own coaching activity.
public sealed class InterviewDebriefVoicePointerTests
{
    [Fact]
    public async Task The_debrief_tool_points_to_the_interview_page_and_writes_nothing()
    {
        using var host = new JarvisApiFactory(); var services = host.Services;
        var tools = services.GetRequiredService<CoreVoiceTools>(); var store = services.GetRequiredService<IRuntimeStore>(); var sessions = services.GetRequiredService<ISessionStore>();
        var capability = Assert.Single(CoreVoiceTools.Capabilities, c => c.Key == CoreVoiceTools.DebriefName);
        Assert.Equal(CapabilityRisk.ReadOnly, capability.Risk);

        var now = DateTimeOffset.UtcNow; var ordinary = await CoachingScenarioTests.Session(services);
        await CoachingScenarioTests.Say(services, ordinary, "My interview just finished, let's debrief it.");
        var messagesBefore = (await sessions.GetAsync(ordinary))!.Messages!.Count;
        var before = await store.ReadAsync(s => (s.VoiceCoachings.Count, s.Learning.Count));
        var interviewsBefore = (await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ListInterviewRecordsAsync(Jarvis.Orchestrator.Interviews.InterviewRecords.OwnerScope))).Count;

        using var result = JsonDocument.Parse(await tools.ExecuteAsync(CoreVoiceTools.DebriefName, "{}", ordinary, new HashSet<Guid>(), default));
        Assert.True(result.RootElement.GetProperty("ok").GetBoolean()); var guidance = result.RootElement.GetProperty("result").GetProperty("guidance");
        Assert.Contains("Debrief by voice", guidance.GetString());

        Assert.Equal(before, await store.ReadAsync(s => (s.VoiceCoachings.Count, s.Learning.Count)));
        Assert.Equal(interviewsBefore, (await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ListInterviewRecordsAsync(Jarvis.Orchestrator.Interviews.InterviewRecords.OwnerScope))).Count);
        Assert.Equal(messagesBefore, (await sessions.GetAsync(ordinary))!.Messages!.Count);                     // nothing added to the conversation

        // Unknown arguments are refused.
        using (var refused = JsonDocument.Parse(await tools.ExecuteAsync(CoreVoiceTools.DebriefName, "{\"company\":\"Acme\"}", ordinary, new HashSet<Guid>(), default)))
            Assert.True(refused.RootElement.TryGetProperty("error", out _), refused.RootElement.GetRawText());

        // Inside a private interview conversation the tool is refused.
        var privateSession = await CoachingScenarioTests.Session(services);
        await store.UpdateAsync(s =>
        {
            var practice = new VoiceCoaching(Guid.NewGuid(), privateSession, "interview-debrief", null, null, null, Guid.Empty, now, InterviewRecordId: Guid.NewGuid());
            s.VoiceCoachings[practice.Id] = practice; return 0;
        });
        using var blocked = JsonDocument.Parse(await tools.ExecuteAsync(CoreVoiceTools.DebriefName, "{}", privateSession, new HashSet<Guid>(), default));
        Assert.Contains("private interview conversation", blocked.RootElement.GetProperty("error").GetString());
    }
}
