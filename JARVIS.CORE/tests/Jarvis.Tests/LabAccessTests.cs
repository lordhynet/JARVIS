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

    // LAB-15 and ADR 0042: every Lab route requires LabDevice, and no pilot, student or research route exists.
    [Fact]
    public void Every_Lab_route_requires_the_LabDevice_policy_and_no_pilot_route_exists()
    {
        using var host = new JarvisApiFactory();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        var lab = endpoints.Where(e => e.RoutePattern.RawText?.StartsWith(LabEndpoints.Prefix, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        Assert.NotEmpty(lab);
        Assert.All(lab, e => Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == CorePolicies.LabDevice));
        Assert.DoesNotContain(endpoints, e => e.RoutePattern.RawText is { } raw &&
            (raw.Contains("pilot", StringComparison.OrdinalIgnoreCase) || raw.Contains("student", StringComparison.OrdinalIgnoreCase) ||
             raw.Contains("cohort", StringComparison.OrdinalIgnoreCase)));
    }
}
