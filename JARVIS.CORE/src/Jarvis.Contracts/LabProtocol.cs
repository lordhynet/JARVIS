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
    // The notebook collection route; a notebook is NotebooksRoute + "/{id}" and its canvas NotebooksRoute + "/{id}/canvas".
    public const string NotebooksRoute = "/api/lab/v1/notebooks";
    // SYNC4: the phone reads at most DeviceResponseBytes per response. It uploads a canvas only if the canvas, escaped as Core
    // serialises it inside a notebook response, plus DeviceResponseHeadroom for the other fields, fits that limit.
    // The source registry for a granted phone (ADR 0045 and 0046): the list is PhoneSourcesRoute, a challenge is
    // PhoneSourcesRoute + "/{key}/challenge", an action PhoneSourcesRoute + "/{key}/actions" and the stored pages of a source
    // PhoneSourcesRoute + "/{key}/versions". Shared with the Android Lab allowlist.
    public const string PhoneSourcesRoute = "/api/lab/v1/phone-sources";
    public const int DeviceResponseBytes = 1_048_576;
    public const int DeviceResponseHeadroom = 8_192;
    // ADR 0050 §1a: the notebook canvas format the phone writes and Core reads (read-only, to check what an ask selects). Saves stay
    // verbatim. A canvas with another version is refused by both sides, never guessed.
    public const int CanvasVersion = 1;
    public const int CanvasOwnerLayer = 0;
    public const string ExplanationsRoute = "/api/lab/v1/explanations";
}
