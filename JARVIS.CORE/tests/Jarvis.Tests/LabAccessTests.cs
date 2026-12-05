using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0042: personal Lab access is an owner-granted device capability, checked on every request against current device,
// credential and grant state. The UI mode is never enforcement. No Lab data routes exist yet.
public sealed class LabAccessTests
{
    private const string Access = LabEndpoints.Prefix + "/access";

    private static GrantDeviceCapabilityRequest LabGrant(string constraints = "{}", bool preApproved = false, bool locked = false) =>
        new(LabAccess.CapabilityId, LabAccess.CapabilityVersion, constraints, DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid(),
            "Engineering Lab on my phone", preApproved, locked);

    private sealed record Phone(string DeviceId, string Secret, HttpClient Client) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private static async Task<Phone> Pair(JarvisApiFactory host, HttpClient owner, string deviceId, DeviceKind kind = DeviceKind.AndroidCompanion,
        bool verify = true)
    {
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(deviceId, "Lab fixture", kind, new(true, true, false, false, [])));
        if (verify) await devices.VerifyAsync(deviceId);
        var issued = await Post<IssuedDeviceCredential>(owner, $"/api/devices/{deviceId}/credential", new { });
        var client = host.CreateClient(); client.DefaultRequestHeaders.Add("X-Jarvis-Key", issued.Secret);
        client.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);   // an unlocked, in-hand device
        return new(deviceId, issued.Secret, client);
    }

    private static async Task<T> Post<T>(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }

    private static async Task<HttpStatusCode> Status(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return response.StatusCode;
    }

    [Fact]
    public async Task Only_the_owner_or_a_device_holding_a_current_Lab_grant_can_reach_the_Lab()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-phone");
        using var other = await Pair(host, owner, "lab-other-phone");

        Assert.Equal(HttpStatusCode.OK, await Status(owner, Access));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client, Access));   // paired, not entitled

        var grant = await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());
        var view = await phone.Client.GetFromJsonAsync<LabEndpoints.LabAccessView>(Access, LifeScenarioTests.Json);
        Assert.Equal(new LabEndpoints.LabAccessView(true, "device"), view);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(other.Client, Access));   // a grant is per device

        using (var revoke = await owner.DeleteAsync($"/api/device-grants/{grant.Id}")) revoke.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client, Access));   // revoked at once
    }

    [Fact]
    public async Task Rotating_the_credential_ends_Lab_access_until_the_owner_grants_again()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-rotating-phone");
        await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());
        Assert.Equal(HttpStatusCode.OK, await Status(phone.Client, Access));

        var rotated = await Post<IssuedDeviceCredential>(owner, $"/api/devices/{phone.DeviceId}/credential", new { });
        Assert.NotEqual(HttpStatusCode.OK, await Status(phone.Client, Access));   // the old credential no longer authenticates
        using var renewed = host.CreateClient(); renewed.DefaultRequestHeaders.Add("X-Jarvis-Key", rotated.Secret);
        renewed.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(renewed, Access));   // the grant was bound to the old credential
    }

    [Fact]
    public async Task A_device_reported_locked_by_its_current_audio_lease_is_denied()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-locked-phone");
        await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.AudioLease = new AudioLease(Guid.NewGuid(), phone.DeviceId, 1, DateTimeOffset.UtcNow.AddMinutes(5), Locked: true);
            return true;
        });
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client, Access));
    }

    [Fact]
    public async Task A_Lab_grant_never_opens_learning_Forge_or_management_and_companion_voice_is_unchanged()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-scoped-phone");
        var before = await Status(phone.Client, "/api/voice/status");
        await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());

        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client, "/api/learning"));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(phone.Client, "/api/device-grants"));
        using (var grantSelf = await phone.Client.PostAsJsonAsync($"/api/devices/{phone.DeviceId}/grants", LabGrant()))
            Assert.Equal(HttpStatusCode.Forbidden, grantSelf.StatusCode);
        Assert.Equal(before, await Status(phone.Client, "/api/voice/status"));
    }

    public static TheoryData<string> Refusals => new() { "unverified", "windows", "constraints", "pre-approved", "locked" };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task The_Lab_grant_is_refused_outside_a_verified_Android_device_with_empty_constraints(string kind)
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var device = await Pair(host, owner, $"lab-refused-{kind}", kind == "windows" ? DeviceKind.WindowsAgent : DeviceKind.AndroidCompanion,
            verify: kind != "unverified");
        var request = kind switch
        {
            "constraints" => LabGrant("""{"allowedEntityIds":["light.kitchen"]}"""),
            "pre-approved" => LabGrant(preApproved: true),
            "locked" => LabGrant(locked: true),
            _ => LabGrant()
        };
        using var response = await owner.PostAsJsonAsync($"/api/devices/{device.DeviceId}/grants", request);
        Assert.Equal(kind is "unverified" or "windows" ? HttpStatusCode.Forbidden : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Status(device.Client, Access));
    }

    [Fact]
    public void The_Lab_capability_is_never_an_executable_action_or_agent_tool()
    {
        using var host = new JarvisApiFactory();
        var catalog = host.Services.GetRequiredService<IDeviceCapabilityCatalog>();
        Assert.Contains(catalog.Installed, d => LabAccess.Is(d.Id, d.Version));
        Assert.False(catalog.Permits(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}", "{}"));
        Assert.False(catalog.AcceptsReceipt(LabAccess.CapabilityId, LabAccess.CapabilityVersion, DeviceReceiptKind.Succeeded, """{"accepted":true}"""));
        Assert.False(catalog.HasValidConstraints(LabAccess.CapabilityId, LabAccess.CapabilityVersion, """{"x":1}"""));
        Assert.True(catalog.HasValidConstraints(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}"));
        var registry = host.Services.GetRequiredService<Jarvis.Orchestrator.Domains.ICapabilityCatalog>();
        Assert.DoesNotContain(registry.Installed, c => c.Key == LabAccess.CapabilityId);
    }


    // The Android Lab allowlist uses LabProtocol.AccessRoute (generated into its contracts); it must be the route Core serves.
    [Fact]
    public void The_shared_Lab_access_route_is_the_route_Core_serves()
    {
        using var host = new JarvisApiFactory();
        var routes = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Select(e => "/" + e.RoutePattern.RawText!.TrimStart('/'));
        Assert.Contains(LabProtocol.AccessRoute, routes);
        Assert.Equal(LabEndpoints.Prefix + "/access", LabProtocol.AccessRoute);
        // The notebook routes the phone syncs with are exactly the ones Core serves.
        Assert.Contains(LabProtocol.NotebooksRoute, routes);
        Assert.Contains(LabProtocol.NotebooksRoute + "/{id:guid}", routes);
        Assert.Contains(LabProtocol.NotebooksRoute + "/{id:guid}/canvas", routes);
        Assert.Equal(LabEndpoints.Prefix + "/notebooks", LabProtocol.NotebooksRoute);
        // The phone's source registry routes (ADR 0046), as the Android allowlist builds them.
        Assert.Contains(LabProtocol.PhoneSourcesRoute, routes.Select(r => r.TrimEnd('/')));   // the group maps its list at "" (a trailing slash in the raw pattern)
        Assert.Contains(LabProtocol.PhoneSourcesRoute + "/{key}/challenge", routes);
        Assert.Contains(LabProtocol.PhoneSourcesRoute + "/{key}/actions", routes);
        Assert.Contains(LabProtocol.PhoneSourcesRoute + "/{key}/versions", routes);
        Assert.Equal(LabEndpoints.Prefix + "/phone-sources", LabProtocol.PhoneSourcesRoute);
    }

    // SYNC4: the phone's upload rule (InkSync.wireBound: 1 byte per plain ASCII character, 6 for anything an encoder might escape,
    // plus headroom) guarantees the notebook response fits its read limit, however Core escapes the canvas. Worst cases: a
    // canvas made entirely of escaped characters, and one of plain characters, both at the bound, with a maximal non-ASCII title.
    [Theory]
    [InlineData("\"")]
    [InlineData("é")]
    [InlineData("<")]
    [InlineData("a")]
    public void A_canvas_the_phone_admits_always_fits_the_phones_notebook_read_limit(string unit)
    {
        using var host = new JarvisApiFactory();
        var json = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var cost = unit == "a" ? 1 : 6;   // the phone's per-character bound for this unit
        var canvas = string.Concat(Enumerable.Repeat(unit, (LabProtocol.DeviceResponseBytes - LabProtocol.DeviceResponseHeadroom) / cost));
        var view = new LabNotebookView(Guid.NewGuid(), Guid.NewGuid(), long.MaxValue, new string('é', Jarvis.Orchestrator.Lab.LabNotebookService.MaximumTitle),
            canvas, new string('f', 64), DateTimeOffset.MaxValue);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(view, json).Length;
        Assert.True(bytes <= LabProtocol.DeviceResponseBytes, $"{bytes} bytes for '{unit}'");
        Assert.True(LabProtocol.DeviceResponseBytes - LabProtocol.DeviceResponseHeadroom <= Jarvis.Orchestrator.Lab.LabNotebookService.MaximumCanvasChars);
    }
    // LAB-15 and ADR 0042: every Lab route requires LabDevice, and no pilot, student or research route exists.
    [Fact]
    public void Every_Lab_route_requires_the_LabDevice_policy_and_no_pilot_route_exists()
    {
        using var host = new JarvisApiFactory();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        var lab = endpoints.Where(e => e.RoutePattern.RawText?.StartsWith(LabEndpoints.Prefix, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        Assert.NotEmpty(lab);
        // Every Lab route needs the LabDevice policy, or the stricter owner-only policy (ADR 0045's source registry controls: the
        // owner satisfies LabDevice too, while a Lab device grant never satisfies CoreOwner).
        Assert.All(lab, e => Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(),
            a => a.Policy == CorePolicies.LabDevice || a.Policy == CorePolicies.Owner || a.Policy == CorePolicies.LabIngestionFetch ||
                a.Policy == CorePolicies.LabSourcePinManage || a.Policy == CorePolicies.LabDerive));
        var sources = lab.Where(e => e.RoutePattern.RawText!.StartsWith(LabEndpoints.Prefix + "/sources", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(10, sources.Length);  // list, add, actions, versions, summary, lessons, notes list and create (all owner-only), fetch and lesson (step-up)
        // ADR 0047: the one route that causes outbound network use needs owner step-up, exactly; the registry routes stay owner-only.
        var fetch = Assert.Single(sources, e => e.RoutePattern.RawText!.EndsWith("/fetch", StringComparison.Ordinal));
        Assert.Equal([CorePolicies.LabIngestionFetch], fetch.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy));
        // ADR 0048: asking for a lesson spends money, so it needs owner step-up with its own scope, exactly.
        var lesson = Assert.Single(sources, e => e.RoutePattern.RawText!.EndsWith("/lesson", StringComparison.Ordinal));
        Assert.Equal([CorePolicies.LabDerive], lesson.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy));
        Assert.All(sources.Except([fetch, lesson]), e => Assert.Equal([CorePolicies.Owner], e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)));
        // ADR 0048 and ADR 0049: reviewing a lesson and putting it into practice are the owner's; a Lab device grant can do neither.
        var lessons = lab.Where(e => e.RoutePattern.RawText!.StartsWith(LabEndpoints.Prefix + "/lessons", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal([LabEndpoints.Prefix + "/lessons/{id:guid}/publish", LabEndpoints.Prefix + "/lessons/{id:guid}/retire", LabEndpoints.Prefix + "/lessons/{id:guid}/review"],
            lessons.Select(e => e.RoutePattern.RawText!).Order(StringComparer.Ordinal));
        Assert.All(lessons, e => Assert.Equal([CorePolicies.Owner], e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)));
        // ADR 0046: the Lab-sources PIN is managed by the owner only. Reading its status needs the owner; all four changes need
        // owner step-up with the PIN scope, exactly. A Lab device grant satisfies neither, so the phone can never manage the PIN.
        var pin = lab.Where(e => e.RoutePattern.RawText!.StartsWith(LabEndpoints.SourcePin, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(5, pin.Length);
        var status = Assert.Single(pin, e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods.Contains("GET"));
        Assert.Equal([CorePolicies.Owner], status.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy));
        Assert.All(pin.Except([status]), e => Assert.Equal([CorePolicies.LabSourcePinManage], e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)));
        // ADR 0053: the recall queue and its evidence are the owner's study data; a Lab device grant (the phone) is refused.
        var recall = lab.Where(e => e.RoutePattern.RawText!.StartsWith(LabEndpoints.Prefix + "/recall", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal([LabEndpoints.Prefix + "/recall/", LabEndpoints.Prefix + "/recall/diagnostic", LabEndpoints.Prefix + "/recall/evidence", LabEndpoints.Prefix + "/recall/plan", LabEndpoints.Prefix + "/recall/plan"],
            recall.Select(e => e.RoutePattern.RawText!).Order(StringComparer.Ordinal));   // the plan has a read and a replan
        Assert.All(recall, e => Assert.Equal([CorePolicies.Owner], e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)));
        // ADR 0054: editing and deleting a source note are the owner's; a granted phone may only list and create (phone routes).
        var notes = lab.Where(e => e.RoutePattern.RawText!.StartsWith(LabEndpoints.Prefix + "/notes", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal([LabEndpoints.Prefix + "/notes/{id:guid}", LabEndpoints.Prefix + "/notes/{id:guid}/delete"], notes.Select(e => e.RoutePattern.RawText!).Order(StringComparer.Ordinal));
        Assert.All(notes, e => Assert.Equal([CorePolicies.Owner], e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy)));
        // Outside the source registry, the PIN, lesson review and publishing, the recall queue and note edits, nothing in the Lab is owner-only by this exception.
        Assert.All(lab.Except(sources).Except(pin).Except(lessons).Except(recall).Except(notes), e => Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == CorePolicies.LabDevice));
        Assert.DoesNotContain(endpoints, e => e.RoutePattern.RawText is { } raw &&
            (raw.Contains("pilot", StringComparison.OrdinalIgnoreCase) || raw.Contains("student", StringComparison.OrdinalIgnoreCase) ||
             raw.Contains("cohort", StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<string?> Refusal(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        if (response.StatusCode != HttpStatusCode.Forbidden) return null;
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.TryGetProperty(LabProtocol.RefusalField, out var reason) ? reason.GetString() : "";
    }

    // INK1: a refused Lab request says why, so the phone clears its ink only on a known missing grant, never on a lock.
    [Fact]
    public async Task A_refused_Lab_request_says_whether_the_device_is_locked_or_has_no_grant()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-refusal-phone");
        Assert.Equal(LabProtocol.RefusalNotGranted, await Refusal(phone.Client, Access));                 // never granted
        var grant = await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());
        Assert.Null(await Refusal(phone.Client, Access));                                                   // granted: 200

        using (var locked = host.CreateClient())
        {
            locked.DefaultRequestHeaders.Add("X-Jarvis-Key", phone.Secret);
            locked.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Locked);
            Assert.Equal(LabProtocol.RefusalLocked, await Refusal(locked, Access));                        // reported locked
        }
        using (var silent = host.CreateClient())
        {
            silent.DefaultRequestHeaders.Add("X-Jarvis-Key", phone.Secret);
            Assert.Equal(LabProtocol.RefusalLocked, await Refusal(silent, Access));                        // no lock report
        }
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.AudioLease = new AudioLease(Guid.NewGuid(), phone.DeviceId, 1, DateTimeOffset.UtcNow.AddMinutes(5), Locked: true);
            return true;
        });
        Assert.Equal(LabProtocol.RefusalLocked, await Refusal(phone.Client, Access));                     // locked audio lease
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.AudioLease = null; return true; });

        using (var revoke = await owner.DeleteAsync($"/api/device-grants/{grant.Id}")) revoke.EnsureSuccessStatusCode();
        Assert.Equal(LabProtocol.RefusalNotGranted, await Refusal(phone.Client, Access));                 // known revocation
        // A missing grant is reported even when the device is also locked, so a lock never hides a revocation.
        using var lockedAndRevoked = host.CreateClient();
        lockedAndRevoked.DefaultRequestHeaders.Add("X-Jarvis-Key", phone.Secret);
        lockedAndRevoked.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Locked);
        Assert.Equal(LabProtocol.RefusalNotGranted, await Refusal(lockedAndRevoked, Access));
        // Non-Lab refusals keep their existing shape (no Lab reason).
        Assert.Equal("", await Refusal(phone.Client, "/api/device-grants"));
    }

    private static async Task<HttpStatusCode> StatusWithLock(JarvisApiFactory host, Phone phone, params string[] lockValues)
    {
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Jarvis-Key", phone.Secret);
        foreach (var value in lockValues) client.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, value);
        return await Status(client, Access);
    }

    // LA1: Lab access needs explicit current unlock context on the request itself; anything else refuses.
    [Fact]
    public async Task A_granted_device_must_report_itself_unlocked_on_each_request()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-lock-context-phone");
        await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());

        Assert.Equal(HttpStatusCode.OK, await StatusWithLock(host, phone, LabProtocol.Unlocked));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone));                          // no report
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone, LabProtocol.Locked));      // locked
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone, "UNLOCKED"));              // not exact
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone, "unknown"));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone, LabProtocol.Unlocked, LabProtocol.Locked));   // ambiguous
        Assert.Equal(HttpStatusCode.OK, await Status(owner, Access));   // the owner path needs no device lock report
    }

    // LA1: releasing (or expiring) a locked audio lease is never an unlock; only an explicit unlocked report reopens the Lab.
    [Fact]
    public async Task Releasing_or_expiring_a_locked_audio_lease_does_not_unlock_the_Lab()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-release-phone");
        await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());
        var now = DateTimeOffset.UtcNow; var session = Guid.NewGuid();
        await host.Services.GetRequiredService<Jarvis.Orchestrator.Sessions.ISessionStore>().AddAsync(new(session, ActivityType.General, "Lab lock",
            SessionStatus.Active, phone.DeviceId, null, now, now, [], Messages: []));
        var ownership = host.Services.GetRequiredService<AudioOwnership>();
        var ticket = await ownership.StartAsync(new(session, phone.DeviceId, true, Locked: true), default);

        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone, LabProtocol.Unlocked));   // still locked by its lease
        Assert.True(await ownership.ReleaseAsync(ticket.Lease, default));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone));                         // release is not an unlock
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone, LabProtocol.Locked));
        Assert.Equal(HttpStatusCode.OK, await StatusWithLock(host, phone, LabProtocol.Unlocked));          // explicit unlock

        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.AudioLease = ticket.Lease with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };   // an expired locked lease
            return true;
        });
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone));                         // expiry is not an unlock
        Assert.Equal(HttpStatusCode.OK, await StatusWithLock(host, phone, LabProtocol.Unlocked));
    }

    // Another device holding (even locked) audio neither blocks nor grants this device; no audio takeover is needed.
    [Fact]
    public async Task Another_devices_audio_lease_plays_no_part()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var phone = await Pair(host, owner, "lab-own-phone");
        await Post<DeviceCapabilityGrantView>(owner, $"/api/devices/{phone.DeviceId}/grants", LabGrant());
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.AudioLease = new AudioLease(Guid.NewGuid(), "some-other-device", 1, DateTimeOffset.UtcNow.AddMinutes(5), Locked: true);
            return true;
        });
        Assert.Equal(HttpStatusCode.OK, await StatusWithLock(host, phone, LabProtocol.Unlocked));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusWithLock(host, phone));
        Assert.Equal("some-other-device", await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.AudioLease!.DeviceId));
    }
}
