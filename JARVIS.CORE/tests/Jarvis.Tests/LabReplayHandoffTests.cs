using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;

namespace Jarvis.Tests;

// Engineering Lab V12-13 (Phase 0 v1.2 supplement) for the lab attempt list and replay (ADR 0055, D55-I1): owner scope and handoff
// between two granted phones, through the real routes and the LabDevice policy. Attempts are the owner's, so both phones see the same
// list and replay; the open-exam withholding applies to every device; a locked or revoked phone is refused at once while the other keeps
// working. Synthetic attempts only; no model call.
public sealed class LabReplayHandoffTests
{
    private const string Attempts = LabEndpoints.Prefix + "/labs/attempts";
    private static readonly LabExercise Sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three");
    private static readonly LabPrediction Right = new(Result: [1, 2, 3], Comparisons: 3, Swaps: 2);

    private static async Task<TrainingDrillView> StartExam(HttpClient owner, Guid session) =>
        await LifeScenarioTests.Post<TrainingDrillView>(owner, "/api/training/drills", new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, Sort.Id, Exam: true));

    private static async Task<TrainingAttempt> Graded(HttpClient owner, Guid session)
    {
        var exam = await StartExam(owner, session);
        return await LifeScenarioTests.Post<TrainingAttempt>(owner, "/api/training/attempts", new SubmitTrainingAnswerRequest(Guid.NewGuid(), session, Sort.Id, Sort.Version,
            TrainingMode.RapidDrill, null, false, exam.Drill.Id, 0, Prediction: Right));
    }

    private static async Task<Guid> Session(HttpClient owner) =>
        (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab", "test-device"))).Id;

    private static async Task<LabAttemptView[]> List(HttpClient client) => (await client.GetFromJsonAsync<LabAttemptView[]>(Attempts, LifeScenarioTests.Json))!;
    private static async Task<LabAttemptReplay> Replay(HttpClient client, Guid id) => (await client.GetFromJsonAsync<LabAttemptReplay>($"{Attempts}/{id}", LifeScenarioTests.Json))!;
    private static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var response = await call; return response.StatusCode; }

    [Fact]
    public async Task Both_phones_see_the_owners_attempts_and_the_open_exam_withholds_the_solution_on_every_device()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var tablet = await LabNotesHandoffTests.Granted(host, owner, "lab-replay-tablet");
        using var phone = await LabNotesHandoffTests.Granted(host, owner, "lab-replay-phone");
        var session = await Session(owner);
        var graded = await Graded(owner, session);

        // The attempts are the owner's, not a device's: the owner and both phones list and replay the same one.
        Assert.Equal([graded.Id], (await List(tablet.Client)).Select(x => x.Id));
        Assert.Equal([graded.Id], (await List(phone.Client)).Select(x => x.Id));
        Assert.Equal((await Replay(owner, graded.Id)).Solution, (await Replay(phone.Client, graded.Id)).Solution);
        Assert.NotNull((await Replay(tablet.Client, graded.Id)).Solution);

        // Opening the same exercise version as an exam again withholds the worked solution on both phones, not just the owner's view.
        var open = await StartExam(owner, session);
        foreach (var device in new[] { tablet.Client, phone.Client })
        {
            var withheld = await Replay(device, graded.Id);
            Assert.Equal(((string?)null, (bool?)true), (withheld.Solution, withheld.Withheld));
        }
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{open.Drill.Id}/cancel", new CancelTrainingDrillRequest(open.Drill.Revision));
        Assert.NotNull((await Replay(phone.Client, graded.Id)).Solution);
    }

    [Fact]
    public async Task A_locked_or_revoked_phone_is_refused_at_once_while_the_other_keeps_its_replays()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var tablet = await LabNotesHandoffTests.Granted(host, owner, "lab-replay-tablet");
        using var phone = await LabNotesHandoffTests.Granted(host, owner, "lab-replay-phone");
        var graded = await Graded(owner, await Session(owner));

        // A locked report is refused for the list and the replay; the same phone unlocked is fine.
        using (var locked = host.CreateClient())
        {
            foreach (var header in phone.Client.DefaultRequestHeaders.Where(h => h.Key != LabProtocol.DeviceLockHeader)) locked.DefaultRequestHeaders.Add(header.Key, header.Value);
            locked.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Locked);
            Assert.Equal(HttpStatusCode.Forbidden, await Status(locked.GetAsync(Attempts)));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(locked.GetAsync($"{Attempts}/{graded.Id}")));
        }
        Assert.Single(await List(phone.Client));

        // Revoking the phone's grant stops it at once; the tablet and the attempt are unaffected.
        var grants = (await owner.GetFromJsonAsync<DeviceCapabilityGrantView[]>("/api/device-grants", LifeScenarioTests.Json))!;
        using (var revoked = await owner.DeleteAsync($"/api/device-grants/{grants.Single(g => g.DeviceId == phone.DeviceId).Id}")) revoked.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client.GetAsync(Attempts)));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client.GetAsync($"{Attempts}/{graded.Id}")));
        Assert.Equal([graded.Id], (await List(tablet.Client)).Select(x => x.Id));
        Assert.NotNull((await Replay(tablet.Client, graded.Id)).Solution);
    }
}
