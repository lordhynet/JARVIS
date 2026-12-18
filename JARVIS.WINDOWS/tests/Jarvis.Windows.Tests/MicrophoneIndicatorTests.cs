using System.Threading.Channels;
using Jarvis.Windows.Client;

namespace Jarvis.Windows.Tests;

/// <summary>E402-1: the window's microphone indicator follows actual capture, not just a live connection.</summary>
public sealed class MicrophoneIndicatorTests
{
    private sealed class Watch
    {
        private readonly Channel<(VoiceFace Face, string Detail, bool Capturing)> seen = Channel.CreateUnbounded<(VoiceFace, string, bool)>();
        public Watch(CompanionTests.Fixture fixture) =>
            fixture.Controller.Changed += (state, detail) => seen.Writer.TryWrite((VoiceFace.For(state, false, detail), detail, fixture.Audio.Active));
        public async Task<(VoiceFace Face, string Detail, bool Capturing)> NextAsync(string detailPrefix)
        {
            while (true)
            {
                var next = await seen.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (next.Detail.StartsWith(detailPrefix, StringComparison.Ordinal)) return next;
            }
        }
    }

    [Fact]
    public async Task Renewal_shows_the_microphone_paused_until_the_next_window_is_ready()
    {
        await using var fixture = new CompanionTests.Fixture(); var watch = new Watch(fixture); await fixture.StartSocketAsync();
        fixture.Socket.Incoming(new { type = "ready", fence = 42, sampleRate = 24000, window = 1, locked = false, mode = "Everyday" });
        var live = await watch.NextAsync("Everyday voice connected");
        Assert.True(live.Capturing); Assert.True(live.Face.MicrophoneOn); Assert.Equal(VoiceTone.Live, live.Face.Tone);

        fixture.Socket.Incoming(new { type = "window_renewing", window = 1 });
        var renewing = await watch.NextAsync("Renewing");
        Assert.False(renewing.Capturing); Assert.False(renewing.Face.MicrophoneOn);
        Assert.DoesNotContain("hearing", renewing.Face.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("paused", renewing.Face.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(VoicePress.Stop, renewing.Face.Press);

        fixture.Socket.Incoming(new { type = "ready", fence = 42, sampleRate = 24000, window = 2, locked = false, mode = "Everyday" });
        var again = await watch.NextAsync("Everyday voice connected");
        Assert.True(again.Capturing); Assert.True(again.Face.MicrophoneOn);
    }

    [Fact]
    public async Task Fallback_consent_shows_the_microphone_only_while_it_captures_the_answer()
    {
        await using var fixture = new CompanionTests.Fixture(); var watch = new Watch(fixture); await fixture.StartSocketAsync();
        fixture.Socket.Incoming(new { type = "ready", fence = 42, sampleRate = 24000, window = 1, locked = false, mode = "Everyday" });
        Assert.True((await watch.NextAsync("Everyday voice connected")).Face.MicrophoneOn);

        fixture.Socket.Incoming(new { type = "voice_fallback_offer", captureId = "consent-1" });
        var offer = await watch.NextAsync("Serious voice is unavailable");
        Assert.False(offer.Capturing); Assert.False(offer.Face.MicrophoneOn);
        await fixture.Socket.SentAsync("voice_fallback_played");

        fixture.Socket.Incoming(new { type = "voice_fallback_capture", captureId = "consent-1" });
        var capture = await watch.NextAsync("Listening for Everyday");
        Assert.True(capture.Capturing); Assert.True(capture.Face.MicrophoneOn);

        fixture.Socket.Incoming(new { type = "voice_fallback_verifying", captureId = "consent-1" });
        var verifying = await watch.NextAsync("Checking your answer");
        Assert.False(verifying.Capturing); Assert.False(verifying.Face.MicrophoneOn);
    }

    // E402-1 R2: the window limit stops the microphone before the window says it is paused, while the stop to Core is still being sent.
    [Fact]
    public async Task The_window_limit_stops_the_microphone_before_showing_it_paused()
    {
        await using var fixture = new CompanionTests.Fixture(); var watch = new Watch(fixture); await fixture.StartSocketAsync();
        fixture.Socket.Incoming(new { type = "ready", fence = 42, sampleRate = 24000, window = 1, locked = false, mode = "Everyday" });
        Assert.True((await watch.NextAsync("Everyday voice connected")).Capturing);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); fixture.Socket.Hold = ("stop", gate);

        fixture.Socket.Incoming(new { type = "window_limit" });
        var ending = await watch.NextAsync("Ending this voice window");
        Assert.False(ending.Capturing); Assert.False(ending.Face.MicrophoneOn);
        await fixture.Socket.SentAsync("stop"); Assert.False(fixture.Audio.Active);      // still held: Core hasn't answered
        gate.SetResult();
    }

    [Fact]
    public async Task Locking_during_a_conversation_shows_the_microphone_paused()
    {
        await using var fixture = new CompanionTests.Fixture(); var watch = new Watch(fixture); await fixture.StartSocketAsync();
        fixture.Socket.Incoming(new { type = "ready", fence = 42, sampleRate = 24000, window = 1, locked = false, mode = "Everyday" });
        Assert.True((await watch.NextAsync("Everyday voice connected")).Face.MicrophoneOn);
        fixture.Locks.IsLocked = true; await fixture.Controller.LockChangedAsync();
        var locked = await watch.NextAsync("Paused because this computer is locked");
        Assert.False(locked.Capturing); Assert.False(locked.Face.MicrophoneOn);
    }
}
