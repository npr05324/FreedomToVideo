using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace FreedomToVideo.Services;

/// <summary>Small thread-safe rolling file logger. Never transmits data anywhere.</summary>
public static class AppLog
{
    private static readonly object Sync = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly string LogFile = Path.Combine(AppPaths.LogDirectory, "freedomtovideo.log");

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null, [CallerMemberName] string operation = "")
    {
        if (ex is not null) DiagnosticReportService.Record(ex, operation);
        Write("ERROR", ex is null ? message : message + Environment.NewLine + ex);
    }

    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                FileInfo fi = new(LogFile);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                {
                    string old = LogFile + ".old";
                    File.Delete(old);
                    File.Move(LogFile, old);
                }

                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(LogFile, line, Utf8NoBom);
            }
        }
        catch
        {
            // Logging must never take the application down.
        }
    }
}
