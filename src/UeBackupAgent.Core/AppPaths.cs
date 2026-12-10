namespace UeBackupAgent.Core;

/// <summary>
/// Resolves the on-disk locations used by the agent.
/// By default everything lives inside the application (project) folder — <c>&lt;корень проекта&gt;\data</c>
/// and <c>&lt;корень проекта&gt;\logs</c> — so a local run never depends on profile permissions.
/// <c>%APPDATA%</c>/<c>%PROGRAMDATA%</c> are not used unless an operator points the environment
/// variables there explicitly.
/// </summary>
public sealed class AppPaths
{
    public const string DataRootEnvironmentVariable = "UEBA_DATA_ROOT";
    public const string LogRootEnvironmentVariable = "UEBA_LOG_ROOT";

    public AppPaths(string dataRoot, string logRoot)
    {
        DataRoot = string.IsNullOrWhiteSpace(dataRoot) ? throw new ArgumentException("dataRoot is required", nameof(dataRoot)) : Path.GetFullPath(dataRoot);
        LogRoot = string.IsNullOrWhiteSpace(logRoot) ? throw new ArgumentException("logRoot is required", nameof(logRoot)) : Path.GetFullPath(logRoot);
    }

    public string DataRoot { get; }

    public string LogRoot { get; }

    public string ConfigPath => Path.Combine(DataRoot, "config.json");

    public string SecretsPath => Path.Combine(DataRoot, "secrets.dat");

    public string SessionPath => Path.Combine(DataRoot, "session.dat");

    public string StatePath => Path.Combine(DataRoot, "state.json");

    public static AppPaths CreateDefault()
    {
        var applicationRoot = ResolveApplicationRoot();

        var dataRoot = Environment.GetEnvironmentVariable(DataRootEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            dataRoot = Path.Combine(applicationRoot, "data");
        }

        var logRoot = Environment.GetEnvironmentVariable(LogRootEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(logRoot))
        {
            logRoot = Path.Combine(applicationRoot, "logs");
        }

        return new AppPaths(dataRoot, logRoot);
    }

    /// <summary>
    /// Finds the project root: the folder containing <c>UeBackupAgent.sln</c>, searching upwards from
    /// the running binaries. A published single-file build has no solution above it, so the folder
    /// of the executable is used instead.
    /// </summary>
    public static string ResolveApplicationRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        for (var depth = 0; depth < 6 && directory is not null; depth++, directory = directory.Parent)
        {
            try
            {
                if (File.Exists(Path.Combine(directory.FullName, "UeBackupAgent.sln")))
                {
                    return directory.FullName;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep walking up.
            }
        }

        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Creates both directories and proves they are writable. Throws when this location cannot be
    /// used, so the host can fall back to another candidate instead of failing later.
    /// </summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(LogRoot);
        AssertWritable(DataRoot);
        AssertWritable(LogRoot);
    }

    private static void AssertWritable(string directory)
    {
        var probe = Path.Combine(directory, $".ue-backup-write-{Guid.NewGuid():N}.tmp");

        try
        {
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.WriteByte(0x55);
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort; a leftover probe file is harmless.
            }
        }
    }
}
