using Jarvis.Windows.Client;

namespace Jarvis.Windows.Tests;

public sealed class CompanionLogTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "jarvis-log-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch { } }

    [Fact]
    public void Lines_are_timestamped_single_line_and_capped()
    {
        var at = new DateTimeOffset(2026, 12, 18, 2, 30, 0, TimeSpan.Zero);
        var log = new CompanionLog(Path.Combine(folder, "logs", "companion.log"), now: () => at);
        log.Write("Problem", "Core stopped the voice call:\r\nPaid AI budget exhausted.");
        log.Write("State", new string('x', 1000));
        var lines = File.ReadAllLines(log.Path);
        Assert.Equal(2, lines.Length);
        Assert.Equal("2026-12-18 02:30:00 +00:00 Problem: Core stopped the voice call:  Paid AI budget exhausted.", lines[0]);
        Assert.Equal(27 + CompanionLog.MaxLine, lines[1].Length); Assert.EndsWith("…", lines[1]);
    }

    [Fact]
    public void A_full_log_moves_aside_and_starts_again()
    {
        var log = new CompanionLog(Path.Combine(folder, "companion.log"), maxBytes: 300);
        for (var i = 0; i < 10; i++) log.Write("State", "line " + i + " " + new string('y', 40));
        Assert.True(File.Exists(log.Path + ".1"));
        Assert.True(new FileInfo(log.Path).Length <= 300);
        Assert.Contains("line 9", File.ReadAllText(log.Path));
    }

    [Fact]
    public void A_log_that_cannot_be_written_does_not_throw()
    {
        Directory.CreateDirectory(folder);
        var blocked = Path.Combine(folder, "is-a-folder"); Directory.CreateDirectory(blocked);
        new CompanionLog(blocked).Write("State", "ignored");
    }
}
