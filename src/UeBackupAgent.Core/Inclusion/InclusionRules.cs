using System.Text.Json;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Projects;

namespace UeBackupAgent.Core.Inclusion;

/// <summary>A file scheduled for copy, with the metadata the manifest needs.</summary>
public sealed record IncludedFile(string RelativePath, string FullPath, long Size, DateTimeOffset LastWriteUtc);

/// <summary>The immutable result of applying the inclusion rules to one project.</summary>
public sealed class InclusionPlan
{
    public InclusionPlan(IReadOnlyList<IncludedFile> files, IReadOnlyList<string> directories, IReadOnlyList<string> warnings)
    {
        Files = files;
        Directories = directories;
        Warnings = warnings;
        TotalBytes = files.Sum(f => f.Size);
    }

    public IReadOnlyList<IncludedFile> Files { get; }

    /// <summary>
    /// Included directory tree (relative paths). Empty directories are preserved so a restored
    /// project keeps its shape (for example a fresh project with an empty <c>Content/</c>).
    /// </summary>
    public IReadOnlyList<string> Directories { get; }

    public IReadOnlyList<string> Warnings { get; }

    public long TotalBytes { get; }
}

/// <summary>
/// Decides what belongs to a backup (R6): the project's <c>.uproject</c>, <c>.uprojectdirs</c>,
/// <c>Content/</c>, <c>Config/</c>, <c>Source/</c> and only the project's own plugins from
/// <c>Plugins/</c>. Engine caches, build output, VCS data and marketplace plugins are excluded.
/// </summary>
public sealed class InclusionRules
{
    private static readonly string[] ContentDirectories = { "Content", "Config", "Source" };

    private readonly AppConfig _config;
    private readonly ExclusionSet _exclusions;
    private readonly HashSet<string> _excludedPlugins;

    public InclusionRules(AppConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _exclusions = new ExclusionSet(config.ExcludedFolders);
        _excludedPlugins = new HashSet<string>(
            config.ExcludedPlugins.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    public InclusionPlan BuildPlan(DiscoveredProject project, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var warnings = new List<string>();
        var files = new Dictionary<string, IncludedFile>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddFile(project.ProjectFile, project.ProjectDirectory, files);

        var uprojectDirs = Path.Combine(project.ProjectDirectory, ".uprojectdirs");
        if (File.Exists(uprojectDirs) && !_exclusions.ContainsPathSegment(".uprojectdirs"))
        {
            AddFile(uprojectDirs, project.ProjectDirectory, files);
        }

        foreach (var directoryName in ContentDirectories)
        {
            var directory = Path.Combine(project.ProjectDirectory, directoryName);
            if (Directory.Exists(directory))
            {
                AddDirectory(directory, project.ProjectDirectory, files, directories, warnings, cancellationToken);
            }
        }

        AddOwnPlugins(project, files, directories, warnings, cancellationToken);

        var ordered = files.Values
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.RelativePath, StringComparer.Ordinal)
            .ToList();

        var orderedDirectories = directories
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d, StringComparer.Ordinal)
            .ToList();

        return new InclusionPlan(ordered, orderedDirectories, warnings);
    }

    /// <summary>True when the plugin is the project's own (no marketplace marker) and not excluded.</summary>
    public bool IsOwnPlugin(string upluginPath)
    {
        var directory = Path.GetDirectoryName(upluginPath);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        if (_excludedPlugins.Contains(Path.GetFileName(directory)))
        {
            return false;
        }

        try
        {
            var text = File.ReadAllText(upluginPath);
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "MarketplaceURL", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // A marketplace plugin carries a non-empty MarketplaceURL; an empty value is local.
                return property.Value.ValueKind == JsonValueKind.Null
                    || string.IsNullOrWhiteSpace(property.Value.ToString());
            }

            return true;
        }
        catch (JsonException)
        {
            // Unparseable .uplugin: never copy something that mentions a marketplace URL.
            try
            {
                var text = File.ReadAllText(upluginPath);
                return text.IndexOf("MarketplaceURL", StringComparison.OrdinalIgnoreCase) < 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void AddOwnPlugins(
        DiscoveredProject project,
        Dictionary<string, IncludedFile> files,
        HashSet<string> directories,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var pluginsRoot = Path.Combine(project.ProjectDirectory, "Plugins");
        if (!Directory.Exists(pluginsRoot))
        {
            return;
        }

        var pluginDirectories = new List<string>();
        foreach (var uplugin in EnumerateFilesSafe(pluginsRoot, "*.uplugin", warnings, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pluginDirectory = Path.GetDirectoryName(uplugin);
            if (string.IsNullOrEmpty(pluginDirectory) ||
                string.Equals(Path.GetFullPath(pluginDirectory), Path.GetFullPath(pluginsRoot), StringComparison.OrdinalIgnoreCase))
            {
                // A .uplugin directly in Plugins/ is not a plugin directory: skip it.
                continue;
            }

            if (!IsOwnPlugin(uplugin))
            {
                continue;
            }

            pluginDirectories.Add(pluginDirectory);
        }

        // A nested plugin inside an included one is already covered; drop it.
        var ordered = pluginDirectories
            .Select(Path.GetFullPath)
            .OrderBy(p => p.Length)
            .ToList();

        var includedRoots = new List<string>();
        foreach (var directory in ordered)
        {
            if (includedRoots.Any(root => IsUnder(directory, root)))
            {
                continue;
            }

            includedRoots.Add(directory);
            AddDirectory(directory, project.ProjectDirectory, files, directories, warnings, cancellationToken);
        }
    }

    private void AddDirectory(
        string directory,
        string projectDirectory,
        Dictionary<string, IncludedFile> files,
        HashSet<string> directories,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(directory);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();

            var relativeDirectory = Path.GetRelativePath(projectDirectory, current).Replace('\\', '/');
            if (!relativeDirectory.StartsWith("..", StringComparison.Ordinal) && relativeDirectory != ".")
            {
                directories.Add(relativeDirectory);
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current))
                {
                    var name = Path.GetFileName(child);
                    if (_exclusions.IsExcluded(name) || IsReparsePoint(child))
                    {
                        continue;
                    }

                    stack.Push(child);
                }

                foreach (var file in Directory.EnumerateFiles(current))
                {
                    AddFile(file, projectDirectory, files);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                warnings.Add($"Каталог недоступен и исключён из бэкапа: {current}");
            }
        }
    }

    private static void AddFile(string fullPath, string projectDirectory, Dictionary<string, IncludedFile> files)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var relative = Path.GetRelativePath(projectDirectory, fullPath).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return;
        }

        var entry = new IncludedFile(relative, fullPath, info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
        files[relative] = entry;
    }

    private static IEnumerable<string> EnumerateFilesSafe(string directory, string pattern, List<string> warnings, CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(directory);

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = stack.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(current, pattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                warnings.Add($"Каталог недоступен при поиске плагинов: {current}");
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            string[] children;
            try
            {
                children = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (IsReparsePoint(child))
                {
                    continue;
                }

                stack.Push(child);
            }
        }
    }

    private static bool IsReparsePoint(string directory)
    {
        try
        {
            return (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsUnder(string candidate, string root)
    {
        var parent = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var child = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
