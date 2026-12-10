using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Cli;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Editor;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Logging;

namespace UeBackupAgent.Tests.TestSupport;

public sealed class TestClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 9, 7, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan delta) => UtcNow += delta;
}

public sealed class TestDelay : IAsyncDelay
{
    public List<TimeSpan> Delays { get; } = new();

    public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        Delays.Add(delay);
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
    }
}

public sealed class FakeShareProbe : IShareProbe
{
    public bool Accessible { get; set; } = true;

    public long? FreeBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    public string? Error { get; set; }

    public int Calls { get; private set; }

    public Task<ShareProbeResult> ProbeAsync(string sharePath, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Accessible
            ? ShareProbeResult.Ok(FreeBytes)
            : ShareProbeResult.Failed(Error ?? "шара недоступна"));
    }
}

public sealed class FakeProcessQuery : IProcessQuery
{
    public List<ProcessSnapshot> Processes { get; } = new();

    public IReadOnlyList<ProcessSnapshot> FindProcesses(IReadOnlyCollection<string> processNames)
        => Processes.ToList();
}

public sealed class RecordingNotifier : INotifier
{
    public List<(string Title, string Message, NotificationKind Kind)> Notifications { get; } = new();

    public void Notify(string title, string message, NotificationKind kind)
        => Notifications.Add((title, message, kind));
}

/// <summary>
/// Isolated environment for one test: temp data/log/share/project folders, fake clock, delay,
/// share probe and process query, plus factories for the engine, the agent and the CLI.
/// </summary>
public sealed class TestEnvironment : IDisposable
{
    public const string DefaultProjectName = "MyGame";

    public TestEnvironment(Action<AppConfig>? configure = null)
    {
        Root = CreateRoot();
        DataRoot = Path.Combine(Root, "data");
        LogRoot = Path.Combine(Root, "logs");
        ShareRoot = Path.Combine(Root, "share");
        ProjectsRoot = Path.Combine(Root, "projects");

        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(LogRoot);
        Directory.CreateDirectory(ShareRoot);
        Directory.CreateDirectory(ProjectsRoot);

        Config = new AppConfig
        {
            ProjectRoots = { ProjectsRoot },
            ShareRoot = ShareRoot,
            IntervalHours = 6,
            StaleDays = 7,
            RetentionDays = 90,
            MaxScanDepth = 3,
            Port = 5089,
        };

        configure?.Invoke(Config);

        Paths = new AppPaths(DataRoot, LogRoot);
        Log = new AgentLog(LogRoot, Clock);
        ConfigStore = new ConfigStore(Paths.ConfigPath);
        Detector = new UnrealEditorDetector(ProcessQuery, Log);
    }

    /// <summary>
    /// Picks the first writable root: an explicit override, the OS temp directory, or a folder next
    /// to the test binaries. Locked-down hosts deny writes to the real user TEMP, so the fallback
    /// keeps the suite runnable without elevated rights.
    /// </summary>
    private static string CreateRoot()
    {
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("UEBA_TEST_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured);
        }

        candidates.Add(Path.Combine(Path.GetTempPath(), "ueba-tests"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "test-work"));

        foreach (var candidate in candidates)
        {
            var root = Path.Combine(candidate, Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                return root;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Try the next candidate.
            }
        }

        throw new InvalidOperationException(
            "Не удалось создать временный каталог для тестов. Задайте UEBA_TEST_ROOT в доступное место.");
    }

    public string Root { get; }

    public string DataRoot { get; }

    public string LogRoot { get; }

    public string ShareRoot { get; }

    public string ProjectsRoot { get; }

    public TestClock Clock { get; } = new();

    public TestDelay Delay { get; } = new();

    public FakeShareProbe Probe { get; } = new();

    public FakeProcessQuery ProcessQuery { get; } = new();

    public RecordingNotifier Notifier { get; } = new();

    public AgentLog Log { get; }

    public AppConfig Config { get; }

    public AppPaths Paths { get; }

    public ConfigStore ConfigStore { get; }

    public UnrealEditorDetector Detector { get; }

