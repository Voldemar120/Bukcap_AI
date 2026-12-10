using System.Text;
using System.Text.Json;

namespace UeBackupAgent.Core.Manifest;

/// <summary>Values of the manifest <c>consistency</c> field (S-05, R8, R19).</summary>
public static class BackupConsistency
{
    public const string Normal = "normal";
    public const string UnrealEditorRunning = "unreal-editor-running";

    public static bool IsKnown(string? value)
        => string.Equals(value, Normal, StringComparison.Ordinal) || string.Equals(value, UnrealEditorRunning, StringComparison.Ordinal);
}

/// <summary>One copied file as recorded in the version manifest.</summary>
public sealed class ManifestFileEntry
{
    /// <summary>Path relative to the project root, separated with '/'.</summary>
    public string Path { get; set; } = string.Empty;

    public long Size { get; set; }

    public DateTimeOffset MtimeUtc { get; set; }

    public string Sha256 { get; set; } = string.Empty;
}

/// <summary>
/// Version metadata written as <c>manifest.json</c> inside every finished version.
/// The manifest is the source of truth for version status (never the directory name).
/// </summary>
public sealed class BackupManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public int Version { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public string SourcePath { get; set; } = string.Empty;

    public string ProjectName { get; set; } = string.Empty;

    public string Consistency { get; set; } = BackupConsistency.Normal;

    public int FileCount { get; set; }

    public long TotalBytes { get; set; }

    public List<ManifestFileEntry> Files { get; set; } = new();

    /// <summary>
    /// Included directory tree (relative paths). Recorded so empty directories survive a backup and
    /// a change in folder structure is detected like a file change.
    /// </summary>
    public List<string> Directories { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUnrealEditorRunning => string.Equals(Consistency, BackupConsistency.UnrealEditorRunning, StringComparison.Ordinal);
}

/// <summary>Reads and writes <c>manifest.json</c> with an atomic replace.</summary>
public sealed class ManifestStore
{
    public const string FileName = "manifest.json";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string PathFor(string versionDirectory) => System.IO.Path.Combine(versionDirectory, FileName);

    public static BackupManifest? Read(string versionDirectory)
        => Read(versionDirectory, out _);

    public static BackupManifest? Read(string versionDirectory, out string? error)
    {
        error = null;
        var path = PathFor(versionDirectory);
        if (!File.Exists(path))
        {
            error = "manifest.json отсутствует";
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var manifest = JsonSerializer.Deserialize<BackupManifest>(stream, SerializerOptions);
            if (manifest is null)
            {
                error = "manifest.json пуст";
                return null;
            }

            if (manifest.SchemaVersion != BackupManifest.CurrentSchemaVersion)
            {
                error = $"неподдерживаемая версия схемы манифеста: {manifest.SchemaVersion}";
                return null;
            }

            if (manifest.Version <= 0)
            {
                error = "некорректный номер версии в манифесте";
                return null;
            }

            if (!BackupConsistency.IsKnown(manifest.Consistency))
            {
                error = $"неизвестное значение consistency: {manifest.Consistency}";
                return null;
            }

            manifest.Files ??= new List<ManifestFileEntry>();
            manifest.Directories ??= new List<string>();
            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = $"manifest.json не читается: {ex.Message}";
            return null;
        }
    }

    public static void Write(string versionDirectory, BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.SchemaVersion = BackupManifest.CurrentSchemaVersion;
        manifest.FileCount = manifest.Files.Count;
        manifest.TotalBytes = manifest.Files.Sum(f => f.Size);

        var json = JsonSerializer.Serialize(manifest, SerializerOptions);
        Storage.AtomicFile.WriteAllText(PathFor(versionDirectory), json, new UTF8Encoding(false));
    }
}
