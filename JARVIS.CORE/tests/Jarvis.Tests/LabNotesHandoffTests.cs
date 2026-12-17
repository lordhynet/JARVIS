using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// Engineering Lab V12-13 (Phase 0 v1.2 supplement) for AI notes (ADR 0050): owner scope, revisions and handoff between two granted
// phones, through the real Lab routes and the LabDevice policy. Notes belong to the owner, not to a device; a decision is bound to
// its operation ID whichever device sends it; a save on one phone moves the revision for both; a revoked or locked phone loses access
// at once. Synthetic content only; no model call.
public sealed class LabNotesHandoffTests
{
    private const string Notebooks = LabEndpoints.Prefix + "/notebooks";
    private const string Canvas = "{\"v\":1,\"strokes\":[{\"id\":\"a\",\"layer\":0,\"w\":3,\"c\":1,\"p\":[[1,2,0.5,8]]}],\"removed\":[]}";

    internal sealed record Phone(HttpClient Client, string DeviceId) : IDisposable { public void Dispose() => Client.Dispose(); }

    internal static async Task<Phone> Granted(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, HttpClient owner, string deviceId)
    {
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(deviceId, "Lab notes fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(deviceId);
        var issued = await Read<IssuedDeviceCredential>(await owner.PostAsJsonAsync($"/api/devices/{deviceId}/credential", new { }));
        await Read<DeviceCapabilityGrantView>(await owner.PostAsJsonAsync($"/api/devices/{deviceId}/grants",
            new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}", host.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(30), Guid.NewGuid(), "Lab notes")));
        var phone = host.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Key", issued.Secret);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        using var access = await phone.GetAsync(LabEndpoints.Prefix + "/access");
        access.EnsureSuccessStatusCode();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", access.Headers.GetValues("X-Jarvis-Data-Epoch").Single());
        return new(phone, deviceId);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        using (response) { Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}"); return (await response.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!; }
    }

    private static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var response = await call; return response.StatusCode; }

    private static Task<HttpResponseMessage> Decide(HttpClient client, Guid notebook, Guid note, Guid operation, string decision, int revision) =>
        client.PostAsJsonAsync($"{Notebooks}/{notebook}/notes/{note}/decision", new { operationId = operation, decision, expectedRevision = revision });

    private static async Task<LabNoteView[]> Notes(HttpClient client, Guid notebook) =>
        (await client.GetFromJsonAsync<LabNoteView[]>($"{Notebooks}/{notebook}/notes", LifeScenarioTests.Json))!;

    private static Task AddNote(JarvisApiFactory host, Guid notebook, Guid incarnation, Guid id, long revision) =>
        host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w =>
        {
            await w.AddLabOverlayAsync(new(LabNotebookService.OwnerScope, id, notebook, incarnation, Guid.NewGuid(), revision, $"Note {id:N}", new(1, 1, 10, 10),
                LabOverlayStatus.Proposed, 1, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            return 0;
        });

    [Fact]
    public async Task Notes_belong_to_the_owner_so_a_second_phone_sees_and_decides_what_the_first_one_asked_about()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var tablet = await Granted(host, owner, "lab-notes-tablet"); using var phone = await Granted(host, owner, "lab-notes-phone");
        var notebook = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await tablet.Client.PostAsJsonAsync(Notebooks, new CreateLabNotebookRequest(Guid.NewGuid(), notebook, "Write path", Canvas)));
        var note = Guid.NewGuid();
        await AddNote(host, notebook, created.Incarnation, note, 1);

        // The phone that didn't create the notebook sees the same note and accepts it; the tablet then sees it accepted.
        Assert.Equal([note], (await Notes(phone.Client, notebook)).Select(n => n.Id));
        var accept = Guid.NewGuid();
        Assert.Equal(LabOverlayStatus.Accepted, (await Read<LabNoteDecisionResult>(await Decide(phone.Client, notebook, note, accept, "Accept", 1))).Note!.Status);
        Assert.Equal(LabOverlayStatus.Accepted, (await Notes(tablet.Client, notebook)).Single().Status);

        // A decision's operation ID is bound to what it decided, whichever device retries it: the same decision replays, another refuses.
        Assert.True((await Read<LabNoteDecisionResult>(await Decide(tablet.Client, notebook, note, accept, "Accept", 1))).Replayed);
        Assert.Equal(HttpStatusCode.Conflict, await Status(Decide(tablet.Client, notebook, note, accept, "Reject", 2)));
        // The owner's own key sees the same notes: they are the owner's, not a device's.
        Assert.Equal([note], (await Notes(owner, notebook)).Select(n => n.Id));
    }

