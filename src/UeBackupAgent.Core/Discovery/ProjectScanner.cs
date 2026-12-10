using System.Security.Cryptography;
using System.Text;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Logging;
using UeBackupAgent.Core.Projects;

namespace UeBackupAgent.Core.Discovery;

/// <summary>
/// A project found by scanning the configured roots. <see cref="Name"/> is the display name and
/// the on-share directory name; it carries a deterministic path-hash suffix when two different
/// projects share the same <c>.uproject</c> file name (R2).
/// </summary>
public sealed record DiscoveredProject(
    string Name,
    string OriginalName,
    string ProjectDirectory,
    string ProjectFile,
    bool HasNameCollision)
{
    public string Consistency { get; init; } = Core.Manifest.BackupConsistency.Normal;
}

/// <summary>
/// Recursively finds <c>*.uproject</c> files under the configured roots, up to
/// <see cref="AppConfig.MaxScanDepth"/>, skipping excluded folders and reparse points.
/// </summary>
public sealed class ProjectScanner
{
    private const int SuffixLength = 8;

    private readonly AppConfig _config;
    private readonly AgentLog? _log;
    private readonly ExclusionSet _exclusions;

    public ProjectScanner(AppConfig config, AgentLog? log = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _log = log;
        _exclusions = new ExclusionSet(config.ExcludedFolders);
    }

    public IReadOnlyList<DiscoveredProject> Scan(CancellationToken cancellationToken = default)
    {
        var found = new List<RawProject>();

        foreach (var root in _config.ProjectRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                if (!string.IsNullOrWhiteSpace(root))
                {
                    _log?.Warn("scan", "Корень проектов недоступен и пропущен.", path: root, result: "skipped");
                }

                continue;
            }

            Collect(root, _config.MaxScanDepth, found, cancellationToken);
        }

        var distinct = found
            .GroupBy(p => p.ProjectFile, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => p.ProjectDirectory, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ProjectDirectory, StringComparer.Ordinal)
            .ToList();

        var byName = distinct
            .GroupBy(p => p.OriginalName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var result = new List<DiscoveredProject>(distinct.Count);
        foreach (var project in distinct)
        {
            var sameName = byName[project.OriginalName];
            var isFirst = ReferenceEquals(sameName[0], project);
            var name = isFirst
                ? project.OriginalName
                : $"{project.OriginalName}_{PathSuffix(project.ProjectDirectory)}";

            if (!isFirst)
            {
                _log?.Warn(
                    "scan",
                    "Обнаружены проекты с одинаковым именем; добавлен суффикс хэша пути.",
                    project: name,
                    path: project.ProjectDirectory,
                    result: "collision");
            }

            result.Add(new DiscoveredProject(name, project.OriginalName, project.ProjectDirectory, project.ProjectFile, !isFirst));
        }

        return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Deterministic short suffix for a project path; stable across runs and machines.</summary>
    public static string PathSuffix(string projectDirectory)
    {
        var normalized = (projectDirectory ?? string.Empty).Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..SuffixLength].ToLowerInvariant();
    }

    private void Collect(string rootDirectory, int maxDepth, List<RawProject> sink, CancellationToken cancellationToken)
    {
        var queue = new Queue<(string Directory, int Depth)>();
        queue.Enqueue((Path.GetFullPath(rootDirectory), 0));

        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (directory, depth) = queue.Dequeue();

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.uproject", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        sink.Add(new RawProject(name, Path.GetFullPath(directory), Path.GetFullPath(file)));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                _log?.Warn("scan", "Каталог недоступен при поиске проектов.", path: directory, result: "skipped");
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                var childName = Path.GetFileName(child);
                if (_exclusions.IsExcluded(childName))
                {
                    continue;
                }

                try
                {
                    var attributes = File.GetAttributes(child);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // A symlink/junction would leave the configured root: never traverse it.
                        _log?.Warn("scan", "Символическая ссылка пропущена при сканировании.", path: child, result: "skipped");
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                queue.Enqueue((child, depth + 1));
            }
        }
    }

    private sealed record RawProject(string OriginalName, string ProjectDirectory, string ProjectFile);
}
