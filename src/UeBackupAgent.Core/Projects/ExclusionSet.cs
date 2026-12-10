namespace UeBackupAgent.Core.Projects;

/// <summary>
/// Mandatory exclusions plus the user's additional excludes. The mandatory list is fixed by the
/// specification and cannot be removed through settings.
/// </summary>
public sealed class ExclusionSet
{
    public static readonly IReadOnlyList<string> Mandatory = new[]
    {
        "Saved",
        "Intermediate",
        "Build",
        "Binaries",
        "DerivedDataCache",
        ".git",
    };

    private readonly HashSet<string> _names;

    public ExclusionSet(IEnumerable<string>? additional)
    {
        _names = new HashSet<string>(Mandatory, StringComparer.OrdinalIgnoreCase);
        if (additional is not null)
        {
            foreach (var name in additional)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    _names.Add(name.Trim());
                }
            }
        }
    }

    public IReadOnlyCollection<string> Names => _names;

    public bool IsExcluded(string directoryName)
        => !string.IsNullOrEmpty(directoryName) && _names.Contains(directoryName);

    public bool ContainsPathSegment(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        foreach (var segment in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsExcluded(segment))
            {
                return true;
            }
        }

        return false;
    }
}
