using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace FreedomToVideo.Services;

internal sealed record ErrorDiagnostic(DateTimeOffset Time, string Operation, string? ExceptionType, int? HResult, string[] Methods);

internal static class DiagnosticReportService
{
    internal const string Recipient = "npr05324@police.go.kr";
    private static readonly object Sync = new();
    private static ErrorDiagnostic? _latest;

    internal static ErrorDiagnostic Describe(Exception? exception, string operation)
    {
        // Deliberately exclude exception messages, file names, input data and source paths.
        var methods = exception is null ? Array.Empty<string>() :
            new StackTrace(exception, fNeedFileInfo: false).GetFrames()
                .Select(frame => frame.GetMethod())
                .Where(method => method is not null)
                .Select(method => SafeIdentifier($"{method!.DeclaringType?.FullName}.{method.Name}", 96))
                .Where(method => method.Length > 0)
                .Take(5).ToArray();
        return new ErrorDiagnostic(DateTimeOffset.UtcNow, SafeIdentifier(operation, 64),
            exception?.GetType().FullName, exception?.HResult, methods);
    }

    internal static void Record(Exception exception, string operation)
    {
        try { Store(Describe(exception, operation)); }
        catch { /* A diagnostic must not interfere with the original error. */ }
    }

    internal static ErrorDiagnostic Notice()
    {
        lock (Sync)
        {
            if (_latest is { ExceptionType: not null } recent && (DateTimeOffset.UtcNow - recent.Time).TotalSeconds is >= 0 and <= 5)
                return recent;
            var diagnostic = Describe(null, "VisibleError");
            Store(diagnostic);
            return diagnostic;
        }
    }

    internal static ErrorDiagnostic? Latest()
    {
        lock (Sync)
        {
            if (_latest is not null) return _latest;
            try
            {
                var file = new FileInfo(DiagnosticPath);
                if (file.Exists && file.Length <= 8192)
                    _latest = JsonSerializer.Deserialize<ErrorDiagnostic>(File.ReadAllText(file.FullName));
            }
            catch { /* An unreadable report is treated as unavailable. */ }
            return _latest;
        }
    }

    internal static string Render(ErrorDiagnostic? diagnostic)
    {
        var lines = new List<string>
        {
            $"FreedomToVideo {AppPaths.Version}",
            $"Windows {Environment.OSVersion.Version} · {AppPaths.ProcessArchitecture}"
        };
        if (diagnostic is not null)
        {
            lines.Add($"UTC: {diagnostic.Time.ToString("u", CultureInfo.InvariantCulture)}");
            lines.Add($"Operation: {SafeIdentifier(diagnostic.Operation, 64)}");
            if (!string.IsNullOrWhiteSpace(diagnostic.ExceptionType))
                lines.Add($"Exception: {SafeIdentifier(diagnostic.ExceptionType, 96)}");
            if (diagnostic.HResult is int code)
                lines.Add($"HRESULT: 0x{code:X8}");
            foreach (string method in (diagnostic.Methods ?? Array.Empty<string>()).Take(5))
                lines.Add($"  {SafeIdentifier(method, 96)}");
        }
        return string.Join("\r\n", lines);
    }

    internal static Uri DraftUri(string diagnostic)
    {
        string separator = "\r\n\r\n";
        string body = "문제가 발생하기 전 수행한 작업:\r\n" + separator + diagnostic;
        return new Uri($"mailto:{Recipient}?subject={Uri.EscapeDataString("FreedomToVideo 오류 신고")}&body={Uri.EscapeDataString(body)}");
    }

    private static string DiagnosticPath => Path.Combine(AppPaths.LogDirectory, "last-error-diagnostic.json");

    private static void Store(ErrorDiagnostic diagnostic)
    {
        lock (Sync)
        {
            _latest = diagnostic;
            try { File.WriteAllText(DiagnosticPath, JsonSerializer.Serialize(diagnostic)); }
            catch { /* The diagnostic remains available in memory. */ }
        }
    }

    private static string SafeIdentifier(string? text, int limit) =>
        new((text ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || "._+<>`".Contains(c)).Take(limit).ToArray());
}
