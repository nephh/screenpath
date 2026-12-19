using System.Diagnostics;

namespace ScreenshotPathClip;

/// <summary>Optional diagnostic log, enabled with --log. Writes to %APPDATA%\ScreenshotPathClip\log.txt.</summary>
internal static class Log
{
    public static bool Enabled;
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static readonly object Gate = new();
    static readonly string FilePath = Path.Combine(Settings.Dir, "log.txt");

    public static void Write(string message)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} [{Clock.ElapsedMilliseconds,8}ms] {message}{Environment.NewLine}");
            }
            catch { /* logging must never break the app */ }
        }
    }
}
