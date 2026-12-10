using System.Diagnostics;
using System.Text.Json;
using UeBackupAgent.Core.Logging;

namespace UeBackupAgent.Core.Locks;

public sealed record ProjectLockInfo(int ProcessId, string MachineName, DateTimeOffset CreatedUtc);

/// <summary>Result of trying to take the project lock.</summary>
public sealed record LockAcquisition(bool Acquired, ProjectLock? Lock, string Message, bool StaleTakenOver)
{
    public static LockAcquisition Busy(string message) => new(false, null, message, false);
}

/// <summary>
/// Cross-process lock for one project directory on the share (R18). The lock file stores PID,
/// machine name and creation time. A lock older than the stale window can be taken over only when
/// its process is unavailable (different machine, or the PID is gone).
/// </summary>
public sealed class ProjectLock : IDisposable
{
    public const string FileName = ".lock";

    private readonly string _path;
    private readonly ProjectLockInfo _owner;
    private bool _released;

    private ProjectLock(string path, ProjectLockInfo owner)
    {
        _path = path;
        _owner = owner;
    }

    public static LockAcquisition Acquire(
        string projectDirectory,
        IClock clock,
        AgentLog log,
        int staleHours,
        string? machineName = null,
        int? processId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(log);

        var effectiveMachine = machineName ?? Environment.MachineName;
        var effectivePid = processId ?? Environment.ProcessId;
        var path = Path.Combine(projectDirectory, FileName);

        Directory.CreateDirectory(projectDirectory);

        var owner = new ProjectLockInfo(effectivePid, effectiveMachine, clock.UtcNow);
        if (TryWriteNew(path, owner))
        {
            log.Info("lock.acquire", "Блокировка проекта установлена.", path: path);
            return new LockAcquisition(true, new ProjectLock(path, owner), "Блокировка установлена.", false);
        }

        var existing = ReadInfo(path, out var fallbackTime);
        var age = existing is null
            ? clock.UtcNow - fallbackTime
            : clock.UtcNow - existing.CreatedUtc;

        if (age < TimeSpan.FromHours(Math.Max(0, staleHours)))
        {
            return LockAcquisition.Busy($"Проект уже обрабатывается: {Describe(existing)}");
        }

        if (existing is not null && IsProcessAvailable(existing))
        {
            return LockAcquisition.Busy($"Проект уже обрабатывается: {Describe(existing)}");
        }

        log.Warn(
            "lock.stale",
            "Устаревшая блокировка снята.",
            path: path,
            result: "stale-lock-broken");

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LockAcquisition.Busy($"Не удалось снять устаревшую блокировку: {ex.Message}");
        }

        if (TryWriteNew(path, owner))
        {
            return new LockAcquisition(true, new ProjectLock(path, owner), "Устаревшая блокировка заменена.", true);
        }

        return LockAcquisition.Busy("Блокировку проекта захватил другой процесс.");
    }

    /// <summary>Reads the current lock without taking it (used for status display).</summary>
    public static ProjectLockInfo? ReadInfo(string projectDirectory)
        => ReadInfo(Path.Combine(projectDirectory, FileName), out _);

    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        try
        {
            var current = ReadInfo(_path, out _);
            if (current is null ||
                (current.ProcessId == _owner.ProcessId &&
                 string.Equals(current.MachineName, _owner.MachineName, StringComparison.OrdinalIgnoreCase)))
            {
                if (File.Exists(_path))
                {
                    File.Delete(_path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The stale-lock rule will recover this lock later.
        }
    }

    private static bool TryWriteNew(string path, ProjectLockInfo owner)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream);
            writer.Write(JsonSerializer.Serialize(owner, LockJson.Options));
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static ProjectLockInfo? ReadInfo(string path, out DateTimeOffset fallbackTime)
    {
        fallbackTime = DateTimeOffset.MinValue;

        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            fallbackTime = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var info = JsonSerializer.Deserialize<ProjectLockInfo>(stream, LockJson.Options);
            return info is null || info.ProcessId <= 0 || string.IsNullOrWhiteSpace(info.MachineName) ? null : info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsProcessAvailable(ProjectLockInfo info)
    {
        if (!string.Equals(info.MachineName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            // Cannot verify a process on another machine: treat it as unavailable once stale.
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(info.ProcessId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Access denied means the PID exists but is not inspectable: keep the lock.
            return true;
        }
    }

    private static string Describe(ProjectLockInfo? info)
        => info is null
            ? "блокировка не читается"
            : $"pid {info.ProcessId}, {info.MachineName}, {info.CreatedUtc:u}";

    private static class LockJson
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    }
}
