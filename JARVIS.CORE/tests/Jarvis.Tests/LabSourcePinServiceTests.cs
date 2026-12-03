using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0046, option C: the owner's management of the Lab-sources PIN (set, replace, disable, re-enable, remove), owner only,
// with nothing secret in the status and the PIN gone after erasure.
public sealed class LabSourcePinServiceTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private static readonly LabActor Device = new(false, "lab-phone", "hash", "unlocked");
    private const string Pin = "271828";

    private static LabSourcePinService Service(JarvisApiFactory host) => new(host.Services.GetRequiredService<ICoreTransaction>(),
        host.Services.GetRequiredService<IPrivacyStore>(), TimeProvider.System);

    private static Task<LabSourcePinRecord?> Stored(JarvisApiFactory host) =>
        host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabSourcePinAsync(LabSourcePinService.OwnerScope));

    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Only_the_owner_can_see_or_manage_the_PIN()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        await service.SetAsync(Owner, Pin);
        var before = (await Stored(host))!;
        Assert.Equal(403, await Status(() => service.StatusAsync(Device)));
        Assert.Equal(403, await Status(() => service.SetAsync(Device, "314159")));
        Assert.Equal(403, await Status(() => service.DisableAsync(Device)));
        Assert.Equal(403, await Status(() => service.ReenableAsync(Device)));
        Assert.Equal(403, await Status(() => service.RemoveAsync(Device)));
        var after = (await Stored(host))!;
        Assert.Equal((before.Revision, Convert.ToHexString(before.Hash), true), (after.Revision, Convert.ToHexString(after.Hash), after.Enabled));
    }

    [Fact]
    public async Task Setting_a_PIN_stores_only_a_hash_and_reports_nothing_secret()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        Assert.Equal((false, false, LabSourcePinGate.NotSet), ((await service.StatusAsync(Owner)).Set, (await service.StatusAsync(Owner)).Enabled, (await service.StatusAsync(Owner)).Gate));
        Assert.Null(await Stored(host));                                                           // reading the status stores nothing

        foreach (var weak in new string?[] { null, "", "12345", "000000", "123456", "27182a", new string('7', 5000) })
            Assert.Equal(400, await Status(() => service.SetAsync(Owner, weak)));
        Assert.Null(await Stored(host));

        var set = await service.SetAsync(Owner, Pin);
        Assert.Equal((true, true, 0, null, LabSourcePinGate.Open), (set.Set, set.Enabled, set.Failures, set.LockedUntil, set.Gate));
        var stored = (await Stored(host))!;
        Assert.Equal((1L, LabSourcePin.MinimumIterations, LabSourcePin.HashBytes, LabSourcePin.SaltBytes), (stored.Revision, stored.Iterations, stored.Hash.Length, stored.Salt.Length));
        Assert.True(LabSourcePin.Check(LabSourcePinService.State(stored), Pin, DateTimeOffset.UtcNow).Right);
        // The status carries no hash, salt or PIN.
        var json = System.Text.Json.JsonSerializer.Serialize(set);
        Assert.DoesNotContain(Pin, json); Assert.DoesNotContain(Convert.ToBase64String(stored.Hash), json); Assert.DoesNotContain(Convert.ToBase64String(stored.Salt), json);
        Assert.Equal(["Enabled", "Failures", "Gate", "LockedUntil", "Set", "SetAt"], typeof(LabSourcePinStatus).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_new_PIN_replaces_the_old_one_and_clears_the_guessing_state()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        await service.SetAsync(Owner, Pin);
        // Ten wrong guesses, written the way the verify step will: the PIN ends disabled.
        var store = host.Services.GetRequiredService<ICoreTransaction>();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 10; i++)
        {
            await store.ExecuteAsync(async w =>
            {
                var current = (await w.ReadLabSourcePinAsync(LabSourcePinService.OwnerScope))!;
                var (_, next) = LabSourcePin.Check(LabSourcePinService.State(current), "314159", now);
                await w.SaveLabSourcePinAsync(LabSourcePinService.Record(next, current.Revision + 1));
                return 0;
            });
            now += LabSourcePin.LockDuration;
        }
        var disabled = await service.StatusAsync(Owner);
        Assert.Equal((true, false, 10, LabSourcePinGate.Disabled), (disabled.Set, disabled.Enabled, disabled.Failures, disabled.Gate));

        // Re-enable keeps the PIN and clears the count.
        var reenabled = await service.ReenableAsync(Owner);
        Assert.Equal((true, 0, null, LabSourcePinGate.Open), (reenabled.Enabled, reenabled.Failures, reenabled.LockedUntil, reenabled.Gate));
        var kept = (await Stored(host))!;
        Assert.Equal(12L, kept.Revision);
        Assert.True(LabSourcePin.Check(LabSourcePinService.State(kept), Pin, DateTimeOffset.UtcNow).Right);

        // Disable switches phone approvals off and keeps the PIN.
        Assert.Equal((true, false, LabSourcePinGate.Disabled), ((await service.DisableAsync(Owner)).Set, (await service.StatusAsync(Owner)).Enabled, (await service.StatusAsync(Owner)).Gate));

        // A new PIN replaces the old one: new salt and hash, enabled, count cleared, revision moved on by one.
        var replaced = await service.SetAsync(Owner, "602214");
        var fresh = (await Stored(host))!;
        Assert.Equal((true, 0, 14L), (replaced.Enabled, replaced.Failures, fresh.Revision));
        Assert.NotEqual(Convert.ToHexString(kept.Salt), Convert.ToHexString(fresh.Salt));
        Assert.False(LabSourcePin.Check(LabSourcePinService.State(fresh), Pin, DateTimeOffset.UtcNow).Right);
        Assert.True(LabSourcePin.Check(LabSourcePinService.State(fresh), "602214", DateTimeOffset.UtcNow).Right);
    }

    [Fact]
    public async Task Removing_needs_a_PIN_and_leaves_none()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        Assert.Equal(404, await Status(() => service.RemoveAsync(Owner)));
        Assert.Equal(404, await Status(() => service.DisableAsync(Owner)));
        Assert.Equal(404, await Status(() => service.ReenableAsync(Owner)));
        await service.SetAsync(Owner, Pin);
        Assert.False((await service.RemoveAsync(Owner)).Set);
        Assert.Null(await Stored(host));
        Assert.Equal(LabSourcePinGate.NotSet, (await service.StatusAsync(Owner)).Gate);
        await service.SetAsync(Owner, Pin);                                                        // set afresh: the revision starts again
        Assert.Equal(1L, (await Stored(host))!.Revision);
    }

    [Fact]
    public async Task After_erasure_no_PIN_is_reported_and_none_can_be_set_until_Core_is_reopened()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        await service.SetAsync(Owner, Pin);
        await LabSourceStorageTests.Erase(host.CreateAuthorisedClient());
        Assert.Equal((false, LabSourcePinGate.NotSet), ((await service.StatusAsync(Owner)).Set, (await service.StatusAsync(Owner)).Gate));
        Assert.Equal(503, await Status(() => service.SetAsync(Owner, Pin)));
        // A request from before the erasure is told to reconnect.
        using (PrivacyContext.Enter(0)) Assert.Equal(409, await Status(() => service.StatusAsync(Owner)));
    }
}
