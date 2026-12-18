namespace Jarvis.Windows.Client;

/// <summary>What pressing the big button does.</summary>
public enum VoicePress { None, Start, Stop, Setup }

/// <summary>How the big button looks. Red always means the microphone is on.</summary>
public enum VoiceTone { Idle, Busy, Waiting, Live, Problem }

/// <summary>
/// What the voice window shows for a state of the companion. The words carry the meaning as well as the colour, so the window never
/// depends on colour alone. It decides nothing: the controller owns listening, and this only describes it.
/// </summary>
public sealed record VoiceFace(string Title, string Hint, string Button, VoiceTone Tone, VoicePress Press)
{
    public const string LocalHint = "The microphone is on. Nothing leaves this computer until you say " + WakeMatcher.Spoken + ". Press the button to turn it off.";
    public bool MicrophoneOn => Tone is VoiceTone.Waiting or VoiceTone.Live;

    /// <param name="state">Null when this computer has no saved connection.</param>
    /// <param name="detail">The companion's own words for the state; shown when something is wrong.</param>
    /// <param name="trouble">Why the last call did not start, kept on screen while the companion listens again.</param>
    public static VoiceFace For(CompanionState? state, bool recording, string? detail, string? trouble = null)
    {
        if (recording) return new("Recording an interview", "The microphone and system sound are being recorded. Stop it from the recording window.", "Recording", VoiceTone.Live, VoicePress.None);
        return state switch
        {
            null => new("Not set up", "Connect this computer to JARVIS first.", "Set up", VoiceTone.Idle, VoicePress.Setup),
            CompanionState.ListeningLocally => new("Listening for “" + WakeMatcher.Phrase + "”", string.IsNullOrWhiteSpace(trouble) ? LocalHint : "The last call did not start. " + trouble.Trim() + " The microphone is still on.",
                "Listening", VoiceTone.Waiting, VoicePress.Stop),
            // Connecting also covers a connected window whose capture is paused (renewal, consent check, lock): never "hearing you".
            CompanionState.Connecting => new("Connecting to JARVIS…", (string.IsNullOrWhiteSpace(detail) ? "" : detail.Trim().TrimEnd('.') + ". ") +
                "The microphone is paused. Press the button to cancel.", "Wait", VoiceTone.Busy, VoicePress.Stop),
            CompanionState.Live => new("JARVIS is hearing you", "Live with JARVIS. Press the button to stop the microphone and the voice.", "Live", VoiceTone.Live, VoicePress.Stop),
            CompanionState.Unavailable => new("Not listening", string.IsNullOrWhiteSpace(detail) ? "Something stopped the microphone. Press the button to try again." : detail.Trim(),
                "Try again", VoiceTone.Problem, VoicePress.Start),
            _ => new("Microphone off", "Press the button, then say " + WakeMatcher.Spoken + ".", "Start listening", VoiceTone.Idle, VoicePress.Start),
        };
    }
}

/// <summary>Core accepted the voice connection and then ended it. Carries Core's own reason, cleaned and shortened, for the owner to read.</summary>
public sealed class CoreStoppedVoiceException(string? detail, string? code) : IOException("Core stopped voice. Check the device, privacy and budget status.")
{
    public const int MaxDetail = 240;
    public string? Code { get; } = Clean(code, 60);
    public string? Detail { get; } = Clean(detail, MaxDetail);
    /// <summary>The words for the window: Core's reason when it gave one, with its code.</summary>
    public string Shown => "Core stopped the voice call" + (Detail is null ? "." : ": " + Detail) + (Code is null ? "" : " (" + Code + ")");

    private static string? Clean(string? value, int most)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = string.Join(' ', new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text.Length <= most ? text : text[..(most - 1)] + "…";
    }
}

/// <summary>Turns a failure to start local listening into words the owner can act on. Never includes the exception's own text unless the app wrote it.</summary>
public static class WakeProblem
{
    public const string Generic = "Local speech is unavailable. Check the English speech resources and microphone privacy.";
    public const string Microphone = "Windows blocked the microphone. Allow it for JARVIS in Settings > Privacy & security > Microphone, then try again.";
    public const string Slow = "Windows speech did not start in time. Try again.";
    public static string Explain(Exception error) => error switch
    {
        UnauthorizedAccessException => Microphone,
        OperationCanceledException => Slow,
        InvalidOperationException authored when authored.GetType() == typeof(InvalidOperationException) && authored.Message.Length is > 0 and <= 160 => authored.Message,
        _ => Generic,
    };
}
