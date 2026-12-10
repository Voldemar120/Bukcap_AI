using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UeBackupAgent.Core.Logging;

/// <summary>
/// Daily rolling text log. Required fields on every line: time, operation, project, version,
/// duration, result, path. Secrets and session tokens are redacted before the line is written,
/// and redaction also applies to the message text supplied by callers.
/// </summary>
public sealed class AgentLog
{
    public const int DefaultRetentionDays = 30;

    private static readonly Regex SecretValuePattern = new(
        @"(?<key>password|passwd|pwd|token|secret|credential|bearer)\s*[=:]\s*(?<value>[^\s,;""]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BearerHeaderPattern = new(
        @"Bearer\s+[A-Za-z0-9._\-]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const int MaxLineLength = 4000;

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly IClock _clock;
    private readonly int _retentionDays;

    public AgentLog(string directory, IClock clock, int retentionDays = DefaultRetentionDays)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("directory is required", nameof(directory));
        }

        _directory = Path.GetFullPath(directory);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _retentionDays = retentionDays > 0 ? retentionDays : DefaultRetentionDays;
    }

    public string Directory => _directory;

    public void Info(string operation, string message, string? project = null, string? version = null, string? path = null, long? durationMs = null, string result = "ok")
        => Write("INFO", operation, message, project, version, path, durationMs, result);

    public void Warn(string operation, string message, string? project = null, string? version = null, string? path = null, long? durationMs = null, string result = "warning")
        => Write("WARN", operation, message, project, version, path, durationMs, result);

    public void Error(string operation, string message, string? project = null, string? version = null, string? path = null, long? durationMs = null, string result = "error")
        => Write("ERROR", operation, message, project, version, path, durationMs, result);

    public void Write(string level, string operation, string message, string? project, string? version, string? path, long? durationMs, string result)
    {
        var timestamp = _clock.UtcNow;
        var line = Format(timestamp, level, operation, message, project, version, path, durationMs, result);

        try
        {
            lock (_gate)
            {
                System.IO.Directory.CreateDirectory(_directory);
                var file = PathForDate(timestamp.ToLocalTime().DateTime);
                using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.WriteLine(line);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Logging must never take the agent down.
            System.Diagnostics.Debug.WriteLine($"log write failed: {ex.Message}");
        }
    }

    public IReadOnlyList<string> ReadTail(int maxLines = 200)
    {
        if (maxLines <= 0)
        {
            return Array.Empty<string>();
        }

        lock (_gate)
        {
            var files = ListLogFiles().TakeLast(5).ToArray();
            var buffer = new Queue<string>(maxLines);
            foreach (var file in files)
            {
                try
                {
                    foreach (var line in ReadLinesShared(file))
                    {
                        if (buffer.Count == maxLines)
                        {
                            buffer.Dequeue();
                        }

                        buffer.Enqueue(line);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Skip unreadable file and continue with the rest.
                }
            }

            return buffer.ToArray();
        }
    }

    /// <summary>Deletes log files older than the retention window. Returns the removed paths.</summary>
    public IReadOnlyList<string> PruneExpired()
    {
        var removed = new List<string>();
        var threshold = _clock.UtcNow.AddDays(-_retentionDays);

        lock (_gate)
        {
            foreach (var file in ListLogFiles())
            {
                try
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    var datePart = name.StartsWith("ue-backup-agent-", StringComparison.OrdinalIgnoreCase)
                        ? name["ue-backup-agent-".Length..]
                        : null;

                    DateTime parsed;
                    if (datePart is null || !DateTime.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                    {
                        parsed = File.GetLastWriteTimeUtc(file);
                    }

                    if (parsed.ToUniversalTime() < threshold.UtcDateTime)
                    {
                        File.Delete(file);
                        removed.Add(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keep the file; a later cycle retries.
                }
            }
        }

        return removed;
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = BearerHeaderPattern.Replace(text, "Bearer ***");
        redacted = SecretValuePattern.Replace(redacted, m => $"{m.Groups["key"].Value}=***");
        return redacted;
    }

    private string PathForDate(DateTime localDate)
        => Path.Combine(_directory, $"ue-backup-agent-{localDate:yyyy-MM-dd}.log");

    private static string Format(DateTimeOffset timestamp, string level, string operation, string message, string? project, string? version, string? path, long? durationMs, string result)
    {
        var builder = new StringBuilder(256);
        builder.Append(timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        builder.Append(" | level=").Append(level);
        builder.Append(" | op=").Append(Sanitize(operation));
        builder.Append(" | project=").Append(Sanitize(project ?? "-"));
        builder.Append(" | version=").Append(Sanitize(version ?? "-"));
        builder.Append(" | result=").Append(Sanitize(result));
        builder.Append(" | durationMs=").Append(durationMs?.ToString(CultureInfo.InvariantCulture) ?? "-");
        builder.Append(" | path=").Append(Sanitize(path ?? "-"));
        builder.Append(" | message=\"").Append(Sanitize(message).Replace("\"", "'", StringComparison.Ordinal)).Append('"');

        var line = builder.ToString();
        line = Redact(line);
        return line.Length > MaxLineLength ? line[..MaxLineLength] : line;
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var cleaned = value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return cleaned.Length == 0 ? "-" : cleaned;
    }

    private IEnumerable<string> ListLogFiles()
    {
        if (!System.IO.Directory.Exists(_directory))
        {
            return Array.Empty<string>();
        }

        return System.IO.Directory
            .EnumerateFiles(_directory, "ue-backup-agent-*.log", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IEnumerable<string> ReadLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}
