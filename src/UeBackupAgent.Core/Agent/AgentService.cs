using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Editor;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Inclusion;
using UeBackupAgent.Core.Logging;
using UeBackupAgent.Core.Storage;
using UeBackupAgent.Core.Versions;

namespace UeBackupAgent.Core.Agent;

public enum AgentState
{
    Idle,
    Scanning,
    Copying,
    Error,
}

/// <summary>One row of the project list shown by the UI and by <c>backup list</c>.</summary>
public sealed class ProjectView
{
    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public DateTimeOffset? LastModifiedUtc { get; set; }

    public string? LastBackupVersion { get; set; }

    public DateTimeOffset? LastBackupUtc { get; set; }

    public int VersionCount { get; set; }

    public bool NeedsBackup { get; set; }

    public bool HasNameCollision { get; set; }

    public bool EditorRunning { get; set; }

    public string Status { get; set; } = string.Empty;

    public string? Message { get; set; }
}

/// <summary>Snapshot of the agent state for the UI poller.</summary>
public sealed class AgentStatusView
{
    public AgentState State { get; set; }

    public string? CurrentProject { get; set; }

    public CopyProgress? Progress { get; set; }

    public bool Paused { get; set; }

    public DateTimeOffset? NextCycleUtc { get; set; }

    public string? LastError { get; set; }

    public string? ConfigError { get; set; }

    public int Port { get; set; }

    public int ProjectCount { get; set; }
}

