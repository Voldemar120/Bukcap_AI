using UeBackupAgent.Core.Manifest;
using UeBackupAgent.Core.Storage;

namespace UeBackupAgent.Core.Versions;

/// <summary>State of one version directory on the share, read from its manifest (S-05).</summary>
public sealed record BackupVersionInfo(
    string DirectoryName,
    string DirectoryPath,
    int Version,
    DateTimeOffset CreatedUtc,
    string Consistency,
    int FileCount,
    long TotalBytes,
    bool IsComplete,
    string? Problem)
{
    public bool IsUnrealEditorRunning => string.Equals(Consistency, BackupConsistency.UnrealEditorRunning, StringComparison.Ordinal);
}

/// <summary>
/// Lists, resolves and numbers version directories. Version status always comes from
/// <c>manifest.json</c>; the directory name is only used when the manifest is missing or broken.
/// </summary>
public sealed class VersionStore
{
    private readonly ShareLayout _layout;

    public VersionStore(ShareLayout layout)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
    }

    public IReadOnlyList<BackupVersionInfo> List(string projectDirectoryName)
    {
        var projectDirectory = _layout.ProjectDirectory(projectDirectoryName);
        if (!Directory.Exists(projectDirectory))
        {
            return Array.Empty<BackupVersionInfo>();
        }

        var versions = new List<BackupVersionInfo>();
        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(projectDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return Array.Empty<BackupVersionInfo>();
        }

        foreach (var directory in directories)
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith(".partial-", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".old-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var manifest = ManifestStore.Read(directory, out var error);
            if (manifest is null)
            {
                var parsed = VersionName.TryParseVersionNumber(name);
                versions.Add(new BackupVersionInfo(
                    name,
                    directory,
                    parsed ?? 0,
                    SafeCreationTime(directory),
                    BackupConsistency.Normal,
                    0,
                    0,
                    IsComplete: false,
                    Problem: error ?? "манифест отсутствует"));
                continue;
            }

            versions.Add(new BackupVersionInfo(
                name,
                directory,
                manifest.Version,
                manifest.CreatedUtc,
                manifest.Consistency,
                manifest.FileCount,
                manifest.TotalBytes,
                IsComplete: true,
                Problem: null));
        }

        return versions
            .OrderByDescending(v => v.Version)
            .ThenByDescending(v => v.DirectoryName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public BackupVersionInfo? Find(string projectDirectoryName, string versionDirectoryName)
        => List(projectDirectoryName)
            .FirstOrDefault(v => string.Equals(v.DirectoryName, versionDirectoryName, StringComparison.OrdinalIgnoreCase));

    public BackupVersionInfo? Latest(string projectDirectoryName)
        => List(projectDirectoryName).FirstOrDefault(v => v.IsComplete);

    /// <summary>Next version number = maximum existing + 1, or 1 when the project has no versions (R13).</summary>
    public int GetNextVersionNumber(string projectDirectoryName)
    {
        var maximum = List(projectDirectoryName)
            .Select(v => v.Version)
            .DefaultIfEmpty(0)
            .Max();

        return maximum + 1;
    }

    public BackupManifest? ReadManifest(BackupVersionInfo version)
        => ManifestStore.Read(version.DirectoryPath);

    private static DateTimeOffset SafeCreationTime(string directory)
    {
        try
        {
            return new DateTimeOffset(Directory.GetCreationTimeUtc(directory), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}
