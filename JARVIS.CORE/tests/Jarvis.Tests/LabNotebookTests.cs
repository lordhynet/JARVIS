using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0043: notebook storage through the real LabDevice policy and HTTP routes. Replay, conflicts, tombstones, effect-time
// grant authority and the data-epoch fence. Synthetic content only.
public sealed class LabNotebookTests
{
    private const string Notebooks = LabEndpoints.Prefix + "/notebooks";
    private const string Ink = """{"strokes":[{"p":[[1,2],[3,4]]}]}""";
    private const string MoreInk = """{"strokes":[{"p":[[1,2],[3,4]]},{"p":[[5,6]]}]}""";

    private sealed record Lab(JarvisApiFactory Host, HttpClient Owner, HttpClient Phone, string DeviceId, string Secret) : IDisposable
    {
        public void Dispose() { Phone.Dispose(); Owner.Dispose(); }
    }

    private static async Task<Lab> Build(JarvisApiFactory host, string deviceId = "lab-notebook-phone")
    {
        var owner = host.CreateAuthorisedClient();
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(deviceId, "Lab notebook fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(deviceId);
        var issued = await Read<IssuedDeviceCredential>(await owner.PostAsJsonAsync($"/api/devices/{deviceId}/credential", new { }));
        await Read<DeviceCapabilityGrantView>(await owner.PostAsJsonAsync($"/api/devices/{deviceId}/grants",
            new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}", DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid(), "Lab notebooks")));
        var phone = host.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Key", issued.Secret);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        using var access = await phone.GetAsync(LabEndpoints.Prefix + "/access");
        access.EnsureSuccessStatusCode();
        var epoch = access.Headers.GetValues("X-Jarvis-Data-Epoch").Single();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);   // the epoch rule applies to the owner too
        return new(host, owner, phone, deviceId, issued.Secret);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        using (response) { response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!; }
    }

    private static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var response = await call; return response.StatusCode; }

    private static Task<HttpResponseMessage> Create(HttpClient client, Guid op, Guid id, string title = "Payment queue", string? canvas = Ink) =>
        client.PostAsJsonAsync(Notebooks, new CreateLabNotebookRequest(op, id, title, canvas));
    private static Task<HttpResponseMessage> Save(HttpClient client, Guid id, Guid op, Guid incarnation, long baseRevision, string canvas) =>
        client.PutAsJsonAsync($"{Notebooks}/{id}/canvas", new SaveLabCanvasRequest(op, incarnation, baseRevision, canvas));
    private static Task<HttpResponseMessage> Delete(HttpClient client, Guid id, Guid op, Guid incarnation, long baseRevision) =>
        client.PostAsJsonAsync($"{Notebooks}/{id}/delete", new DeleteLabNotebookRequest(op, incarnation, baseRevision));

