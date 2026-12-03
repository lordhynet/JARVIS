using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0045 and 0046 on the phone: a granted Lab device reads the registry and applies one owner action per verified PIN,
// through the real LabDevice policy and HTTP routes. The device never becomes the owner; each change records its origin.
public sealed class LabPhoneSourceRouteTests
{
    private const string Pin = "271828", Book = "google-sre-book", DeviceId = "lab-sources-phone";
    private const string Phone = LabEndpoints.PhoneSources;
    private static string Challenge(string key = Book) => $"{Phone}/{key}/challenge";
    private static string Actions(string key = Book) => $"{Phone}/{key}/actions";

    private sealed record Lab(JarvisApiFactory Host, HttpClient Owner, HttpClient Device, Guid GrantId) : IDisposable
    {
        public void Dispose() { Device.Dispose(); Owner.Dispose(); }
        public async Task<LabSourceView> Source(string key = Book) =>
            (await Owner.GetFromJsonAsync<LabSourceView[]>(LabEndpoints.Prefix + "/sources", LifeScenarioTests.Json))!.Single(x => x.Key == key);
        public async Task<int> Failures() => (await Host.Services.GetRequiredService<ICoreTransaction>()
            .ExecuteAsync(w => w.ReadLabSourcePinAsync(LabSourcePinService.OwnerScope)))!.Failures;
        public async Task<string> Token(object action, string key = Book)
        {
            using var response = await Device.PostAsJsonAsync(Challenge(key), action, LifeScenarioTests.Json);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<LabSourcePinChallenge>(LifeScenarioTests.Json))!.Token;
        }
        public async Task<HttpStatusCode> Apply(LabEndpoints.PhoneSourceActionRequest request, string key = Book)
        {
            using var response = await Device.PostAsJsonAsync(Actions(key), request, LifeScenarioTests.Json);
            return response.StatusCode;
        }
    }

    private static async Task<Lab> Build(JarvisApiFactory host, bool setPin = true)
    {
        var owner = host.CreateAuthorisedClient();
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(DeviceId, "Lab sources fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(DeviceId);
        using var credential = await owner.PostAsJsonAsync($"/api/devices/{DeviceId}/credential", new { });
        var issued = (await credential.Content.ReadFromJsonAsync<IssuedDeviceCredential>(LifeScenarioTests.Json))!;
        using var granted = await owner.PostAsJsonAsync($"/api/devices/{DeviceId}/grants",
            new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}", DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid(), "Lab sources"));
        granted.EnsureSuccessStatusCode();
        var grant = (await granted.Content.ReadFromJsonAsync<DeviceCapabilityGrantView>(LifeScenarioTests.Json))!;
        var device = host.CreateClient();
        device.DefaultRequestHeaders.Add("X-Jarvis-Key", issued.Secret);
        device.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        var epoch = (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
        device.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        (await owner.GetAsync(LabEndpoints.Prefix + "/sources")).EnsureSuccessStatusCode();                // the owner opens the registry: seeded
        if (setPin) (await owner.PostAsJsonAsync(LabEndpoints.SourcePin, new LabEndpoints.SetLabSourcePinRequest(Pin))).EnsureSuccessStatusCode();
        return new(host, owner, device, grant.Id);
    }

    private static LabEndpoints.PhoneSourceActionRequest Approve(string? challenge, string? pin = Pin, long revision = 1) =>
        new(LabSourceAction.Approve, revision, Challenge: challenge, Pin: pin);
    private static readonly object ApproveAt1 = new { action = "Approve", baseRevision = 1 };

    [Fact]
    public async Task The_phone_reads_the_registry_and_approves_a_source_with_the_PIN_once()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        var listed = (await lab.Device.GetFromJsonAsync<LabSourceView[]>(Phone, LifeScenarioTests.Json))!;
        Assert.Equal(SourceState.Proposed, listed.Single(x => x.Key == Book).State);

        var token = await lab.Token(ApproveAt1);
        using var applied = await lab.Device.PostAsJsonAsync(Actions(), Approve(token), LifeScenarioTests.Json);
        var body = await applied.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.DoesNotContain(Pin, body); Assert.DoesNotContain(token, body);
        var source = await lab.Source();
        Assert.Equal((SourceState.Approved, 2L), (source.State, source.Revision));
        // The change records the phone as its origin; the seed and browser changes have none.
        var changes = (await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabSourceChanges!.Where(x => x.Key == Book).ToArray();
        Assert.Equal(DeviceId, changes.Single(x => x.Action == "Approve").Origin);
        Assert.All(changes.Where(x => x.Action != "Approve"), x => Assert.Null(x.Origin));
        // The challenge is spent: the same request again changes nothing, and so does a new action on the old challenge.
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(token)));
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(new(LabSourceAction.Pause, 2, Challenge: token, Pin: Pin)));
        Assert.Equal((SourceState.Approved, 2L, 0), ((await lab.Source()).State, (await lab.Source()).Revision, await lab.Failures()));
        // A browser action afterwards has no origin.
        (await lab.Owner.PostAsJsonAsync($"{LabEndpoints.Prefix}/sources/{Book}/actions", new LabSourceCommand(LabSourceAction.Pause, 2), LifeScenarioTests.Json)).EnsureSuccessStatusCode();
        Assert.Null((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabSourceChanges!.Single(x => x.Key == Book && x.Action == "Pause").Origin);
    }

    [Fact]
    public async Task A_wrong_PIN_changes_nothing_and_is_counted()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(await lab.Token(ApproveAt1), "314159")));
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(await lab.Token(ApproveAt1), pin: null)));
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(challenge: null)));                // no challenge: no guess
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve("not-a-challenge")));
        Assert.Equal((SourceState.Proposed, 1L, 2), ((await lab.Source()).State, (await lab.Source()).Revision, await lab.Failures()));
        Assert.Equal(HttpStatusCode.OK, await lab.Apply(Approve(await lab.Token(ApproveAt1))));
        Assert.Equal((SourceState.Approved, 0), ((await lab.Source()).State, await lab.Failures()));
    }

    [Fact]
    public async Task A_challenge_authorises_only_the_exact_action_it_was_issued_for()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        // Asked to approve, used to exclude: refused although the PIN is right.
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(new(LabSourceAction.Exclude, 1, Challenge: await lab.Token(ApproveAt1), Pin: Pin)));
        // Asked for one source, used on another.
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(await lab.Token(ApproveAt1)), "google-sre-workbook"));
        // Asked at revision 1, used at revision 2.
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(await lab.Token(ApproveAt1), revision: 2)));
        // A terms check: any change to the payload after the challenge is refused.
        var terms = new LabEndpoints.TermsCheckRequest("https://sre.google/workbook/", new DateOnly(2026, 12, 3), "owner", "CC BY-NC-ND 4.0", "Footer notice", SourceOperation.Link | SourceOperation.Excerpt, true);
        var termsToken = await lab.Token(new { action = "RecordTerms", baseRevision = 1, terms }, "google-sre-workbook");
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(new(LabSourceAction.RecordTerms, 1, terms with { Allowed = SourceOperation.Link | SourceOperation.StoreFull },
            Challenge: termsToken, Pin: Pin), "google-sre-workbook"));
        Assert.Equal(0, await lab.Failures());                                                            // none of these was a PIN guess
        Assert.All(await lab.Device.GetFromJsonAsync<LabSourceView[]>(Phone, LifeScenarioTests.Json) ?? [], x => Assert.Equal((SourceState.Proposed, 1L), (x.State, x.Revision)));
        // The unchanged terms check with its own challenge is recorded, with the phone as origin.
        var again = await lab.Token(new { action = "RecordTerms", baseRevision = 1, terms }, "google-sre-workbook");
        Assert.Equal(HttpStatusCode.OK, await lab.Apply(new(LabSourceAction.RecordTerms, 1, terms, Challenge: again, Pin: Pin), "google-sre-workbook"));
        Assert.Equal("CC BY-NC-ND 4.0", (await lab.Source("google-sre-workbook")).Terms!.Licence);
    }

    [Fact]
    public async Task The_action_is_rechecked_after_the_PIN_a_stale_revision_or_a_revoked_grant_changes_nothing()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host);
        // The owner changes the source in the browser after the phone took its challenge: the right PIN verifies, the action conflicts.
        var token = await lab.Token(ApproveAt1);
        (await lab.Owner.PostAsJsonAsync($"{LabEndpoints.Prefix}/sources/{Book}/actions", new LabSourceCommand(LabSourceAction.Pause, 1), LifeScenarioTests.Json)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, await lab.Apply(Approve(token)));
        Assert.Equal((SourceState.Paused, 2L, 0), ((await lab.Source()).State, (await lab.Source()).Revision, await lab.Failures()));

        // The grant is revoked after a challenge was issued: refused, nothing changes, no guess is counted.
        var later = await lab.Token(new { action = "Approve", baseRevision = 2 });
        (await lab.Owner.DeleteAsync($"/api/device-grants/{lab.GrantId}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, await lab.Apply(Approve(later, revision: 2)));
        using var list = await lab.Device.GetAsync(Phone);
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal((SourceState.Paused, 2L, 0), ((await lab.Source()).State, (await lab.Source()).Revision, await lab.Failures()));
    }

    [Fact]
    public async Task Without_a_PIN_the_epoch_or_a_device_the_phone_routes_refuse()
    {
        using var host = new JarvisApiFactory(); using var lab = await Build(host, setPin: false);
        using var noPin = await lab.Device.PostAsJsonAsync(Challenge(), ApproveAt1);
        Assert.Equal(HttpStatusCode.Conflict, noPin.StatusCode);
        // The owner in the browser never uses the PIN path.
        using var asOwner = await lab.Owner.PostAsJsonAsync(Challenge(), ApproveAt1);
        Assert.Equal(HttpStatusCode.Forbidden, asOwner.StatusCode);
        // Malformed actions are bad requests before any challenge.
        using var bad = await lab.Device.PostAsJsonAsync(Challenge(), new { action = "Approve", baseRevision = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        // No data epoch.
        lab.Device.DefaultRequestHeaders.Remove("X-Jarvis-Data-Epoch");
        using var noEpoch = await lab.Device.PostAsJsonAsync(Challenge(), ApproveAt1);
        Assert.Equal((HttpStatusCode)428, noEpoch.StatusCode);
        Assert.Equal((HttpStatusCode)428, await lab.Apply(Approve("x")));
        using var stranger = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(Phone)).StatusCode);
        Assert.Equal((SourceState.Proposed, 1L), ((await lab.Source()).State, (await lab.Source()).Revision));
    }
}
