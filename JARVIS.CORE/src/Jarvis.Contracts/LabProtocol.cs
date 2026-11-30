namespace Jarvis.Contracts;

// Engineering Lab request protocol (ADR 0042). Every native Lab request reports the device's current lock state in this header.
// Only the exact value "unlocked" can authorise device access; a missing, unknown or "locked" value is refused. Ending or losing
// audio ownership is never treated as an unlock.
public static class LabProtocol
{
    public const string DeviceLockHeader = "X-Jarvis-Device-Lock";
    public const string Unlocked = "unlocked";
    public const string Locked = "locked";
    // The Lab access check route (LabEndpoints maps it under its /api/lab/v1 prefix); shared with the Android Lab allowlist.
    public const string AccessRoute = "/api/lab/v1/access";
    public const string ExplanationsRoute = "/api/lab/v1/explanations";
}
