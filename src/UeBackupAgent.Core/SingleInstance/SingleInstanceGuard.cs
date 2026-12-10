namespace UeBackupAgent.Core.SingleInstance;

/// <summary>
/// Named mutex scoped to the current user session (R17). The second instance fails to acquire it
/// and instead asks the first instance to show its interface.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string MutexNamePrefix = @"Local\UeBackupAgent_";

    private readonly Mutex _mutex;
    private bool _disposed;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static string BuildName(string? userName = null)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? Environment.UserName : userName;
        var sanitized = new string(user.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        return MutexNamePrefix + sanitized + "_v1";
    }

    /// <summary>
    /// Tries to become the only instance. <paramref name="alreadyRunning"/> is true when another
    /// instance owns the mutex.
    /// </summary>
    public static SingleInstanceGuard TryAcquire(out bool alreadyRunning, string? userName = null)
    {
        var name = BuildName(userName);
        var mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        alreadyRunning = !createdNew;

        if (!createdNew)
        {
            mutex.Dispose();
            return null!;
        }

        return new SingleInstanceGuard(mutex);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not owned (already released).
        }
        finally
        {
            _mutex.Dispose();
        }
    }
}