    [Fact]
    public async Task A_granted_phone_creates_saves_and_reads_a_notebook_and_identical_retries_replay()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var id = Guid.NewGuid(); var createOp = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await Create(lab.Phone, createOp, id));
        Assert.Equal((id, 1L, false), (created.NotebookId, created.Revision, created.Replayed));
        var saveOp = Guid.NewGuid();
        var saved = await Read<LabMutationResult>(await Save(lab.Phone, id, saveOp, created.Incarnation, 1, MoreInk));
        Assert.Equal(2, saved.Revision);

        var view = await lab.Phone.GetFromJsonAsync<LabNotebookView>($"{Notebooks}/{id}", LifeScenarioTests.Json);
        Assert.Equal((2L, MoreInk), (view!.Revision, view.Canvas));
        Assert.Single((await lab.Phone.GetFromJsonAsync<LabNotebookSummary[]>(Notebooks, LifeScenarioTests.Json))!);

        // Identical retries return the original results without mutating, even after the notebook moved on.
        var third = await Read<LabMutationResult>(await Save(lab.Phone, id, Guid.NewGuid(), created.Incarnation, 2, Ink));
        Assert.Equal(3, third.Revision);
        Assert.Equal((2L, true), ((await Read<LabMutationResult>(await Save(lab.Phone, id, saveOp, created.Incarnation, 1, MoreInk))).Revision, true));
        Assert.True((await Read<LabMutationResult>(await Create(lab.Phone, createOp, id))).Replayed);
        Assert.Equal(3, (await lab.Phone.GetFromJsonAsync<LabNotebookView>($"{Notebooks}/{id}", LifeScenarioTests.Json))!.Revision);
        // The same operation ID with different input refuses instead of claiming changed strokes were saved.
        Assert.Equal(HttpStatusCode.Conflict, await Status(Save(lab.Phone, id, saveOp, created.Incarnation, 1, Ink)));
    }

    [Fact]
    public async Task A_stale_base_revision_conflicts_and_never_overwrites_another_devices_save()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var id = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await Create(lab.Phone, Guid.NewGuid(), id));
        await Read<LabMutationResult>(await Save(lab.Owner, id, Guid.NewGuid(), created.Incarnation, 1, MoreInk));   // another writer first
        using var conflict = await Save(lab.Phone, id, Guid.NewGuid(), created.Incarnation, 1, Ink);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains("current revision 2", await conflict.Content.ReadAsStringAsync());
        Assert.Equal(MoreInk, (await lab.Phone.GetFromJsonAsync<LabNotebookView>($"{Notebooks}/{id}", LifeScenarioTests.Json))!.Canvas);
    }

    [Fact]
    public async Task A_deleted_notebook_is_a_tombstone_that_no_retry_or_save_can_resurrect()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var id = Guid.NewGuid(); var createOp = Guid.NewGuid(); var pendingSave = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await Create(lab.Phone, createOp, id));
        await Read<LabMutationResult>(await Delete(lab.Phone, id, Guid.NewGuid(), created.Incarnation, 1));

        Assert.Equal(HttpStatusCode.NotFound, await Status(lab.Phone.GetAsync($"{Notebooks}/{id}")));
        Assert.Empty((await lab.Phone.GetFromJsonAsync<LabNotebookSummary[]>(Notebooks, LifeScenarioTests.Json))!);
        Assert.Equal(HttpStatusCode.Gone, await Status(Save(lab.Phone, id, pendingSave, created.Incarnation, 2, Ink)));   // queued offline save
        Assert.True((await Read<LabMutationResult>(await Create(lab.Phone, createOp, id))).Replayed);                      // late create retry
        Assert.Equal(HttpStatusCode.NotFound, await Status(lab.Phone.GetAsync($"{Notebooks}/{id}")));                      // still gone
        Assert.Equal(HttpStatusCode.Conflict, await Status(Create(lab.Phone, Guid.NewGuid(), id)));                       // the ID can't be reused
        var stored = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabNotebookAsync(LabNotebookService.OwnerScope, id));
        Assert.Equal((null, "", true), (stored!.Canvas, stored.Title, stored.DeletedAt is not null));                    // content purged
        Assert.Equal(HttpStatusCode.OK, await Status(Create(lab.Phone, Guid.NewGuid(), Guid.NewGuid())));               // a new notebook is fine
    }

    [Fact]
    public async Task Revoking_the_grant_stops_saves_and_the_service_rechecks_authority_inside_its_transaction()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var id = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await Create(lab.Phone, Guid.NewGuid(), id));
        var grant = Assert.Single((await lab.Owner.GetFromJsonAsync<DeviceCapabilityGrantView[]>("/api/device-grants", LifeScenarioTests.Json))!);
        using (var revoked = await lab.Owner.DeleteAsync($"/api/device-grants/{grant.Id}")) revoked.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Save(lab.Phone, id, Guid.NewGuid(), created.Incarnation, 1, MoreInk)));

        // Past any preliminary policy check: the service itself refuses a device without a current grant.
        var service = host.Services.GetRequiredService<LabNotebookService>();
        var error = await Assert.ThrowsAsync<DomainException>(() => service.SaveCanvasAsync(
            new LabActor(false, lab.DeviceId, PrivacyData.Hash(lab.Secret)), id, new(Guid.NewGuid(), created.Incarnation, 1, MoreInk)));
        Assert.Equal(403, error.StatusCode);
        Assert.Equal(Ink, (await lab.Owner.GetFromJsonAsync<LabNotebookView>($"{Notebooks}/{id}", LifeScenarioTests.Json))!.Canvas);
    }

    [Fact]
    public async Task Changes_need_the_current_data_epoch_and_an_unlocked_report()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        using var noEpoch = host.CreateClient();
        noEpoch.DefaultRequestHeaders.Add("X-Jarvis-Key", lab.Secret);
        noEpoch.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        Assert.Equal((HttpStatusCode)428, await Status(Create(noEpoch, Guid.NewGuid(), Guid.NewGuid())));
        noEpoch.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", "999");   // an envelope from another data generation
        Assert.Equal(HttpStatusCode.Conflict, await Status(Create(noEpoch, Guid.NewGuid(), Guid.NewGuid())));
        using var locked = host.CreateClient();
        locked.DefaultRequestHeaders.Add("X-Jarvis-Key", lab.Secret);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(locked.GetAsync(Notebooks)));   // no unlocked report
        Assert.Empty((await lab.Phone.GetFromJsonAsync<LabNotebookSummary[]>(Notebooks, LifeScenarioTests.Json))!);
    }

    public static TheoryData<string> BadInput => new() { "empty-title", "long-title", "not-json", "not-object", "too-large" };

    [Theory]
    [MemberData(nameof(BadInput))]
    public async Task Bounded_input_is_enforced_and_nothing_is_written(string kind)
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var (title, canvas) = kind switch
        {
            "empty-title" => ("  ", Ink), "long-title" => (new string('a', 121), Ink), "not-json" => ("T", "{strokes"),
            "not-object" => ("T", "[1,2]"), _ => ("T", "{\"x\":\"" + new string('a', LabNotebookService.MaximumCanvasChars) + "\"}")
        };
        Assert.Equal(HttpStatusCode.BadRequest, await Status(Create(lab.Phone, Guid.NewGuid(), Guid.NewGuid(), title, canvas)));
        Assert.Empty((await lab.Phone.GetFromJsonAsync<LabNotebookSummary[]>(Notebooks, LifeScenarioTests.Json))!);
    }

    [Fact]
    public async Task Notebooks_are_in_the_privacy_export()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var id = Guid.NewGuid();
        await Read<LabMutationResult>(await Create(lab.Phone, Guid.NewGuid(), id));
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal(id, Assert.Single(export.LabNotebooks!).Id);
    }
}

