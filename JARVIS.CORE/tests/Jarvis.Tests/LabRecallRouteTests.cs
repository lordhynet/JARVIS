using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0053 slice 2a: the recall routes over the merged read models. Owner only and read-only; nothing is written.
public sealed class LabRecallRouteTests
{
    private const string Recall = LabEndpoints.Prefix + "/recall";
    private static readonly LabProvenance Lab = new(Guid.NewGuid(), "Google SRE book", "Google", "CC BY-NC-ND 4.0", true);

    private static async Task Seed(JarvisApiFactory host, params LearningItem[] cards) =>
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { foreach (var c in cards) s.Learning[c.Id] = c; return true; });

    private static LearningItem Card(LearningDomain topic, DateTimeOffset due, bool lab = true) =>
        new(Guid.NewGuid(), topic, "Why blameless?", "So people report problems.", 1, 5, due, due, LabProvenance: lab ? Lab : null);

    [Fact]
    public async Task The_owner_gets_due_lab_cards_sized_to_the_session_and_the_evidence_as_counts()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        var due = Card(LearningDomain.Databases, past); var later = Card(LearningDomain.Databases, DateTimeOffset.UtcNow.AddDays(3));
        var plain = Card(LearningDomain.Databases, past, lab: false);
        await Seed(host, due, later, plain);
        var view = (await owner.GetFromJsonAsync<LabRecallQueueView>(Recall + "?minutes=15", LifeScenarioTests.Json))!;
        Assert.Equal((15, false), (view.Minutes, view.PlanSaved));
        Assert.Equal([due.Id], view.Cards.Select(c => c.Id));
        Assert.Equal([LearningDomain.Databases], view.Order);
        Assert.Equal(30, (await owner.GetFromJsonAsync<LabRecallQueueView>(Recall, LifeScenarioTests.Json))!.Minutes);   // default
        var evidence = (await owner.GetFromJsonAsync<LabTopicEvidence[]>(Recall + "/evidence", LifeScenarioTests.Json))!;
        var topic = Assert.Single(evidence);
        Assert.Equal((LearningDomain.Databases, 2, true), (topic.Topic, topic.Cards, topic.TooFewToSay));
        Assert.DoesNotContain("percent", (await owner.GetStringAsync(Recall + "/evidence")).ToLowerInvariant());
    }

    // LRLP-L1: the evidence route answers from the narrow Lab read only. The fixture card exists only in that read, and any other
    // runtime read fails, so a route still reading the whole learning store would fail or find nothing.
    [Fact]
    public async Task The_evidence_route_reads_only_the_lab_rows()
    {
        var card = Card(LearningDomain.Databases, DateTimeOffset.UtcNow.AddDays(-1));
        var reader = new LabOnlyReader(new([card], []));
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IRuntimeReader>(reader)));
        using var owner = host.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey); TestOwnerManagement.Authorize(owner);
        var evidence = (await owner.GetFromJsonAsync<LabTopicEvidence[]>(Recall + "/evidence", LifeScenarioTests.Json))!;
        Assert.Equal((LearningDomain.Databases, 1), (Assert.Single(evidence).Topic, evidence[0].Cards));
        Assert.Equal(1, reader.Reads);
    }

    private sealed class LabOnlyReader(LabLearningRead lab) : IRuntimeReader
    {
        public int Reads { get; private set; }
        public Task<T> ReadAsync<T>(Func<RuntimeState, T> read, CancellationToken ct = default) => throw new InvalidOperationException("Only the Lab read is allowed.");
        public Task<LabLearningRead> ReadLabLearningAsync(CancellationToken ct = default) { Reads++; return Task.FromResult(lab); }
    }

    [Fact]
    public async Task An_unsupported_session_length_is_refused_and_nothing_is_written()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var before = await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (s.Learning.Count, s.Reviews.Count));
        using var response = await owner.GetAsync(Recall + "?minutes=45");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (s.Learning.Count, s.Reviews.Count)));
    }

    [Fact]
    public async Task Without_the_owner_key_the_routes_are_refused()
    {
        using var host = new JarvisApiFactory(); using var anonymous = host.CreateClient();
        foreach (var path in new[] { Recall, Recall + "/evidence" })
        {
            using var response = await anonymous.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    // A granted Lab phone is authenticated but is not the owner: the recall routes are owner-only (ADR 0053 §1).
    [Fact]
    public async Task A_granted_lab_phone_is_refused()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        const string deviceId = "lab-recall-phone";
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(deviceId, "Lab recall fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(deviceId);
        using var issuedResponse = await owner.PostAsJsonAsync($"/api/devices/{deviceId}/credential", new { });
        var issued = (await issuedResponse.Content.ReadFromJsonAsync<IssuedDeviceCredential>(LifeScenarioTests.Json))!;
        using (var granted = await owner.PostAsJsonAsync($"/api/devices/{deviceId}/grants",
            new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}", DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid(), "Lab")))
            granted.EnsureSuccessStatusCode();
        using var phone = host.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Key", issued.Secret);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        using (var access = await phone.GetAsync(LabEndpoints.Prefix + "/access")) { access.EnsureSuccessStatusCode(); }   // a valid Lab device
        foreach (var path in new[] { Recall, Recall + "/evidence" })
        {
            using var response = await phone.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }
}
