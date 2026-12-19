namespace Jarvis.Windows;

internal static class Program
{
    public const string ShowSignalName = "Local\\Jarvis.Windows.Companion.Show";
    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(true, "Local\\Jarvis.Windows.Companion", out var first);
        if (!first) {                                                      // already running: ask it to show its window, then leave
            try { if (EventWaitHandle.TryOpenExisting(ShowSignalName, out var show)) using (show) show.Set(); } catch { }
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayCompanion());
    }
}
