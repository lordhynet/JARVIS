using Jarvis.Windows.Client;

namespace Jarvis.Windows.Tests;

public sealed class VoiceFaceTests
{
    [Fact]
    public void The_reason_the_last_call_failed_stays_on_screen_while_listening_resumes()
    {
        var face = VoiceFace.For(CompanionState.ListeningLocally, false, "Listening locally for Hey JARVIS", "Core stopped the voice call: Paid AI is globally paused.");
        Assert.Equal(VoiceTone.Waiting, face.Tone); Assert.True(face.MicrophoneOn);
        Assert.Equal("The last call did not start. Core stopped the voice call: Paid AI is globally paused. The microphone is still on.", face.Hint);
        Assert.Equal(VoiceFace.LocalHint, VoiceFace.For(CompanionState.ListeningLocally, false, "x", " ").Hint);
        Assert.Equal(VoiceFace.LocalHint, VoiceFace.For(CompanionState.ListeningLocally, false, "x").Hint);
    }

    [Fact]
    public void Cores_reason_is_cleaned_and_shortened_before_it_is_shown()
    {
        Assert.Equal("Core stopped the voice call.", new CoreStoppedVoiceException(null, null).Shown);
        Assert.Equal("Core stopped the voice call. (rate_limited)", new CoreStoppedVoiceException("  ", "rate_limited").Shown);
        Assert.Equal("Core stopped the voice call: Line one line two", new CoreStoppedVoiceException("Line one\r\n\tline two", null).Shown);
        var big = new CoreStoppedVoiceException(new string('a', 1000), new string('c', 200));
        Assert.Equal(CoreStoppedVoiceException.MaxDetail, big.Detail!.Length); Assert.EndsWith("…", big.Detail); Assert.Equal(60, big.Code!.Length);
    }

    [Theory]
    [InlineData(CompanionState.Off, VoiceTone.Idle, VoicePress.Start, false)]
    [InlineData(CompanionState.ListeningLocally, VoiceTone.Waiting, VoicePress.Stop, true)]
    [InlineData(CompanionState.Connecting, VoiceTone.Busy, VoicePress.Stop, false)]
    [InlineData(CompanionState.Live, VoiceTone.Live, VoicePress.Stop, true)]
    [InlineData(CompanionState.Unavailable, VoiceTone.Problem, VoicePress.Start, false)]
    public void Each_state_has_its_own_look_and_the_button_is_red_only_when_the_microphone_is_on(CompanionState state, VoiceTone tone, VoicePress press, bool microphone)
    {
        var face = VoiceFace.For(state, false, "detail");
        Assert.Equal(tone, face.Tone); Assert.Equal(press, face.Press); Assert.Equal(microphone, face.MicrophoneOn);
        Assert.False(string.IsNullOrWhiteSpace(face.Title)); Assert.False(string.IsNullOrWhiteSpace(face.Hint)); Assert.False(string.IsNullOrWhiteSpace(face.Button));
    }

    [Fact]
    public void Every_state_reads_differently_so_colour_is_never_the_only_signal()
    {
        var faces = Enum.GetValues<CompanionState>().Select(s => VoiceFace.For(s, false, null)).Append(VoiceFace.For(null, false, null)).Append(VoiceFace.For(CompanionState.Off, true, null)).ToArray();
        Assert.Equal(faces.Length, faces.Select(f => f.Title).Distinct().Count());
        Assert.Equal(faces.Length, faces.Select(f => f.Button).Distinct().Count());
    }

    [Fact]
    public void Local_listening_says_the_phrase_and_that_nothing_leaves_the_computer()
    {
        var face = VoiceFace.For(CompanionState.ListeningLocally, false, "Listening locally for Hey JARVIS");
        Assert.Contains(WakeMatcher.Phrase, face.Title); Assert.Contains("Nothing leaves this computer", face.Hint); Assert.Contains(WakeMatcher.Alternative, face.Hint);
    }

    [Fact]
    public void A_problem_shows_the_companions_own_words_and_offers_another_try()
    {
        Assert.Equal(WakeProblem.Microphone, VoiceFace.For(CompanionState.Unavailable, false, " " + WakeProblem.Microphone + " ").Hint);
        Assert.False(string.IsNullOrWhiteSpace(VoiceFace.For(CompanionState.Unavailable, false, " ").Hint));
    }

    [Fact]
    public void Without_a_connection_the_button_opens_setup_and_a_recording_cannot_be_pressed()
    {
        Assert.Equal(VoicePress.Setup, VoiceFace.For(null, false, null).Press);
        foreach (var state in Enum.GetValues<CompanionState>().Cast<CompanionState?>().Append(null))
        {
            var recording = VoiceFace.For(state, true, null);
            Assert.Equal(VoicePress.None, recording.Press); Assert.True(recording.MicrophoneOn);
        }
    }

    [Fact]
    public void A_failed_start_is_explained_without_leaking_another_components_text()
    {
        Assert.Equal(WakeProblem.Microphone, WakeProblem.Explain(new UnauthorizedAccessException("0x80070005 internal")));
        Assert.Equal(WakeProblem.Slow, WakeProblem.Explain(new TaskCanceledException()));
        Assert.Equal("Install an English on-device Windows speech language first.", WakeProblem.Explain(new InvalidOperationException("Install an English on-device Windows speech language first.")));
        Assert.Equal(WakeProblem.Generic, WakeProblem.Explain(new ObjectDisposedException("recognizer")));        // a subclass: not this app's words
        Assert.Equal(WakeProblem.Generic, WakeProblem.Explain(new InvalidOperationException(new string('x', 161))));
        Assert.Equal(WakeProblem.Generic, WakeProblem.Explain(new System.Runtime.InteropServices.COMException("HRESULT 0x80045509")));
    }
}
