using System.Globalization;

namespace Jarvis.Windows.Client;

/// <summary>
/// A small text log on this computer only, so a failure can be read afterwards instead of from the screen. It holds the
/// companion's state changes and the reasons it shows, which are the app's or Core's own words. It never holds audio, what
/// the owner said, keys or the connection's secrets. The file is capped and the oldest half is dropped by rotation.
/// </summary>
public sealed class CompanionLog(string path, long maxBytes = CompanionLog.DefaultMaxBytes, Func<DateTimeOffset>? now = null)
{
    public const long DefaultMaxBytes = 1_000_000;
    public const int MaxLine = 400;
    private readonly object gate = new();
    private readonly Func<DateTimeOffset> clock = now ?? (() => DateTimeOffset.Now);
    public string Path { get; } = path;

    public static CompanionLog ForThisUser() =>
        new(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jarvis.Windows", "logs", "companion.log"));

    /// <summary>Writes one line. A log that cannot be written never stops the companion.</summary>
    public void Write(string kind, string text)
    {
        var clean = new string((kind + ": " + text).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length > MaxLine) clean = clean[..(MaxLine - 1)] + "…";
        var line = clock().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) + " " + clean + Environment.NewLine;
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                var file = new FileInfo(Path);
                if (file.Exists && file.Length + line.Length > maxBytes) File.Move(Path, Path + ".1", overwrite: true);
                File.AppendAllText(Path, line);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
