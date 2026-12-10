namespace UeBackupAgent.Core.Storage;

/// <summary>
/// Long-path helpers. Windows limits most APIs to 260 characters unless the path carries the
/// <c>\\?\</c> prefix (or the machine enables long paths for the process). Every file-system
/// operation on user data goes through <see cref="Ensure"/> so Unreal project trees that exceed
/// MAX_PATH still copy and verify correctly.
/// </summary>
public static class LongPath
{
    /// <summary>Paths at or above this length are prefixed, staying clear of MAX_PATH overhead.</summary>
    public const int PrefixThreshold = 240;

    private const string UncPrefix = @"\\?\UNC\";
    private const string Prefix = @"\\?\";

    public static string Ensure(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (path.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return path;
        }

        if (path.Length < PrefixThreshold)
        {
            return path;
        }

        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return UncPrefix + path[2..];
        }

        // The prefix disables normalisation, so normalise here and use backslashes.
        var normalized = Path.GetFullPath(path).Replace('/', '\\');
        return normalized.StartsWith(Prefix, StringComparison.Ordinal)
            ? normalized
            : Prefix + normalized;
    }

    public static string Strip(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (path.StartsWith(UncPrefix, StringComparison.Ordinal))
        {
            return @"\\" + path[UncPrefix.Length..];
        }

        return path.StartsWith(Prefix, StringComparison.Ordinal) ? path[Prefix.Length..] : path;
    }
}
