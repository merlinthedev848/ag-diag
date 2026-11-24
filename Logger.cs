using System;
using System.IO;
using System.Text.Json;

public static class Logger
{
    private static readonly string LogFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgilicoToolkit", "activity_log.jsonl");
    private static readonly object Sync = new();

    static Logger()
    {
        try
        {
            string? dir = Path.GetDirectoryName(LogFile);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        }
        catch
        {
            // Logging must never prevent the application from starting.
        }
    }

    public static void Log(string message) => Log("Info", message);

    public static void Log(string level, string message, string? operation = null, Exception? exception = null)
    {
        try
        {
            var entry = new
            {
                timestampUtc = DateTime.UtcNow,
                level = string.IsNullOrWhiteSpace(level) ? "Info" : level,
                operation,
                message = Redact(message),
                exception = exception == null ? null : new
                {
                    type = exception.GetType().FullName,
                    message = Redact(exception.Message)
                }
            };

            string json = JsonSerializer.Serialize(entry) + Environment.NewLine;
            lock (Sync)
            {
                try
                {
                    var fileInfo = new FileInfo(LogFile);
                    if (fileInfo.Exists && fileInfo.Length > 10 * 1024 * 1024)
                    {
                        string backup = Path.Combine(fileInfo.DirectoryName ?? "", "activity_log.1.jsonl");
                        File.Move(LogFile, backup, true);
                    }
                }
                catch { /* Ignore rotation race errors */ }

                File.AppendAllText(LogFile, json);
            }
        }
        catch
        {
            // Logging is best-effort and must not mask the original operation failure.
        }
    }

    public static void Error(string message, Exception? exception = null, string? operation = null) =>
        Log("Error", message, operation, exception);

    public static void Warning(string message, string? operation = null) =>
        Log("Warning", message, operation);

    internal static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        // Avoid accidentally persisting obvious bearer credentials/secrets.
        string[] secretMarkers = { "ClientToken", "access_token", "refresh_token", "password", "Authorization" };
        string result = value;
        foreach (string marker in secretMarkers)
        {
            int start = 0;
            while ((start = result.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int searchFrom = start + marker.Length;
                int separator = result.IndexOfAny(new[] { '=', ':' }, searchFrom);
                if (separator < 0 || separator - searchFrom > 2)
                {
                    start = searchFrom;
                    continue;
                }

                int valueStart = separator + 1;
                while (valueStart < result.Length && result[valueStart] == ' ')
                {
                    valueStart++;
                }

                // For Authorization headers like "Authorization: Bearer <token>", skip scheme word too
                if (marker.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    int schemeEnd = result.IndexOf(' ', valueStart);
                    if (schemeEnd > valueStart)
                    {
                        string scheme = result.Substring(valueStart, schemeEnd - valueStart);
                        if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                            scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase) ||
                            scheme.Equals("Token", StringComparison.OrdinalIgnoreCase))
                        {
                            valueStart = schemeEnd + 1;
                            while (valueStart < result.Length && result[valueStart] == ' ')
                            {
                                valueStart++;
                            }
                        }
                    }
                }

                int end = result.IndexOfAny(new[] { ' ', ';', ',', '&', '\r', '\n', '"', '\'' }, valueStart);
                if (end < 0) end = result.Length;
                if (end > valueStart)
                {
                    result = result.Remove(valueStart, end - valueStart).Insert(valueStart, "[REDACTED]");
                    start = valueStart + "[REDACTED]".Length;
                }
                else
                {
                    start = valueStart;
                }
            }
        }
        return result;
    }
}
