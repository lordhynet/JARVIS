using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0046, option C: the phone's challenge and PIN check. One guess per challenge, every wrong PIN committed before the
// refusal, the lockout, and the bindings to device, credential and target. A real Lab grant; a movable clock; no network.
public sealed class LabSourcePinVerificationTests
{
    private const string Pin = "271828", Wrong = "314159";
    private static readonly LabActor Owner = new(true, null, null);
    private static readonly LabSourcePinTarget Approve = new("google-sre-book", "Approve", 1, "");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Rig(JarvisApiFactory Host, Clock Clock, LabSourcePinChallenges Challenges, LabSourcePinService Pins,
        LabSourcePinVerification Verify, LabActor Phone)
    {
        public Task<LabSourcePinRecord?> Stored() =>
            Host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabSourcePinAsync(LabSourcePinService.OwnerScope));
        public async Task<int> Failures() => (await Stored())!.Failures;
        public async Task<string> Token(LabSourcePinTarget? target = null) => (await Verify.ChallengeAsync(Phone, target ?? Approve)).Token;
    }

    private static async Task<LabActor> GrantedPhone(JarvisApiFactory host, string deviceId) => (await GrantedPhoneWithGrant(host, deviceId)).Actor;

    private static async Task<Guid> Grant(JarvisApiFactory host, string deviceId)
    {
        using var owner = host.CreateAuthorisedClient();
        using var granted = await owner.PostAsJsonAsync($"/api/devices/{deviceId}/grants",
            new GrantDeviceCapabilityRequest(LabAccess.CapabilityId, LabAccess.CapabilityVersion, "{}", DateTimeOffset.UtcNow.AddDays(30), Guid.NewGuid(), "Lab PIN"));
        granted.EnsureSuccessStatusCode();
        return (await granted.Content.ReadFromJsonAsync<DeviceCapabilityGrantView>(LifeScenarioTests.Json))!.Id;
    }

    private static async Task<(LabActor Actor, Guid GrantId)> GrantedPhoneWithGrant(JarvisApiFactory host, string deviceId)
    {
        using var owner = host.CreateAuthorisedClient();
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new(deviceId, "Lab PIN fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync(deviceId);
        (await owner.PostAsJsonAsync($"/api/devices/{deviceId}/credential", new { })).EnsureSuccessStatusCode();
        var grant = await Grant(host, deviceId);
        var hash = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => Task.FromResult(w.Runtime.DeviceCredentials[deviceId].SecretHash));
        return (new(false, deviceId, hash, LabProtocol.Unlocked), grant);
    }

    private static async Task<Rig> Build(JarvisApiFactory host, bool setPin = true)
    {
        var clock = new Clock(); var challenges = new LabSourcePinChallenges(clock);
        var transaction = host.Services.GetRequiredService<ICoreTransaction>(); var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var pins = new LabSourcePinService(transaction, privacy, clock, challenges);
        var verify = new LabSourcePinVerification(transaction, privacy, host.Services.GetRequiredService<LabNotebookService>(), challenges, clock);
        var phone = await GrantedPhone(host, "lab-pin-phone");
        if (setPin) await pins.SetAsync(Owner, Pin);
        return new(host, clock, challenges, pins, verify, phone);
    }

    private static async Task<(int Status, string Message)> Refused(Func<Task> act)
    {
        var refusal = await Assert.ThrowsAsync<DomainException>(act);
        return (refusal.StatusCode, refusal.Message);
    }

    [Fact]
    public async Task The_right_PIN_proves_one_target_once()
    {
        using var host = new JarvisApiFactory(); var rig = await Build(host);
        var token = await rig.Token();
        var proof = await rig.Verify.VerifyAsync(rig.Phone, token, Pin, Approve);
        Assert.Equal((rig.Phone.DeviceId, LabSourcePin.Scope, Approve), (proof.DeviceId, proof.Scope, proof.Target));
        Assert.Equal("lab.sources.manage", proof.Scope);
        Assert.Equal(0, await rig.Failures());
        // The challenge is spent: the same token with the right PIN is refused, and nothing is counted.
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, token, Pin, Approve))).Status);
        Assert.Equal((0, 0), (await rig.Failures(), rig.Challenges.ActiveCount));
    }

    [Fact]
    public async Task A_wrong_PIN_is_counted_before_the_refusal_and_spends_the_challenge()
    {
        using var host = new JarvisApiFactory(); var rig = await Build(host);
        var token = await rig.Token();
        Assert.Equal((403, "Wrong PIN."), await Refused(() => rig.Verify.VerifyAsync(rig.Phone, token, Wrong, Approve)));
        Assert.Equal(1, await rig.Failures());                                                     // committed although the call threw
        // No second guess on that challenge, even with the right PIN; the count doesn't move.
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, token, Pin, Approve))).Status);
        Assert.Equal(1, await rig.Failures());
        // Missing, oversized and non-digit input are each one wrong PIN.
        foreach (var bad in new string?[] { null, new string('7', 100_000), "27182x" })
            Assert.Equal(403, (await Refused(async () => await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), bad, Approve))).Status);
        Assert.Equal(4, await rig.Failures());
        // The right PIN on a fresh challenge clears the count.
        await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Pin, Approve);
        Assert.Equal(0, await rig.Failures());
    }

    [Fact]
    public async Task Five_wrong_PINs_lock_and_ten_disable_until_the_owner_reenables()
    {
        using var host = new JarvisApiFactory(); var rig = await Build(host);
        for (var i = 1; i <= 4; i++)
        {
            Assert.Equal(403, (await Refused(async () => await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Wrong, Approve))).Status);
            rig.Clock.Now += TimeSpan.FromSeconds(11);                                             // stay inside the challenge rate limit
        }
        Assert.Equal(429, (await Refused(async () => await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Wrong, Approve))).Status);   // the fifth
        Assert.Equal(5, await rig.Failures());
        // Locked: no challenge is issued, so the right PIN can't even be tried.
        Assert.Equal(429, (await Refused(() => rig.Verify.ChallengeAsync(rig.Phone, Approve))).Status);
        for (var i = 6; i <= 9; i++)
        {
            rig.Clock.Now += LabSourcePin.LockDuration;
            Assert.Equal(429, (await Refused(async () => await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Wrong, Approve))).Status);
            Assert.Equal(i, await rig.Failures());
        }
        rig.Clock.Now += LabSourcePin.LockDuration;
        var tenth = await Refused(async () => await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Wrong, Approve));
        Assert.Equal((409, false), (tenth.Status, (await rig.Stored())!.Enabled));
        rig.Clock.Now += TimeSpan.FromDays(30);
        Assert.Equal(409, (await Refused(() => rig.Verify.ChallengeAsync(rig.Phone, Approve))).Status);                // still off a month later
        await rig.Pins.ReenableAsync(Owner);
        await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Pin, Approve);
    }

    [Fact]
    public async Task A_challenge_locked_out_after_it_was_issued_is_spent_without_a_check()
    {
        using var host = new JarvisApiFactory(); var rig = await Build(host);
        var token = await rig.Token();
        await rig.Pins.DisableAsync(Owner);                                                        // also clears challenges
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, token, Pin, Approve))).Status);
        await rig.Pins.ReenableAsync(Owner);
        // Replacing or removing the PIN clears challenges too.
        var beforeReplace = await rig.Token();
        await rig.Pins.SetAsync(Owner, "602214");
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, beforeReplace, "602214", Approve))).Status);
        var beforeRemove = await rig.Token();
        await rig.Pins.RemoveAsync(Owner);
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, beforeRemove, "602214", Approve))).Status);
        Assert.Equal((409, "No Lab-sources PIN is set. Set one in the browser."), await Refused(() => rig.Verify.ChallengeAsync(rig.Phone, Approve)));
    }

    [Fact]
    public async Task A_challenge_is_bound_to_its_device_credential_and_target()
    {
        using var host = new JarvisApiFactory(); var rig = await Build(host);
        // Another target, revision or payload: refused, the challenge is spent, and no guess is counted.
        foreach (var other in new[] { Approve with { Action = "Exclude" }, Approve with { BaseRevision = 2 }, Approve with { Key = "google-sre-workbook" },
                     Approve with { PayloadHash = new string('A', 64) } })
        {
            var token = await rig.Token(); rig.Clock.Now += TimeSpan.FromSeconds(11);
            Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, token, Pin, other))).Status);
            Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, token, Pin, Approve))).Status);   // spent
        }
        // Another granted device can't use this device's challenge, and this device's stays valid.
        var second = await GrantedPhone(host, "lab-pin-tablet");
        var mine = await rig.Token(); rig.Clock.Now += TimeSpan.FromSeconds(11);
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(second, mine, Pin, Approve))).Status);
        // A rotated credential: the old challenge doesn't match the new credential.
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone with { CredentialHash = "rotated" }, mine, Pin, Approve))).Status);
        Assert.Equal(0, await rig.Failures());
        // A device without a Lab grant gets no challenge; nor does the owner, who never needs one.
        Assert.Equal(403, (await Refused(() => rig.Verify.ChallengeAsync(new(false, "stranger", "hash", LabProtocol.Unlocked), Approve))).Status);
        Assert.Equal(403, (await Refused(() => rig.Verify.ChallengeAsync(Owner, Approve))).Status);
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(Owner, "x", Pin, Approve))).Status);
        // A locked phone gets no challenge.
        Assert.Equal(403, (await Refused(() => rig.Verify.ChallengeAsync(rig.Phone with { ReportedLock = "locked" }, Approve))).Status);
        // A malformed target is a bad request.
        foreach (var bad in new[] { Approve with { Key = "" }, Approve with { Action = new string('a', 41) }, Approve with { BaseRevision = -1 }, Approve with { PayloadHash = "abc" } })
            Assert.Equal(400, (await Refused(() => rig.Verify.ChallengeAsync(rig.Phone, bad))).Status);
    }

    [Fact]
    public async Task Challenges_are_one_per_device_expire_and_are_rate_limited()
    {
        using var host = new JarvisApiFactory(); var rig = await Build(host);
        var first = await rig.Token(); var second = await rig.Token();
        Assert.Equal(1, rig.Challenges.ActiveCount);
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, first, Pin, Approve))).Status);       // replaced by the second
        await rig.Verify.VerifyAsync(rig.Phone, second, Pin, Approve);
        // Expired after two minutes, even with the right PIN; nothing is counted.
        var old = await rig.Token(); rig.Clock.Now += LabSourcePinChallenges.Lifetime;
        Assert.Equal(403, (await Refused(() => rig.Verify.VerifyAsync(rig.Phone, old, Pin, Approve))).Status);
        Assert.Equal(0, await rig.Failures());
        // Six a minute, then refused until the window moves on.
        for (var i = 0; i < LabSourcePinChallenges.MaximumIssuesPerWindow; i++) await rig.Token();
        Assert.Equal(429, (await Refused(() => rig.Verify.ChallengeAsync(rig.Phone, Approve))).Status);
        rig.Clock.Now += LabSourcePinChallenges.IssueWindow;
        await rig.Verify.VerifyAsync(rig.Phone, await rig.Token(), Pin, Approve);
    }

    [Fact]
    public async Task The_registered_services_share_one_challenge_store()
    {
        using var host = new JarvisApiFactory();
        Assert.Same(host.Services.GetRequiredService<LabSourcePinChallenges>(), host.Services.GetRequiredService<LabSourcePinChallenges>());
        Assert.NotNull(host.Services.GetRequiredService<LabSourcePinVerification>());
        var phone = await GrantedPhone(host, "lab-pin-wired");
        await host.Services.GetRequiredService<LabSourcePinService>().SetAsync(Owner, Pin);
        var token = (await host.Services.GetRequiredService<LabSourcePinVerification>().ChallengeAsync(phone, Approve)).Token;
        // The registered management service clears the registered verifier's challenges.
        await host.Services.GetRequiredService<LabSourcePinService>().DisableAsync(Owner);
        Assert.Equal(0, host.Services.GetRequiredService<LabSourcePinChallenges>().ActiveCount);
        Assert.Equal(403, (await Refused(() => host.Services.GetRequiredService<LabSourcePinVerification>().VerifyAsync(phone, token, Pin, Approve))).Status);
    }

    // PINVER1: a challenge never outlives the grant it was issued under, even when the device is granted access again.
    [Fact]
    public async Task Revoking_the_grant_clears_challenges_and_an_old_challenge_fails_under_a_new_grant()
    {
        using var host = new JarvisApiFactory();
        var registered = host.Services.GetRequiredService<LabSourcePinChallenges>(); var verify = host.Services.GetRequiredService<LabSourcePinVerification>();
        var (phone, first) = await GrantedPhoneWithGrant(host, "lab-pin-regrant");
        await host.Services.GetRequiredService<LabSourcePinService>().SetAsync(Owner, Pin);
        // A second verifier with its own store that nothing clears: it shows the grant binding alone refuses the old challenge.
        var unwired = new LabSourcePinChallenges(TimeProvider.System);
        var bindingOnly = new LabSourcePinVerification(host.Services.GetRequiredService<ICoreTransaction>(), host.Services.GetRequiredService<IPrivacyStore>(),
            host.Services.GetRequiredService<LabNotebookService>(), unwired, TimeProvider.System);
        var token = (await verify.ChallengeAsync(phone, Approve)).Token;
        var uncleared = (await bindingOnly.ChallengeAsync(phone, Approve)).Token;
        Assert.Equal(1, registered.ActiveCount);

        Assert.True(await host.Services.GetRequiredService<DeviceGrantService>().RevokeAsync(first));
        Assert.Equal(0, registered.ActiveCount);
        Assert.NotEqual(first, await Grant(host, phone.DeviceId!));                                // the same device and credential, a new grant
        Assert.Equal(403, (await Refused(() => verify.VerifyAsync(phone, token, Pin, Approve))).Status);
        Assert.Equal(1, unwired.ActiveCount);                                                      // still held, so only the binding can refuse it
        Assert.Equal(403, (await Refused(() => bindingOnly.VerifyAsync(phone, uncleared, Pin, Approve))).Status);
        var stored = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabSourcePinAsync(LabSourcePinService.OwnerScope));
        Assert.Equal(0, stored!.Failures);                                                         // no guess was counted
        // A challenge taken under the new grant works.
        await verify.VerifyAsync(phone, (await verify.ChallengeAsync(phone, Approve)).Token, Pin, Approve);
    }

    [Fact]
    public async Task Rotating_or_revoking_the_credential_clears_that_devices_challenge()
    {
        using var host = new JarvisApiFactory();
        var registered = host.Services.GetRequiredService<LabSourcePinChallenges>(); var verify = host.Services.GetRequiredService<LabSourcePinVerification>();
        var phone = await GrantedPhone(host, "lab-pin-rotate"); var other = await GrantedPhone(host, "lab-pin-other");
        await host.Services.GetRequiredService<LabSourcePinService>().SetAsync(Owner, Pin);
        await verify.ChallengeAsync(phone, Approve); await verify.ChallengeAsync(other, Approve);
        Assert.Equal(2, registered.ActiveCount);
        await host.Services.GetRequiredService<DeviceCredentials>().IssueAsync(phone.DeviceId!, default);      // rotation
        Assert.Equal(1, registered.ActiveCount);                                                               // only that device's
        Assert.True(await host.Services.GetRequiredService<DeviceCredentials>().RevokeAsync(other.DeviceId!, default));
        Assert.Equal(0, registered.ActiveCount);
    }

    [Fact]
    public async Task Erasure_clears_every_challenge_and_the_issue_history()
    {
        using var host = new JarvisApiFactory();
        var registered = host.Services.GetRequiredService<LabSourcePinChallenges>(); var verify = host.Services.GetRequiredService<LabSourcePinVerification>();
        var phone = await GrantedPhone(host, "lab-pin-erase");
        await host.Services.GetRequiredService<LabSourcePinService>().SetAsync(Owner, Pin);
        var token = (await verify.ChallengeAsync(phone, Approve)).Token;
        Assert.Equal((1, 1), (registered.ActiveCount, registered.TrackedDevices));
        await LabSourceStorageTests.Erase(host.CreateAuthorisedClient());
        Assert.Equal((0, 0), (registered.ActiveCount, registered.TrackedDevices));
        Assert.Equal(403, (await Refused(() => verify.VerifyAsync(phone, token, Pin, Approve))).Status);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Erasure_on_PostgreSQL_clears_Lab_sources_PIN_challenges()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        var registered = host.Services.GetRequiredService<LabSourcePinChallenges>();
        registered.Issue("lab-pin-pg", "hash", Guid.NewGuid(), 0, new("google-sre-book", "Approve", 1, ""));
        Assert.Equal((1, 1), (registered.ActiveCount, registered.TrackedDevices));
        using var owner = host.AuthorisedClient();
        await LabSourceStorageTests.Erase(owner);
        Assert.Equal((0, 0), (registered.ActiveCount, registered.TrackedDevices));
    }
}
