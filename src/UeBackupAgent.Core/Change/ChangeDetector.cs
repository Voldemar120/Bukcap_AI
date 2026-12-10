using UeBackupAgent.Core.Inclusion;
using UeBackupAgent.Core.Manifest;

namespace UeBackupAgent.Core.Change;

/// <summary>Difference between the current project state and the last successful manifest.</summary>
public sealed class ChangeSet
{
    public ChangeSet(IReadOnlyList<string> added, IReadOnlyList<string> removed, IReadOnlyList<string> modified)
    {
        Added = added;
        Removed = removed;
        Modified = modified;
    }

    public IReadOnlyList<string> Added { get; }

    public IReadOnlyList<string> Removed { get; }

    public IReadOnlyList<string> Modified { get; }

    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Modified.Count > 0;

    public string Summary
    {
        get
        {
            if (!HasChanges)
            {
                return "изменений нет";
            }

            return $"добавлено {Added.Count}, удалено {Removed.Count}, изменено {Modified.Count}";
        }
    }
}

/// <summary>
/// Decides whether a project changed since its last successful backup (R3). The comparison uses
/// the file set plus size and last-write time of every included file, not the .uproject date.
/// </summary>
public static class ChangeDetector
{
    public static bool HasChanges(InclusionPlan current, BackupManifest? lastSuccessful)
        => Analyze(current, lastSuccessful).HasChanges;

    public static ChangeSet Analyze(InclusionPlan current, BackupManifest? lastSuccessful)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (lastSuccessful is null)
        {
            return new ChangeSet(
                current.Files.Select(f => f.RelativePath).ToList(),
                Array.Empty<string>(),
                Array.Empty<string>());
        }

        var previous = new Dictionary<string, ManifestFileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in lastSuccessful.Files)
        {
            if (!string.IsNullOrEmpty(entry.Path))
            {
                previous[entry.Path] = entry;
            }
        }

        var added = new List<string>();
        var modified = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in current.Files)
        {
            seen.Add(file.RelativePath);
            if (!previous.TryGetValue(file.RelativePath, out var entry))
            {
                added.Add(file.RelativePath);
                continue;
            }

            if (entry.Size != file.Size || entry.MtimeUtc.UtcTicks != file.LastWriteUtc.UtcTicks)
            {
                modified.Add(file.RelativePath);
            }
        }

        var removed = previous.Keys
            .Where(path => !seen.Contains(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Folder-only changes (for example a new empty Content/ subfolder) are changes too.
        var previousDirectories = new HashSet<string>(
            lastSuccessful.Directories ?? new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        var currentDirectories = new HashSet<string>(current.Directories, StringComparer.OrdinalIgnoreCase);

        added.AddRange(current.Directories
            .Where(directory => !previousDirectories.Contains(directory))
            .Select(directory => directory + "/"));

        removed.AddRange(previousDirectories
            .Where(directory => !currentDirectories.Contains(directory))
            .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase)
            .Select(directory => directory + "/"));

        return new ChangeSet(added, removed, modified);
    }
}