    [Fact]
    public async Task A_save_on_one_phone_moves_the_revision_for_both_so_the_other_cant_accept_or_undo_against_the_old_drawing()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var tablet = await Granted(host, owner, "lab-notes-tablet"); using var phone = await Granted(host, owner, "lab-notes-phone");
        var notebook = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await tablet.Client.PostAsJsonAsync(Notebooks, new CreateLabNotebookRequest(Guid.NewGuid(), notebook, "Write path", Canvas)));
        Guid proposed = Guid.NewGuid(), accepted = Guid.NewGuid();
        await AddNote(host, notebook, created.Incarnation, proposed, 1); await AddNote(host, notebook, created.Incarnation, accepted, 1);
        await Read<LabNoteDecisionResult>(await Decide(phone.Client, notebook, accepted, Guid.NewGuid(), "Accept", 1));

        // The tablet draws more; the phone, still holding revision 1, can neither accept the proposed note nor undo the accepted one.
        await Read<LabMutationResult>(await tablet.Client.PutAsJsonAsync($"{Notebooks}/{notebook}/canvas", new SaveLabCanvasRequest(Guid.NewGuid(), created.Incarnation, 1, Canvas)));
        var notes = (await Notes(phone.Client, notebook)).ToDictionary(n => n.Id);
        Assert.Equal((LabOverlayStatus.Stale, LabOverlayStatus.Accepted), (notes[proposed].Status, notes[accepted].Status));
        Assert.Equal(HttpStatusCode.Conflict, await Status(Decide(phone.Client, notebook, proposed, Guid.NewGuid(), "Accept", notes[proposed].Revision)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(Decide(phone.Client, notebook, accepted, Guid.NewGuid(), "Undo", notes[accepted].Revision)));
        // Either phone can still clear the stale note.
        Assert.Null((await Read<LabNoteDecisionResult>(await Decide(tablet.Client, notebook, proposed, Guid.NewGuid(), "Reject", notes[proposed].Revision))).Note);
    }

    [Fact]
    public async Task A_revoked_phone_loses_the_notes_at_once_and_a_locked_one_is_refused_while_the_other_keeps_working()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        using var tablet = await Granted(host, owner, "lab-notes-tablet"); using var phone = await Granted(host, owner, "lab-notes-phone");
        var notebook = Guid.NewGuid();
        var created = await Read<LabMutationResult>(await tablet.Client.PostAsJsonAsync(Notebooks, new CreateLabNotebookRequest(Guid.NewGuid(), notebook, "Write path", Canvas)));
        var note = Guid.NewGuid();
        await AddNote(host, notebook, created.Incarnation, note, 1);

        // A locked report is refused for notes as for any Lab request; the same phone unlocked is fine.
        using (var locked = host.CreateClient())
        {
            foreach (var header in phone.Client.DefaultRequestHeaders.Where(h => h.Key != LabProtocol.DeviceLockHeader)) locked.DefaultRequestHeaders.Add(header.Key, header.Value);
            locked.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Locked);
            Assert.Equal(HttpStatusCode.Forbidden, await Status(locked.GetAsync($"{Notebooks}/{notebook}/notes")));
            Assert.Equal(HttpStatusCode.Forbidden, await Status(Decide(locked, notebook, note, Guid.NewGuid(), "Accept", 1)));
        }
        Assert.Single(await Notes(phone.Client, notebook));

        // Revoking the phone's grant stops it listing or deciding at once; the tablet is unaffected and the note is untouched.
        var grants = (await owner.GetFromJsonAsync<DeviceCapabilityGrantView[]>("/api/device-grants", LifeScenarioTests.Json))!;
        var phoneGrant = grants.Single(g => g.DeviceId == phone.DeviceId);
        using (var revoked = await owner.DeleteAsync($"/api/device-grants/{phoneGrant.Id}")) revoked.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client.GetAsync($"{Notebooks}/{notebook}/notes")));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(Decide(phone.Client, notebook, note, Guid.NewGuid(), "Accept", 1)));
        Assert.Equal(LabOverlayStatus.Proposed, (await Notes(tablet.Client, notebook)).Single().Status);
        Assert.Equal(LabOverlayStatus.Accepted, (await Read<LabNoteDecisionResult>(await Decide(tablet.Client, notebook, note, Guid.NewGuid(), "Accept", 1))).Note!.Status);
    }
}