public sealed partial class PostgresSessionTests
{
    // ADR 0043 on PostgreSQL: create, save, identical-retry replay, conflicting stale base, tombstone that a late retry can't
    // resurrect, privacy export, and erase clearing notebooks and receipts.
    [PostgresFact]
    public async Task Postgres_lab_notebooks_replay_conflict_tombstone_export_and_erase()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var root = new PostgresApiFactory(database.ConnectionString);
        var services = root.Services;
        var notebooks = services.GetRequiredService<LabNotebookService>();
        var owner = new LabActor(true, null, null);
        var id = Guid.NewGuid(); var createOp = Guid.NewGuid(); var saveOp = Guid.NewGuid();
        var created = await notebooks.CreateAsync(owner, new(createOp, id, "Payment queue", """{"strokes":[]}"""));
        var saved = await notebooks.SaveCanvasAsync(owner, id, new(saveOp, created.Incarnation, 1, """{"strokes":[1]}"""));
        Assert.Equal(2, saved.Revision);
        Assert.True((await notebooks.SaveCanvasAsync(owner, id, new(saveOp, created.Incarnation, 1, """{"strokes":[1]}"""))).Replayed);
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => notebooks.SaveCanvasAsync(owner, id, new(saveOp, created.Incarnation, 1, """{"strokes":[2]}""")))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => notebooks.SaveCanvasAsync(owner, id, new(Guid.NewGuid(), created.Incarnation, 1, """{"x":1}""")))).StatusCode);

        var privacy = services.GetRequiredService<IPrivacyStore>();
        Assert.Equal(id, Assert.Single((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabNotebooks!).Id);

        await notebooks.DeleteAsync(owner, id, new(Guid.NewGuid(), created.Incarnation, 2));
        Assert.True((await notebooks.CreateAsync(owner, new(createOp, id, "Payment queue", """{"strokes":[]}"""))).Replayed);
        Assert.Equal(404, (await Assert.ThrowsAsync<DomainException>(() => notebooks.GetAsync(owner, id))).StatusCode);
        Assert.Equal(410, (await Assert.ThrowsAsync<DomainException>(() => notebooks.SaveCanvasAsync(owner, id, new(Guid.NewGuid(), created.Incarnation, 3, "{}")))).StatusCode);
        var tombstone = Assert.Single((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabNotebooks!);
        Assert.Equal((null, "", true), (tombstone.Canvas, tombstone.Title, tombstone.DeletedAt is not null));
    }
}
