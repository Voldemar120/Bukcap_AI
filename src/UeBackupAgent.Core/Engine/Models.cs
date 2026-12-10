namespace UeBackupAgent.Core.Engine;

/// <summary>Result category of a backup attempt; maps to the CLI exit codes of R22.</summary>
public enum BackupOutcome
{
    Succeeded,
    Unchanged,
    SkippedEditorRunning,
    Cancelled,
    Failed,
    NotPossible,
}

/// <summary>Outcome plus everything the UI/CLI needs to report it.</summary>
public sealed record BackupResult(BackupOutcome Outcome, string Message, string? VersionName = null, int? Version = null, string? VersionPath = null)
{
    public bool IsSuccess => Outcome is BackupOutcome.Succeeded or BackupOutcome.Unchanged;

    /// <summary>0 — success, 1 — error, 2 — operation impossible (R22).</summary>
    public int ExitCode => Outcome switch
    {
        BackupOutcome.Succeeded or BackupOutcome.Unchanged => 0,
        BackupOutcome.SkippedEditorRunning or BackupOutcome.NotPossible => 2,
        _ => 1,
    };
}

public enum CopyPhase
{
    Idle,
    Preflight,
    Copying,
    Verifying,
    Finalizing,
    Completed,
    Failed,
    Cancelled,
    Paused,
}

/// <summary>Live progress snapshot. Emitted at least once per second while copying (R12).</summary>
public sealed record CopyProgress(
    string Project,
    CopyPhase Phase,
    string? CurrentFile,
    long BytesCopied,
    long TotalBytes,
    int FilesCompleted,
    int FilesTotal,
    DateTimeOffset StartedUtc,
    TimeSpan Elapsed,
    TimeSpan? EstimatedRemaining,
    bool Paused)
{
    public double Percent => TotalBytes <= 0 ? (Phase == CopyPhase.Completed ? 100d : 0d) : Math.Clamp(BytesCopied * 100d / TotalBytes, 0d, 100d);
}

/// <summary>Per-invocation options.</summary>
public sealed record BackupRunOptions
{
    /// <summary>Allow a backup while Unreal Editor has the project open; the version is marked inconsistent.</summary>
    public bool Force { get; init; }

    /// <summary>Manual runs ignore the "stale days" threshold.</summary>
    public bool IsManual { get; init; } = true;

    /// <summary>Apply the stale-days rule before copying (scheduled cycles only).</summary>
    public bool RespectStaleDays { get; init; }

    /// <summary>Existing version directory name to replace atomically.</summary>
    public string? OverwriteVersionDirectory { get; init; }

    /// <summary>Local date used in the version name; defaults to the clock's local date.</summary>
    public DateOnly? OperationDate { get; init; }

    public static BackupRunOptions Manual { get; } = new() { IsManual = true };

    public static BackupRunOptions Scheduled { get; } = new() { IsManual = false, RespectStaleDays = true };
}

/// <summary>Tunable engine behaviour. Defaults match the specification.</summary>
public sealed record BackupEngineOptions
{
    /// <summary>Total copy attempts per file (initial attempt included).</summary>
    public int MaxFileAttempts { get; init; } = 3;

    /// <summary>Delay before retry N (1 s, 5 s, 15 s in the specification).</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = new[]
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
    };

    /// <summary>Required free space = included bytes * factor (10 % headroom, R7).</summary>
    public double FreeSpaceFactor { get; init; } = 1.10;

    /// <summary>Stale <c>.partial-*</c> directories older than this are removed at startup (R29).</summary>
    public int StalePartialHours { get; init; } = 24;

    /// <summary>A lock older than this may be taken over when its process is unavailable (R18).</summary>
    public int LockStaleHours { get; init; } = 2;

    /// <summary>Minimum interval between progress callbacks.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Re-read copied files and compare SHA-256 before finalising (R8/S-05).</summary>
    public bool VerifyChecksums { get; init; } = true;

    public static BackupEngineOptions Default { get; } = new();
}
