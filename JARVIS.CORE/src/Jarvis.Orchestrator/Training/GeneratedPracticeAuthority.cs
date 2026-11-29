using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Training;

// First-writer authority for every generated-practice effect (start, resume, generate, answer). It runs inside the same
// canonical transaction as the write, against current state, so a lock, handoff, expiry, retirement or newer speech that
// commits before the write refuses it. Preliminary tool/socket checks alone are not an atomic fence. Replays of an already
// committed operation are resolved before this check and create nothing.
internal static class GeneratedPracticeAuthority
{
    public static void Require(RuntimeState s, GenerationContext context, DateTimeOffset now)
    {
        Guard.Require(context.Lease is { } held && s.AudioLease is { } current && AudioFenceChanges.Matches(held, current) &&
            current.SessionId == context.SessionId && current.ExpiresAt > now && !current.Locked, 409,
            "Audio ownership changed. Continue this practice on the current device.");
        Guard.Require(!Recordings.RecordedPracticePrivacy.PrivateSession(s, context.SessionId), 403,
            "This private interview conversation only supports its selected coaching activity.");
        Guard.Require(!s.RetiredSessions.Contains(context.SessionId), 409, "This session was retired by retention.");
        var latest = s.VoiceTurns.Values.Where(t => t.SessionId == context.SessionId && t.Role == ChatRoles.User)
            .OrderByDescending(t => t.At).ThenBy(t => t.Id).FirstOrDefault();
        Guard.Require(latest is { Restricted: false } && latest.Id == context.UtteranceId, 409,
            "Newer speech was captured. Use the latest captured request for practice.");
    }
}
