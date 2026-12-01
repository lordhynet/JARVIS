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
    // A refused Lab request says why in its 403 body (field RefusalField): a temporary lock keeps the phone's encrypted ink
    // hidden, while a known missing grant clears it.
    public const string RefusalField = "labRefusal";
    public const string RefusalLocked = "locked";
    public const string RefusalNotGranted = "not_granted";
}
