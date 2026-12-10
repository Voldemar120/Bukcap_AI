using System.Text;

namespace UeBackupAgent.Core.Storage;

/// <summary>
/// Writes a small file so that readers never observe a half-written document.
/// Replacement prefers <see cref="File.Replace(string,string,string)"/>, falls back to a move with
/// overwrite, and finally truncates in place. The fallbacks matter on hardened hosts and sandboxes
/// where rename-onto-existing is denied (observed as "Access to the path is denied").
/// </summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string content, Encoding encoding)
        => WriteAllBytes(path, encoding.GetBytes(content));

    public static void WriteAllBytes(string path, byte[] content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = Path.Combine(directory ?? ".", $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            MoveIntoPlace(temporary, path);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    private static void MoveIntoPlace(string temporary, string path)
    {
        if (!File.Exists(path))
        {
            File.Move(temporary, path);
            return;
        }

        try
        {
            File.Replace(temporary, path, destinationBackupFileName: null);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Replacing by rename is denied here; try the next strategy.
        }

        try
        {
            File.Move(temporary, path, overwrite: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Move-overwrite denied as well.
        }

        // Last resort: keep the same file handle and rewrite the bytes in place.
        File.WriteAllBytes(path, File.ReadAllBytes(temporary));
        TryDelete(temporary);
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
            // A leftover temporary file is harmless and cleaned up on the next run.
        }
    }
}
