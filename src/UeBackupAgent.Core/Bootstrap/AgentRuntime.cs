using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Editor;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Logging;
using UeBackupAgent.Core.Platform;

namespace UeBackupAgent.Core.Bootstrap;

/// <summary>
/// Composition root shared by the tray application and the CLI: resolves paths, loads settings,
/// builds the log, the engine factory and the <see cref="AgentService"/> with real Windows
/// implementations. Tests build the same graph with fakes instead.
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private AgentRuntime(
        AppPaths paths,
        AgentLog log,
        ConfigStore configStore,
        AgentService agent,
        UnrealEditorDetector editorDetector)
    {
        Paths = paths;
        Log = log;
        ConfigStore = configStore;
        Agent = agent;
        EditorDetector = editorDetector;
    }

    public AppPaths Paths { get; }

    public AgentLog Log { get; }

    public ConfigStore ConfigStore { get; }

    public AgentService Agent { get; }

    public UnrealEditorDetector EditorDetector { get; }

    public AppConfig Config => Agent.Config;

    public string? ConfigError => Agent.ConfigError;

    public static AgentRuntime Create(
        AppPaths? paths = null,
        IClock? clock = null,
        INotifier? notifier = null,
        IAsyncDelay? delay = null,
        IShareProbe? shareProbe = null,
        IProcessQuery? processQuery = null,
        BackupEngineOptions? engineOptions = null)
    {
        var effectivePaths = paths ?? AppPaths.CreateDefault();
        effectivePaths.EnsureDirectories();

        var effectiveClock = clock ?? SystemClock.Instance;
        var log = new AgentLog(effectivePaths.LogRoot, effectiveClock);
        log.PruneExpired();

        var configStore = new ConfigStore(effectivePaths.ConfigPath);
        configStore.TryLoad(out var config, out var configError);

        var effectiveDelay = delay ?? SystemDelay.Instance;
        var probe = shareProbe ?? new WindowsShareProbe();
        var detector = new UnrealEditorDetector(processQuery ?? new WindowsProcessQuery(), log);
        var options = engineOptions ?? BackupEngineOptions.Default;

        var agent = new AgentService(
            config,
            configStore,
            cfg => new BackupEngine(cfg, probe, effectiveClock, effectiveDelay, log, detector, options),
            log,
            effectiveClock,
            notifier ?? NullNotifier.Instance,
            detector,
            effectiveDelay,
            configError);

        return new AgentRuntime(effectivePaths, log, configStore, agent, detector);
    }

    public ValueTask DisposeAsync() => Agent.DisposeAsync();
}
