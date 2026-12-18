using Jarvis.Windows.Client;

namespace Jarvis.Windows.Tests;

public sealed class MeteredAudioTests
{
    private static byte[] Tone(int milliseconds, short amplitude)
    {
        var pcm = new byte[MeteredAudio.SampleRate * milliseconds / 1000 * 2];
        for (var i = 0; i < pcm.Length / 2; i++) { var sample = i % 2 == 0 ? amplitude : (short)-amplitude; pcm[i * 2] = (byte)sample; pcm[i * 2 + 1] = (byte)(sample >> 8); }
        return pcm;
    }

    [Fact]
    public void Silence_is_zero_and_loud_sound_is_one()
    {
        Assert.Equal(0f, MeteredAudio.Level([]));
        Assert.Equal(0f, MeteredAudio.Level(new byte[960]));
        Assert.Equal(0f, MeteredAudio.Level(Tone(20, 30)));        // about −61 dB
        Assert.Equal(1f, MeteredAudio.Level(Tone(20, 20000)));     // about −4 dB
        var quiet = MeteredAudio.Level(Tone(20, 400)); var normal = MeteredAudio.Level(Tone(20, 3000));
        Assert.InRange(quiet, 0.2f, 0.4f); Assert.InRange(normal, 0.6f, 0.8f); Assert.True(normal > quiet);
    }

    [Fact]
    public void An_odd_trailing_byte_is_ignored()
    {
        var pcm = Tone(20, 3000);
        Assert.Equal(MeteredAudio.Level(pcm), MeteredAudio.Level([.. pcm, 0x7f]), 3);
    }

    [Fact]
    public async Task Captured_audio_passes_through_unchanged_and_the_level_fades_after_a_quarter_second()
    {
        long now = 1000; var inner = new Inner(); await using var audio = new MeteredAudio(inner, () => now);
        byte[]? seen = null; audio.Captured += pcm => seen = pcm;
        var sent = Tone(20, 3000); inner.Capture(sent);
        Assert.Same(sent, seen); Assert.InRange(audio.Heard, 0.6f, 0.8f);
        now += 250; Assert.InRange(audio.Heard, 0.6f, 0.8f);
        now += 1; Assert.Equal(0f, audio.Heard);
    }

    [Fact]
    public async Task Played_audio_is_measured_at_the_time_it_plays_not_when_it_arrives()
    {
        long now = 5000; var inner = new Inner(); await using var audio = new MeteredAudio(inner, () => now);
        // A second of loud speech then a second of silence arrive at once, as the realtime voice sends them.
        audio.Play("a", Tone(1000, 20000)); audio.Play("a", new byte[MeteredAudio.SampleRate * 2]);
        Assert.Equal(2, inner.Played); Assert.Equal(96000, inner.PlayedBytes);
        Assert.Equal(1f, audio.Spoke);
        now += 900; Assert.Equal(1f, audio.Spoke);
        now += 200; Assert.Equal(0f, audio.Spoke);
        // More speech arriving while the silence still plays is queued behind it.
        audio.Play("a", Tone(500, 20000)); Assert.Equal(0f, audio.Spoke);
        now += 950; Assert.Equal(1f, audio.Spoke);
        now += 500; Assert.Equal(0f, audio.Spoke);
    }

    [Fact]
    public async Task Interrupt_and_stop_clear_what_was_still_to_play()
    {
        long now = 0; var inner = new Inner(); await using var audio = new MeteredAudio(inner, () => now);
        audio.Play("a", Tone(1000, 20000)); Assert.Equal(1f, audio.Spoke);
        Assert.Equal(new PlaybackPosition("a", 7), audio.Interrupt()); Assert.Equal(0f, audio.Spoke);
        audio.Play("b", Tone(1000, 20000)); inner.Capture(Tone(20, 3000));
        audio.Stop(); Assert.Equal(1, inner.Stops); Assert.Equal(0f, audio.Spoke); Assert.Equal(0f, audio.Heard);
        audio.Play("c", Tone(1000, 20000)); inner.Fail(); Assert.Equal(0f, audio.Spoke);
    }

    [Fact]
    public async Task A_long_backlog_does_not_grow_without_limit()
    {
        long now = 0; var inner = new Inner(); await using var audio = new MeteredAudio(inner, () => now);
        for (var i = 0; i < 40; i++) audio.Play("a", Tone(1000, 20000));
        Assert.Equal(40, inner.Played);
        now += 9500; Assert.Equal(0f, audio.Spoke);
    }

    [Fact]
    public async Task Speech_made_on_this_pc_shows_a_steady_level_until_it_ends_and_failures_pass_through()
    {
        long now = 0; var inner = new Inner { Speech = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var audio = new MeteredAudio(inner, () => now); var failed = 0; audio.Failed += () => failed++;
        var speaking = audio.SpeakAsync("Hi.", CancellationToken.None);
        Assert.Equal(0.5f, audio.Spoke);
        inner.Speech.SetResult(); await speaking; Assert.Equal(0f, audio.Spoke);
        inner.Fail(); Assert.Equal(1, failed);
        await audio.StartAsync(CancellationToken.None); Assert.Equal(1, inner.Starts);
        await audio.DisposeAsync(); Assert.True(inner.Disposed);
        inner.Capture(Tone(20, 3000)); Assert.Equal(0f, audio.Heard);
    }

    private sealed class Inner : ICompanionAudio
    {
        public event Action<byte[]>? Captured; public event Action? Failed;
        public int Played, PlayedBytes, Stops, Starts; public bool Disposed; public TaskCompletionSource? Speech;
        public void Capture(byte[] pcm) => Captured?.Invoke(pcm);
        public void Fail() => Failed?.Invoke();
        public Task StartAsync(CancellationToken ct) { Starts++; return Task.CompletedTask; }
        public void Play(string itemId, ReadOnlySpan<byte> pcm) { Played++; PlayedBytes += pcm.Length; }
        public PlaybackPosition? Interrupt() => new("a", 7);
        public void Stop() => Stops++;
        public Task SpeakAsync(string text, CancellationToken ct) => Speech?.Task ?? Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