    public BackupEngineOptions EngineOptions { get; set; } = new()
    {
        MaxFileAttempts = 3,
        RetryDelays = new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15) },
        VerifyChecksums = true,
    };

    public BackupEngine CreateEngine(BackupEngineOptions? options = null)
        => new(Config, Probe, Clock, Delay, Log, Detector, options ?? EngineOptions);

    public AgentService CreateAgent(AppConfig? config = null)
    {
        var effective = config ?? Config;
        var detector = new UnrealEditorDetector(ProcessQuery, Log);
        var options = EngineOptions;

        return new AgentService(
            effective,
            ConfigStore,
            cfg => new BackupEngine(cfg, Probe, Clock, Delay, Log, detector, options),
            Log,
            Clock,
            Notifier,
            detector,
            Delay);
    }

    public AgentRuntime CreateRuntime()
        => AgentRuntime.Create(Paths, Clock, Notifier, Delay, Probe, ProcessQuery, EngineOptions);

    public CliApplication CreateCli()
        => new(Paths, () => CreateAgent());

    public ProjectBuilder CreateProject(string name = DefaultProjectName, string? parentDirectory = null)
    {
        var builder = new ProjectBuilder(this, name, parentDirectory);
        builder.File("Content/Data/asset.uasset", "asset-" + name);
        builder.File("Config/DefaultEngine.ini", "[/Script/EngineSettings.GameMapsSettings]");
        builder.File("Source/Primary/Module.cpp", "int main() { return 0; }");
        return builder;
    }

    public IReadOnlyList<DiscoveredProject> Scan(ProjectScanner? scanner = null)
        => (scanner ?? new ProjectScanner(Config, Log)).Scan();

    public string VersionsDirectory(string projectName)
        => Path.Combine(ShareRoot, projectName);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Test cleanup is best effort.
        }
    }
}

public sealed class ProjectBuilder
{
    private readonly TestEnvironment _environment;

    public ProjectBuilder(TestEnvironment environment, string name, string? parentDirectory = null)
    {
        _environment = environment;
        Name = name;
        Directory = Path.Combine(parentDirectory ?? environment.ProjectsRoot, name);
        System.IO.Directory.CreateDirectory(Directory);
        File(Path.GetFileName(name) + ".uproject", UprojectContent);
    }

    public string Name { get; }

    public string Directory { get; }

    public string ProjectFile => Path.Combine(Directory, Path.GetFileName(Name) + ".uproject");

    private const string UprojectContent = """
        {
            "FileVersion": 3,
            "EngineAssociation": "5.4",
            "Category": "",
            "Description": ""
        }
        """;

    public ProjectBuilder File(string relativePath, string content, DateTime? lastWriteUtc = null)
    {
        var path = Path.Combine(Directory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            System.IO.Directory.CreateDirectory(directory);
        }

        System.IO.File.WriteAllText(path, content);
        if (lastWriteUtc is not null)
        {
            System.IO.File.SetLastWriteTimeUtc(path, lastWriteUtc.Value);
        }

        return this;
    }

    public ProjectBuilder CreateDirectory(string relativePath)
    {
        System.IO.Directory.CreateDirectory(Path.Combine(Directory, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return this;
    }

    public ProjectBuilder Plugin(string pluginName, string? marketplaceUrl = null, string? container = "Plugins")
    {
        var relative = container is null ? pluginName : $"{container}/{pluginName}";
        var pluginDirectory = Path.Combine(Directory, relative.Replace('/', Path.DirectorySeparatorChar));
        System.IO.Directory.CreateDirectory(pluginDirectory);

        var urlField = marketplaceUrl is null ? string.Empty : $",\n    \"MarketplaceURL\": \"{marketplaceUrl}\"";
        var content = $$"""
            {
                "FileVersion": 3,
                "Version": 1,
                "FriendlyName": "{{pluginName}}",
                "Modules": []{{urlField}}
            }
            """;

        System.IO.File.WriteAllText(Path.Combine(pluginDirectory, pluginName + ".uplugin"), content);
        System.IO.File.WriteAllText(Path.Combine(pluginDirectory, "Source.cpp"), "// " + pluginName);
        return this;
    }

    /// <summary>Creates a plugin nested inside another plugin directory.</summary>
    public ProjectBuilder NestedPlugin(string parentPlugin, string nestedName)
        => Plugin(nestedName, marketplaceUrl: null, container: $"Plugins/{parentPlugin}/Nested");
}
