using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Runtime;

// Personal Engineering Lab access (ADR 0042). An access capability, not a device action: the owner grants it to one verified
// Android device through the existing owner step-up grant path, and Core checks it on every Lab request. It is never
// executable as a device command, never accepts receipts, never an agent tool, and carries no constraints.
public static class LabAccess
{
    public const string CapabilityId = "jarvis.lab.personal";
    public const string CapabilityVersion = "1.0.0";
    private const string Empty = """{"type":"object","properties":{},"additionalProperties":false}""";

    public static DeviceCapabilityDescriptor Descriptor { get; } = new(CapabilityId, CapabilityVersion, "Use the personal Engineering Lab",
        "Lets this verified Android device read and write the owner's Engineering Lab notebooks. Grants no management, learning, Forge or device-action access.",
        DeviceCapabilityRisk.Sensitive, DeviceConfirmationPolicy.Owner, DeviceIdempotencyRule.NeverReplay, Empty, Empty, Empty);

    public static IReadOnlyList<DeviceCapabilityDescriptor> All { get; } = [Descriptor];

    public static bool Is(string id, string version) => id == CapabilityId && version == CapabilityVersion;

    // The only accepted constraints: an empty JSON object. There are no Home Assistant entities or Windows scopes to invent.
    public static bool HasValidConstraints(string? constraintsJson) =>
        DeviceJsonSchema.TryReadObject(constraintsJson, 64, out var constraints) && !constraints.EnumerateObject().Any();

    // Current entitlement of one authenticated device credential, read fresh on each call (never a cached claim):
    // - the device is registered, its capabilities verified, and it is an Android companion;
    // - its credential is active and is the credential presented (a rotated or revoked credential fails);
    // - an unexpired, unrevoked Lab grant exists for exactly that device, capability version and credential;
    // - explicit current lock context: this request reports the device "unlocked" (LabProtocol.DeviceLockHeader). A missing,
    //   unknown or "locked" report refuses; so does an unexpired audio lease for this device that still reports it locked.
    //   Releasing, losing or expiring audio is never an unlock, and another device's audio lease plays no part.
    public static async Task<bool> IsEntitledAsync(IRuntimeReader runtime, IDeviceGrantStore grants, string? deviceId, string? credentialHash, string? reportedLock,
        DateTimeOffset now, CancellationToken ct = default) =>
        await EvaluateAsync(runtime, grants, deviceId, credentialHash, reportedLock, now, ct) == LabEntitlement.Entitled;

    // Why a device may or may not use the Lab right now, so the phone can tell a temporary lock (keep its encrypted ink,
    // hidden) from a known loss of the Lab grant (clear its ink). Same checks as above; the lock is reported first only when
    // the device and credential are otherwise valid, so a lock report never hides a missing grant.
    public static async Task<LabEntitlement> EvaluateAsync(IRuntimeReader runtime, IDeviceGrantStore grants, string? deviceId, string? credentialHash,
        string? reportedLock, DateTimeOffset now, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(credentialHash)) return LabEntitlement.NotGranted;
        var (device, lockedLease) = await runtime.ReadAsync(s => (
            s.Devices.TryGetValue(deviceId, out var registered) && registered.CapabilitiesVerified &&
            registered.Registration.Kind == DeviceKind.AndroidCompanion &&
            s.DeviceCredentials.TryGetValue(deviceId, out var credential) && !credential.Revoked && credential.SecretHash == credentialHash,
            s.AudioLease is { } lease && lease.DeviceId == deviceId && lease.ExpiresAt > now && lease.Locked == true), ct);
        if (!device || await grants.FindActiveAsync(deviceId, CapabilityId, CapabilityVersion, credentialHash, now, ct) is null)
            return LabEntitlement.NotGranted;
        return reportedLock != LabProtocol.Unlocked || lockedLease ? LabEntitlement.Locked : LabEntitlement.Entitled;
    }
}

public enum LabEntitlement { Entitled, Locked, NotGranted }
