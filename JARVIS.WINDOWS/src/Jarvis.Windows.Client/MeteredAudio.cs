namespace Jarvis.Windows.Client;

/// <summary>
/// Wraps the companion's audio and measures how loud it is, so the window can move with the owner's voice and with JARVIS's.
/// It changes nothing that passes through it. The loudness is two numbers held in memory; no sound is kept, stored or sent.
/// </summary>
public sealed class MeteredAudio : ICompanionAudio
{
    public const int SampleRate = 24000;
    private const int Slice = SampleRate / 20 * 2;          // 50 ms of 16-bit mono
    private const long HeardFor = 250, MaxAhead = 8000;     // milliseconds
    private readonly ICompanionAudio inner;
    private readonly Func<long> clock;
    private readonly object gate = new();
    private readonly Queue<(long At, float Level)> ahead = new();
    private long heardAt, playEnd = long.MinValue;
    private float heard, spoke;
    private int speaking;
    private bool hearing;

    public MeteredAudio(ICompanionAudio inner, Func<long>? milliseconds = null)
    {
        this.inner = inner; clock = milliseconds ?? (() => Environment.TickCount64);
        inner.Captured += OnCaptured; inner.Failed += OnFailed;
    }

    public event Action<byte[]>? Captured;
    public event Action? Failed;
    public string? LastFailure => inner.LastFailure;

    /// <summary>How loud the microphone is right now, 0 to 1. It falls to 0 a quarter of a second after the last captured sound.</summary>
    public float Heard { get { lock (gate) return hearing && clock() - heardAt <= HeardFor ? heard : 0f; } }

    /// <summary>How loud JARVIS's voice is right now, 0 to 1, following playback rather than arrival.</summary>
    public float Spoke
    {
        get
        {
            lock (gate)
            {
                var now = clock();
                while (ahead.TryPeek(out var next) && next.At <= now) spoke = ahead.Dequeue().Level;
                if (now < playEnd) return spoke;
                // Speech made on this PC has no samples to measure, so it shows as a steady middle level.
                return Volatile.Read(ref speaking) > 0 ? 0.5f : 0f;
            }
        }
    }

    /// <summary>Loudness of 16-bit little-endian samples on a 0–1 scale: silence up to −50 dB is 0 and −10 dB or louder is 1.</summary>
    public static float Level(ReadOnlySpan<byte> pcm)
    {
        var count = pcm.Length / 2; if (count == 0) return 0f;
        double sum = 0;
        for (var i = 0; i < count; i++) { var sample = (short)(pcm[i * 2] | pcm[i * 2 + 1] << 8) / 32768.0; sum += sample * sample; }
        var rms = Math.Sqrt(sum / count); if (rms <= 0) return 0f;
        return (float)Math.Clamp((20 * Math.Log10(rms) + 50) / 40, 0, 1);
    }

    private void OnCaptured(byte[] pcm)
    {
        var level = Level(pcm);
        lock (gate) { heard = level; heardAt = clock(); hearing = true; }
        Captured?.Invoke(pcm);
    }
    private void OnFailed() { Clear(); Failed?.Invoke(); }
    private void Clear() { lock (gate) { ahead.Clear(); playEnd = long.MinValue; spoke = 0; hearing = false; } }

    public Task StartAsync(CancellationToken ct) => inner.StartAsync(ct);

    public void Play(string itemId, ReadOnlySpan<byte> pcm)
    {
        inner.Play(itemId, pcm);
        lock (gate)
        {
            var now = clock(); var at = Math.Max(now, playEnd);
            if (at - now > MaxAhead) return;
            for (var offset = 0; offset < pcm.Length - 1; offset += Slice)
            {
                var part = pcm.Slice(offset, Math.Min(Slice, pcm.Length - offset));
                ahead.Enqueue((at, Level(part))); at += part.Length / 2 * 1000L / SampleRate;
            }
            playEnd = at;
        }
    }

    public PlaybackPosition? Interrupt() { lock (gate) { ahead.Clear(); playEnd = long.MinValue; spoke = 0; } return inner.Interrupt(); }
    public void Stop() { Clear(); inner.Stop(); }

    public async Task SpeakAsync(string text, CancellationToken ct)
    {
        Interlocked.Increment(ref speaking);
        try { await inner.SpeakAsync(text, ct); }
        finally { Interlocked.Decrement(ref speaking); }
    }

    public ValueTask DisposeAsync() { inner.Captured -= OnCaptured; inner.Failed -= OnFailed; Clear(); return inner.DisposeAsync(); }
}
