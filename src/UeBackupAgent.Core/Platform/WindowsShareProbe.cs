using System.Diagnostics;

namespace UeBackupAgent.Core.Platform;

/// <summary>
/// Verifies share availability with a trial write and reads free space through <see cref="DriveInfo"/>.
/// A local folder is accepted exactly like a UNC share so the agent can be exercised offline.
/// </summary>
public sealed class WindowsShareProbe : IShareProbe
{
    private const long MinimumReportedFreeBytes = 0;

    public async Task<ShareProbeResult> ProbeAsync(string sharePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sharePath))
        {
            return ShareProbeResult.Failed("Каталог бэкапов не настроен.");
        }

        var root = Path.GetFullPath(sharePath);
        var probeFile = Path.Combine(root, $".ue-backup-probe-{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(root);
            await using (var stream = new FileStream(
                             probeFile,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             1,
                             FileOptions.Asynchronous))
            {
                await stream.WriteAsync(new byte[] { 0x55 }, cancellationToken).ConfigureAwait(false);
            }

            TryDelete(probeFile);
            return ShareProbeResult.Ok(ReadFreeBytes(root));
        }
        catch (OperationCanceledException)
        {
            TryDelete(probeFile);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            TryDelete(probeFile);
            return ShareProbeResult.Failed($"Шара недоступна для записи: {ex.Message}");
        }
    }

    private static long? ReadFreeBytes(string root)
    {
        try
        {
            var info = new DriveInfo(root);
            return info.IsReady ? info.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"probe cleanup failed: {ex.Message}");
        }
    }
}
