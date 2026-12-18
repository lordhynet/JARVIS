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
    public const string LocalHint = "The microphone is on. Nothing leaves this computer until you say “" + WakeMatcher.Phrase + "”. Press the button to turn it off.";
    public bool MicrophoneOn => Tone is VoiceTone.Waiting or VoiceTone.Live;

    /// <param name="state">Null when this computer has no saved connection.</param>
    /// <param name="detail">The companion's own words for the state; shown when something is wrong.</param>
    public static VoiceFace For(CompanionState? state, bool recording, string? detail)
    {
        if (recording) return new("Recording an interview", "The microphone and system sound are being recorded. Stop it from the recording window.", "Recording", VoiceTone.Live, VoicePress.None);
        return state switch
        {
            null => new("Not set up", "Connect this computer to JARVIS first.", "Set up", VoiceTone.Idle, VoicePress.Setup),
            CompanionState.ListeningLocally => new("Listening for “" + WakeMatcher.Phrase + "”", LocalHint, "Listening", VoiceTone.Waiting, VoicePress.Stop),
            CompanionState.Connecting => new("Connecting to JARVIS…", "Press the button to cancel.", "Connecting", VoiceTone.Busy, VoicePress.Stop),
            CompanionState.Live => new("JARVIS is hearing you", "Live with JARVIS. Press the button to stop the microphone and the voice.", "Live", VoiceTone.Live, VoicePress.Stop),
            CompanionState.Unavailable => new("Not listening", string.IsNullOrWhiteSpace(detail) ? "Something stopped the microphone. Press the button to try again." : detail.Trim(),
                "Try again", VoiceTone.Problem, VoicePress.Start),
            _ => new("Microphone off", "Press the button, then say “" + WakeMatcher.Phrase + "”.", "Start listening", VoiceTone.Idle, VoicePress.Start),
        };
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
