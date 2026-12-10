namespace UeBackupAgent.Core.Engine;

/// <summary>
/// Pause/resume/cancel handle for one running operation. Pause is observed at file boundaries,
/// so the file being copied is always completed before the engine stops (R11).
/// </summary>
public sealed class OperationControl : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private volatile bool _paused;

    public bool IsPaused => _paused;

    public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

    public CancellationToken Token => _cancellation.Token;

    public void Pause() => _paused = true;

    public void Resume() => _paused = false;

    public void Cancel()
    {
        try
        {
            if (!_cancellation.IsCancellationRequested)
            {
                _cancellation.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Already disposed: nothing to cancel.
        }
    }

    /// <summary>Blocks while paused. Cancellation (external or via <see cref="Cancel"/>) wins.</summary>
    public async Task WaitIfPausedAsync(IAsyncDelay delay, CancellationToken cancellationToken)
    {
        while (_paused)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _cancellation.Token.ThrowIfCancellationRequested();

            if (delay is null)
            {
                await Task.Yield();
                continue;
            }

            await delay.DelayAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _cancellation.Token.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        _cancellation.Dispose();
    }
}
