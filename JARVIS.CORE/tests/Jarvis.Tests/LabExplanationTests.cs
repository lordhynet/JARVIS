using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

public sealed class LabExplanationTests
{
    [Fact]
    public void Authored_examples_are_bounded_versioned_and_have_an_explicit_bridge_and_limit()
    {
        var lessons = LabExplanationCatalog.Build();
        Assert.Equal(9, lessons.Count);
        Assert.Equal(lessons.Count, lessons.Select(x => x.Id).Distinct().Count());
        foreach (var lesson in lessons)
        {
            Assert.True(lesson.Version > 0);
            Assert.NotEmpty(lesson.Concept); Assert.NotEmpty(lesson.AnalogyLimit);
            Assert.Equal(lesson.AnalogyLimit, lesson.Scenes[^1].Caption);
            Assert.Equal(lesson.AnalogyLimit, lesson.Scenes[^1].Narration);
            Assert.InRange(lesson.Scenes.Count, 2, 12);
            Assert.True(lesson.Scenes[0].Analogy);
            Assert.Contains(lesson.Scenes, x => !x.Analogy);
            Assert.Contains(lesson.Scenes, x => x.Predict is not null);
            Assert.InRange(lesson.Scenes.Sum(x => x.Seconds), 1, 180);
            foreach (var scene in lesson.Scenes)
            {
                Assert.Equal(3, scene.Nodes.Count);
                Assert.All(scene.Nodes, x => Assert.InRange(x.Length, 1, 32));
                Assert.InRange(scene.Caption.Length, 1, 260);
                Assert.InRange(scene.Narration.Length, 1, 600);
                Assert.InRange(scene.From, 0, 2); Assert.InRange(scene.To, 0, 2);
                Assert.NotEqual(scene.From, scene.To);
                Assert.InRange(scene.Seconds, 3, 20);
            }
        }
        Assert.Equal(JsonSerializer.Serialize(lessons), JsonSerializer.Serialize(LabExplanationCatalog.Build()));
        // A renderer cannot mutate the shared catalogue through a returned array.
        if (lessons[0].Scenes[0].Nodes is IList<string> mutable)
        {
            try { mutable[0] = "changed"; } catch (NotSupportedException) { /* Immutable is also acceptable. */ }
        }
        Assert.Equal("Customer", LabExplanationCatalog.Build()[0].Scenes[0].Nodes[0]);
    }

    // The phone keeps at most 12 lessons and 64 KiB as its saved public copy; keep the catalogue well inside both.
    [Fact]
    public void The_catalogue_fits_the_phones_saved_copy_with_room_to_spare()
    {
        var lessons = LabExplanationCatalog.Build();
        Assert.InRange(lessons.Count, 1, 12);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(lessons, LifeScenarioTests.Json)) <= 32_768);
    }

    [Fact]
    public async Task Explanation_route_keeps_current_Lab_device_grant_and_lock_boundaries()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateAuthorisedClient();
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(LabProtocol.ExplanationsRoute)).StatusCode);
        var ownerLessons = await owner.GetFromJsonAsync<LabExplanation[]>(LabProtocol.ExplanationsRoute, LifeScenarioTests.Json);
        Assert.Equal(9, ownerLessons!.Length);
        var devices = host.Services.GetRequiredService<DeviceService>();
        const string deviceId = "explanations-phone";
        await devices.RegisterAsync(new(deviceId, "Explanation fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(deviceId);
        using var credentialResponse = await owner.PostAsJsonAsync($"/api/devices/{deviceId}/credential", new { });
        credentialResponse.EnsureSuccessStatusCode();
        var credential = (await credentialResponse.Content.ReadFromJsonAsync<IssuedDeviceCredential>(LifeScenarioTests.Json))!;
        using var phone = host.CreateClient();
        phone.DefaultRequestHeaders.Add("X-Jarvis-Key", credential.Secret);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync(LabProtocol.ExplanationsRoute)).StatusCode);
        using var grantResponse = await owner.PostAsJsonAsync($"/api/devices/{deviceId}/grants",
            new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}",
                DateTimeOffset.UtcNow.AddDays(1), Guid.NewGuid(), "Read public worked examples"));
        grantResponse.EnsureSuccessStatusCode();
        var grant = (await grantResponse.Content.ReadFromJsonAsync<DeviceCapabilityGrantView>(LifeScenarioTests.Json))!;
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync(LabProtocol.ExplanationsRoute)).StatusCode);
        phone.DefaultRequestHeaders.Remove(LabProtocol.DeviceLockHeader);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Locked);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync(LabProtocol.ExplanationsRoute)).StatusCode);
        phone.DefaultRequestHeaders.Remove(LabProtocol.DeviceLockHeader);
        phone.DefaultRequestHeaders.Add(LabProtocol.DeviceLockHeader, LabProtocol.Unlocked);
        using var revoked = await owner.DeleteAsync($"/api/device-grants/{grant.Id}");
        revoked.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync(LabProtocol.ExplanationsRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync("/api/learning")).StatusCode);
    }
}
