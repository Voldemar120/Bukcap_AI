namespace UeBackupAgent.Core;

/// <summary>Abstracts the wall clock so scheduling, staleness and retention rules are testable.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Abstracts retry/poll waits so tests never sleep for real seconds.</summary>
public interface IAsyncDelay
{
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public sealed class SystemDelay : IAsyncDelay
{
    public static readonly SystemDelay Instance = new();

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        => delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);
}

public sealed record ShareProbeResult(bool Accessible, long? FreeBytes, string? Error)
{
    public static ShareProbeResult Ok(long? freeBytes) => new(true, freeBytes, null);

    public static ShareProbeResult Failed(string error) => new(false, null, error);
}

/// <summary>Checks that the share is writable now and reports its free space.</summary>
public interface IShareProbe
{
    Task<ShareProbeResult> ProbeAsync(string sharePath, CancellationToken cancellationToken);
}

public sealed record ProcessSnapshot(int ProcessId, string Name, string? CommandLine);

/// <summary>Enumerates running processes with their command lines (used to detect Unreal Editor).</summary>
public interface IProcessQuery
{
    IReadOnlyList<ProcessSnapshot> FindProcesses(IReadOnlyCollection<string> processNames);
}

public enum NotificationKind
{
    Info,
    Warning,
    Error,
}

/// <summary>Surfaces desktop notifications; the tray implementation is provided by the host.</summary>
public interface INotifier
{
    void Notify(string title, string message, NotificationKind kind);
}

public sealed class NullNotifier : INotifier
{
    public static readonly NullNotifier Instance = new();

    public void Notify(string title, string message, NotificationKind kind)
    {
    }
}
