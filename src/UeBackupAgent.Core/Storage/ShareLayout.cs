using System.Text;

namespace UeBackupAgent.Core.Storage;

/// <summary>
/// Owns the on-share directory layout: <c>&lt;share&gt;\&lt;ProjectName&gt;\&lt;version&gt;</c>.
/// Every write target is produced here, and <see cref="EnsureInsideProject"/> is the single
/// containment check used by the engine before it touches the share (S-02).
/// </summary>
public sealed class ShareLayout
{
    public const int MaxProjectDirectoryLength = 100;

    private static readonly char[] InvalidNameChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    public ShareLayout(string shareRoot)
    {
        if (string.IsNullOrWhiteSpace(shareRoot))
        {
            throw new ArgumentException("shareRoot is required", nameof(shareRoot));
        }

        ShareRoot = Path.GetFullPath(shareRoot);
    }

    public string ShareRoot { get; }

    public string ProjectDirectory(string projectDirectoryName)
        => Path.Combine(ShareRoot, SanitizeDirectoryName(projectDirectoryName));

    public string VersionDirectory(string projectDirectoryName, string versionDirectoryName)
        => Path.Combine(ProjectDirectory(projectDirectoryName), SanitizeDirectoryName(versionDirectoryName));

    public string PartialDirectory(string projectDirectoryName, string token)
        => Path.Combine(ProjectDirectory(projectDirectoryName), $".partial-{token}");

    public string OldDirectory(string projectDirectoryName, string versionDirectoryName, string token)
        => Path.Combine(ProjectDirectory(projectDirectoryName), $"{SanitizeDirectoryName(versionDirectoryName)}.old-{token}");

    /// <summary>
    /// Makes a user/display string safe as a single Windows directory name. Control characters,
    /// reserved characters and trailing dots/spaces are removed; the result is never empty and
    /// never resolves to a parent directory.
    /// </summary>
    public static string SanitizeDirectoryName(string name, int maxLength = MaxProjectDirectoryLength)
    {
        var source = (name ?? string.Empty).Trim();
        var builder = new StringBuilder(source.Length);

        foreach (var ch in source)
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidNameChars, ch) >= 0)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var sanitized = builder.ToString().Trim().TrimEnd('.', ' ');
        if (sanitized.Length == 0 || sanitized is "." or "..")
        {
            sanitized = "project";
        }

        var limit = Math.Max(1, maxLength);
        return sanitized.Length > limit ? sanitized[..limit].TrimEnd('.', ' ') : sanitized;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is the project directory itself or lives below it.
    /// Comparison is ordinal-ignore-case and normalises both sides first.
    /// </summary>
    public static bool IsSameOrInside(string projectDirectory, string candidate)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string parent;
        string child;
        try
        {
            parent = TrimEnd(LongPath.Strip(Path.GetFullPath(projectDirectory)));
            child = TrimEnd(LongPath.Strip(Path.GetFullPath(candidate)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (string.Equals(parent, child, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || child.StartsWith(parent + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Throws when a path escapes the project directory on the share (S-02/S-04).</summary>
    public static string EnsureInsideProject(string projectDirectory, string candidate)
    {
        if (!IsSameOrInside(projectDirectory, candidate))
        {
            throw new ShareContainmentException(projectDirectory, candidate);
        }

        return candidate;
    }

    private static string TrimEnd(string value)
        => value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

/// <summary>Raised when an operation would write outside <c>&lt;share&gt;\&lt;ProjectName&gt;\</c>.</summary>
public sealed class ShareContainmentException : Exception
{
    public ShareContainmentException(string projectDirectory, string candidate)
        : base($"Запись вне каталога проекта запрещена: {candidate}")
    {
        ProjectDirectory = projectDirectory;
        Candidate = candidate;
    }

    public string ProjectDirectory { get; }

    public string Candidate { get; }
}