/// <summary>
/// Orchestrates scanning, scheduled cycles, manual backups, pause/resume/cancel and status for the
/// UI and CLI. Only one backup operation runs at a time; a second request is rejected instead of
/// interleaving writes on the share.
/// </summary>
public sealed class AgentService : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly ConfigStore _configStore;
    private readonly Func<AppConfig, BackupEngine> _engineFactory;
    private readonly AgentLog _log;
    private readonly IClock _clock;
    private readonly INotifier _notifier;
    private readonly UnrealEditorDetector _editorDetector;
    private readonly IAsyncDelay _delay;

    private AppConfig _config;
    private BackupEngine _engine;
    private ProjectScanner _scanner;
    private InclusionRules _inclusions;
    private List<DiscoveredProject> _discovered = new();
    private List<ProjectView> _projects = new();

    private OperationControl? _control;
    private CopyProgress? _progress;
    private string? _currentProject;
    private string? _lastError;
    private AgentState _state = AgentState.Idle;
    private DateTimeOffset? _nextCycleUtc;
    private DateTimeOffset _lastUiActivityUtc = DateTimeOffset.MinValue;

    private CancellationTokenSource? _schedulerCts;
    private Task? _schedulerTask;
    private bool _disposed;

    public AgentService(
        AppConfig config,
        ConfigStore configStore,
        Func<AppConfig, BackupEngine> engineFactory,
        AgentLog log,
        IClock clock,
        INotifier notifier,
        UnrealEditorDetector editorDetector,
        IAsyncDelay delay,
        string? configError = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _engineFactory = engineFactory ?? throw new ArgumentNullException(nameof(engineFactory));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _editorDetector = editorDetector ?? throw new ArgumentNullException(nameof(editorDetector));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        ConfigError = configError;

        _engine = _engineFactory(_config);
        _scanner = new ProjectScanner(_config, _log);
        _inclusions = new InclusionRules(_config);
    }

    public AppConfig Config => _config;

    public string? ConfigError { get; private set; }

    public IReadOnlyList<ProjectView> Projects
    {
        get
        {
            lock (_gate)
            {
                return _projects.ToList();
            }
        }
    }

    public bool Paused => _control?.IsPaused ?? false;

    public bool IsBusy => _state == AgentState.Copying;

    /// <summary>Records that a human is looking at the UI, which suppresses tray notifications.</summary>
    public void MarkUiActivity() => _lastUiActivityUtc = _clock.UtcNow;

    public async Task<IReadOnlyList<ProjectView>> RefreshAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_state == AgentState.Copying)
            {
                return _projects.ToList();
            }

            _state = AgentState.Scanning;
        }

        try
        {
            var discovered = _scanner.Scan(cancellationToken);
            var views = new List<ProjectView>(discovered.Count);
            ShareLayout? layout = TryCreateLayout();

            foreach (var project in discovered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                views.Add(Describe(project, layout));
            }

            lock (_gate)
            {
                _discovered = discovered.ToList();
                _projects = views;
            }

            return views;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("scan", $"Ошибка сканирования: {ex.Message}", result: "error");
            lock (_gate)
            {
                _lastError = ex.Message;
                _state = AgentState.Error;
            }

            return Projects;
        }
        finally
        {
            lock (_gate)
            {
                if (_state == AgentState.Scanning)
                {
                    _state = AgentState.Idle;
                }
            }
        }
    }

    /// <summary>Manual backup of one project (button / <c>backup create</c>).</summary>
    public async Task<BackupResult> BackupAsync(
        string projectName,
        bool force = false,
        string? overwriteVersionDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var project = FindProject(projectName);
        if (project is null)
        {
            return new BackupResult(BackupOutcome.NotPossible, $"Проект не найден: {projectName}");
        }

        if (!await _operationLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new BackupResult(BackupOutcome.NotPossible, "Уже выполняется другая операция.");
        }

        try
        {
            return await RunOneAsync(project, new BackupRunOptions
            {
                Force = force,
                IsManual = true,
                OverwriteVersionDirectory = overwriteVersionDirectory,
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <summary>Manual backup of every discovered project (tray menu).</summary>
    public async Task<IReadOnlyList<BackupResult>> BackupAllAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        var projects = await RefreshAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<BackupResult>();

        foreach (var view in projects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await BackupAsync(view.Name, force, null, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>
    /// Scheduled cycle (R4): a backup is created only when the project changed and its last
    /// successful backup is older than <see cref="AppConfig.StaleDays"/>.
    /// </summary>
    public async Task<IReadOnlyList<BackupResult>> RunCycleAsync(CancellationToken cancellationToken = default)
    {
        List<DiscoveredProject> discovered;
        lock (_gate)
        {
            discovered = _discovered.ToList();
        }

        if (discovered.Count == 0)
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                discovered = _discovered.ToList();
            }
        }

        var results = new List<BackupResult>();
        foreach (var project in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!await _operationLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                results.Add(new BackupResult(BackupOutcome.NotPossible, "Уже выполняется другая операция."));
                continue;
            }

            try
            {
                results.Add(await RunOneAsync(project, BackupRunOptions.Scheduled, cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                _operationLock.Release();
            }
        }

        _nextCycleUtc = _clock.UtcNow.AddHours(Math.Max(1, _config.IntervalHours));
        return results;
    }

    public void StartScheduler()
    {
        lock (_gate)
        {
            if (_schedulerTask is not null || _disposed)
            {
                return;
            }

            _schedulerCts = new CancellationTokenSource();
            var token = _schedulerCts.Token;
            _schedulerTask = Task.Run(() => SchedulerLoopAsync(token), CancellationToken.None);
        }
    }

    public async Task StopSchedulerAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            cts = _schedulerCts;
            task = _schedulerTask;
            _schedulerCts = null;
            _schedulerTask = null;
        }

        if (cts is null || task is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            cts.Dispose();
        }
    }

    public void Pause()
    {
        _control?.Pause();
        _log.Info("control.pause", "Копирование приостановлено пользователем.", project: _currentProject, result: "paused");
    }

    public void Resume()
    {
        _control?.Resume();
        _log.Info("control.resume", "Копирование продолжено пользователем.", project: _currentProject, result: "resumed");
    }

    public void Cancel()
    {
        _control?.Cancel();
        _log.Warn("control.cancel", "Запрошена отмена операции.", project: _currentProject, result: "cancelling");
    }

    public AgentStatusView GetStatus()
    {
        lock (_gate)
        {
            return new AgentStatusView
            {
                State = _state,
                CurrentProject = _currentProject,
                Progress = _progress,
                Paused = Paused,
                NextCycleUtc = _nextCycleUtc,
                LastError = _lastError,
                ConfigError = ConfigError,
                Port = _config.Port,
                ProjectCount = _projects.Count,
            };
        }
    }

    public IReadOnlyList<BackupVersionInfo> ListVersions(string projectName)
    {
        var layout = TryCreateLayout();
        if (layout is null)
        {
            return Array.Empty<BackupVersionInfo>();
        }

        var store = new VersionStore(layout);
        return store.List(ShareLayout.SanitizeDirectoryName(projectName));
    }

    public async Task<VerifyResult> VerifyAsync(string projectName, string versionDirectoryName, CancellationToken cancellationToken = default)
    {
        var project = FindProject(projectName);
        if (project is null)
        {
            return new VerifyResult(false, new[] { $"Проект не найден: {projectName}" }, null);
        }

        return await _engine.VerifyAsync(project.Name, versionDirectoryName, null, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<string> ReadLogTail(int lines) => _log.ReadTail(lines);

    public async Task<AppConfig> UpdateConfigAsync(AppConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        _configStore.Save(config);

        lock (_gate)
        {
            _config = config;
            _engine = _engineFactory(config);
            _scanner = new ProjectScanner(config, _log);
            _inclusions = new InclusionRules(config);
            ConfigError = null;
        }

        _log.Info("config.update", "Настройки сохранены.", result: "success");
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return config;
    }

    public void ReloadConfig(AppConfig config, string? configError = null)
    {
        lock (_gate)
        {
            _config = config;
            _engine = _engineFactory(config);
            _scanner = new ProjectScanner(config, _log);
            _inclusions = new InclusionRules(config);
            ConfigError = configError;
        }
    }

    public void ClearConfigError()
    {
        lock (_gate)
        {
            ConfigError = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopSchedulerAsync().ConfigureAwait(false);
        _control?.Dispose();
        _operationLock.Dispose();
    }

    private async Task<BackupResult> RunOneAsync(DiscoveredProject project, BackupRunOptions options, CancellationToken cancellationToken)
    {
        using var control = new OperationControl();
        BackupResult result;

        lock (_gate)
        {
            _control = control;
            _state = AgentState.Copying;
            _currentProject = project.Name;
            _progress = null;
        }

        var started = _clock.UtcNow;
        try
        {
            result = await _engine.RunAsync(
                project,
                options,
                control,
                progress =>
                {
                    lock (_gate)
                    {
                        _progress = progress;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new BackupResult(BackupOutcome.Cancelled, "Операция отменена.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error("backup.failed", $"Непредвиденная ошибка: {ex.Message}", project: project.Name, result: "error");
            result = new BackupResult(BackupOutcome.Failed, $"Ошибка: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _control = null;
                _currentProject = null;
                _progress = null;
            }
        }

        lock (_gate)
        {
            _state = result.Outcome is BackupOutcome.Succeeded or BackupOutcome.Unchanged or BackupOutcome.SkippedEditorRunning or BackupOutcome.Cancelled
                ? AgentState.Idle
                : AgentState.Error;
            _lastError = result.Outcome is BackupOutcome.Failed or BackupOutcome.NotPossible ? result.Message : null;
        }

        NotifyIfNeeded(project, result, options.IsManual, started);
        await SafeRefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task SafeRefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn("scan", $"Не удалось обновить список проектов: {ex.Message}", result: "warning");
        }
    }

    private void NotifyIfNeeded(DiscoveredProject project, BackupResult result, bool isManual, DateTimeOffset started)
    {
        var uiOpen = _clock.UtcNow - _lastUiActivityUtc < TimeSpan.FromSeconds(60);

        if (result.Outcome == BackupOutcome.Succeeded && !isManual && !uiOpen)
        {
            _notifier.Notify("UE Backup Agent", $"Фоновый бэкап создан: {result.VersionName}", NotificationKind.Info);
        }
        else if (result.Outcome is BackupOutcome.Failed or BackupOutcome.NotPossible && !uiOpen)
        {
            _notifier.Notify("UE Backup Agent", $"Бэкап не создан ({project.Name}): {result.Message}", NotificationKind.Error);
        }
    }

    private ProjectView Describe(DiscoveredProject project, ShareLayout? layout)
    {
        var view = new ProjectView
        {
            Name = project.Name,
            Path = project.ProjectDirectory,
            HasNameCollision = project.HasNameCollision,
        };

        InclusionPlan? plan = null;
        try
        {
            plan = _inclusions.BuildPlan(project);
            view.LastModifiedUtc = plan.Files.Count == 0
                ? null
                : plan.Files.Max(f => f.LastWriteUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            view.Message = ex.Message;
        }

        if (layout is null)
        {
            view.Status = "Каталог бэкапов не настроен";
            return view;
        }

        var store = new VersionStore(layout);
        var versions = store.List(ShareLayout.SanitizeDirectoryName(project.Name));
        var latest = versions.FirstOrDefault(v => v.IsComplete);

        view.VersionCount = versions.Count;
        view.LastBackupVersion = latest?.DirectoryName;
        view.LastBackupUtc = latest?.CreatedUtc;

        var editorRunning = _editorDetector.TryFindOpenProject(project.ProjectDirectory, out _);
        view.EditorRunning = editorRunning;

        if (editorRunning)
        {
            view.Status = "Отложено: Unreal Editor запущен";
            view.NeedsBackup = false;
            return view;
        }

        if (latest is null)
        {
            view.Status = "Нет бэкапа";
            view.NeedsBackup = true;
            return view;
        }

        var manifest = store.ReadManifest(latest);
        var changed = plan is null || Change.ChangeDetector.HasChanges(plan, manifest);
        var age = _clock.UtcNow - latest.CreatedUtc;

        if (!changed)
        {
            view.Status = "Бэкап актуален";
            return view;
        }

        if (age >= TimeSpan.FromDays(_config.StaleDays))
        {
            view.Status = "Требуется бэкап";
            view.NeedsBackup = true;
        }
        else
        {
            view.Status = "Бэкап свежий";
        }

        return view;
    }

    private DiscoveredProject? FindProject(string projectName)
    {
        lock (_gate)
        {
            return _discovered.FirstOrDefault(p => string.Equals(p.Name, projectName, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Resolves a project by its display name (case-insensitive).</summary>
    public bool TryFindProject(string projectName, out DiscoveredProject project)
    {
        var found = FindProject(projectName);
        project = found!;
        return found is not null;
    }

    private ShareLayout? TryCreateLayout()
    {
        try
        {
            return string.IsNullOrWhiteSpace(_config.ShareRoot) ? null : new ShareLayout(_config.ShareRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private async Task SchedulerLoopAsync(CancellationToken cancellationToken)
    {
        // R4: the first check runs at startup.
        try
        {
            await RunCycleAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("schedule", $"Ошибка фонового цикла: {ex.Message}", result: "error");
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromHours(Math.Max(1, _config.IntervalHours));
            _nextCycleUtc = _clock.UtcNow + interval;

            try
            {
                await _delay.DelayAsync(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await RunCycleAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Error("schedule", $"Ошибка фонового цикла: {ex.Message}", result: "error");
            }
        }
    }
}
