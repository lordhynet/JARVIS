using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0077 slice 1: due and overdue job follow-ups appear in the briefings (names in the owner view, a count in voice).</summary>
public sealed class CareerBriefingTests
{
    private const string Apps = "/api/career/applications";

    [Fact]
    public async Task Due_follow_ups_are_listed_in_the_owner_briefing_and_counted_in_the_voice_briefing()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var voice = host.Services.GetRequiredService<VoiceBriefingService>();
        var goal = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => { s.Goals[goal] = new(goal, 1, "Career", "Brief", JobApplicationService.CareerWorkflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now); return 0; });
        var zone = await store.ReadAsync(s => s.AgentControls.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Jarvis.Orchestrator.Training.TrainingProjection.Zone(zone)).DateTime);

        // Nothing due: the voice briefing JSON is unchanged (the count is omitted).
        var before = await voice.BuildAsync();
        Assert.Equal(0, before.JobFollowUpsDue);
        Assert.DoesNotContain("jobFollowUpsDue", JsonSerializer.Serialize(before, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Task<JobApplication> Add(string company, int? dueInDays) => LifeScenarioTests.Post<JobApplication>(owner, Apps,
            new CreateJobApplicationRequest(Guid.NewGuid(), goal, company, "Engineer", NextFollowUp: dueInDays is { } d ? today.AddDays(d) : null));
        var overdue = await Add("Alpha Corp", -2); var dueToday = await Add("Beta Corp", 0);
        await Add("Future Corp", 3); await Add("Undated Corp", null);
        var rejected = await Add("Rejected Corp", -1);
        await LifeScenarioTests.Post<JobApplication>(owner, $"{Apps}/{rejected.Id}/status", new MoveJobApplicationRequest(1, "rejected"));

        var briefing = (await owner.GetFromJsonAsync<DailyBriefing>("/api/briefing", LifeScenarioTests.Json))!;
        var section = Assert.Single(briefing.Sections, s => s.Name == "Job follow-ups");
        Assert.True(section.Available);
        var entries = ((JsonElement)section.Data!).Deserialize<BriefingFollowUp[]>(LifeScenarioTests.Json)!;
        Assert.Equal([(overdue.Id, "Alpha Corp", 2), (dueToday.Id, "Beta Corp", 0)], entries.Select(e => (e.ApplicationId, e.Company, e.DaysOverdue)));

        var spoken = await voice.BuildAsync();
        Assert.Equal(2, spoken.JobFollowUpsDue);
        var json = JsonSerializer.Serialize(spoken, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("Alpha Corp", json); Assert.DoesNotContain("Beta Corp", json);   // voice gets a count, never a company
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= VoiceBriefingService.MaximumBytes);
    }
}
