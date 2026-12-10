using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using UeBackupAgent.Core.Change;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Editor;
using UeBackupAgent.Core.Inclusion;
using UeBackupAgent.Core.Locks;
using UeBackupAgent.Core.Logging;
using UeBackupAgent.Core.Manifest;
using UeBackupAgent.Core.Storage;
using UeBackupAgent.Core.Versions;

namespace UeBackupAgent.Core.Engine;

/// <summary>
/// The copy engine. One run produces exactly one complete version on the share:
/// preflight → staging directory <c>.partial-&lt;guid&gt;</c> → file copy with retries and
/// progress → SHA-256 verification → manifest → atomic rename to the final version name.
/// A failed or cancelled run never leaves a partially written final directory (R6–R16, R26–R29).
/// </summary>
public sealed class BackupEngine
{
    private readonly AppConfig _config;
    private readonly IShareProbe _shareProbe;
    private readonly IClock _clock;
    private readonly IAsyncDelay _delay;
    private readonly AgentLog _log;
    private readonly UnrealEditorDetector _editorDetector;
    private readonly BackupEngineOptions _options;
    private readonly InclusionRules _inclusions;
    private VersionStore? _versions;
    private ShareLayout? _layout;

    public BackupEngine(
        AppConfig config,
        IShareProbe shareProbe,
        IClock clock,
        IAsyncDelay delay,
        AgentLog log,
        UnrealEditorDetector editorDetector,
        BackupEngineOptions? options = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _shareProbe = shareProbe ?? throw new ArgumentNullException(nameof(shareProbe));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _editorDetector = editorDetector ?? throw new ArgumentNullException(nameof(editorDetector));
        _options = options ?? BackupEngineOptions.Default;
        _inclusions = new InclusionRules(config);
    }

    public AppConfig Config => _config;

    /// <summary>Runs one backup (manual, scheduled or overwrite) for a project.</summary>
    public async Task<BackupResult> RunAsync(
        DiscoveredProject project,
        BackupRunOptions options,
        OperationControl? control,
        Action<CopyProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        options ??= BackupRunOptions.Manual;

        var startedAt = _clock.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var totalBytes = 0L;
        var lastProgressAt = DateTimeOffset.MinValue;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            control?.Token ?? CancellationToken.None);
        var token = linked.Token;

        void Report(CopyPhase phase, string? currentFile, long bytesCopied, int filesCompleted, int filesTotal, bool force = true)
        {
            if (onProgress is null)
            {
                return;
            }

            var now = _clock.UtcNow;
            if (!force && now - lastProgressAt < _options.ProgressInterval)
            {
                return;
            }

            lastProgressAt = now;
            var elapsed = now - startedAt;
            TimeSpan? eta = null;
            if (bytesCopied > 0 && totalBytes > 0 && elapsed > TimeSpan.Zero)
            {
                var rate = bytesCopied / elapsed.TotalSeconds;
                if (rate > 0)
                {
                    var remaining = Math.Max(0d, totalBytes - bytesCopied);
                    eta = TimeSpan.FromSeconds(remaining / rate);
                }
            }

            onProgress(new CopyProgress(
                project.Name,
                phase,
                currentFile,
                bytesCopied,
                totalBytes,
                filesCompleted,
                filesTotal,
                startedAt,
                elapsed,
                eta,
                control?.IsPaused ?? false));
        }

        var validation = _config.Validate();
        if (!validation.IsValid)
        {
            return Fail(BackupOutcome.NotPossible, $"Настройки невалидны: {validation.Summary}", "backup.preflight");
        }

        var layout = TryGetLayout();
        var versions = TryGetVersions();
        if (layout is null || versions is null)
        {
            return Fail(
                BackupOutcome.NotPossible,
                "Каталог бэкапов не настроен: укажите шару в настройках.",
                "backup.preflight");
        }

        Report(CopyPhase.Preflight, null, 0, 0, 0);

        // R19: a project open in Unreal Editor is deferred unless the caller explicitly forces it.
        var editorRunning = _editorDetector.TryFindOpenProject(project.ProjectDirectory, out var editorProcess);
        if (editorRunning && !options.Force)
        {
            _log.Info(
                "backup.deferred",
                $"Бэкап отложен: Unreal Editor запущен ({editorProcess?.Name}, pid {editorProcess?.ProcessId}).",
                project: project.Name,
                path: project.ProjectDirectory,
                durationMs: stopwatch.ElapsedMilliseconds,
                result: "deferred");
            Report(CopyPhase.Idle, null, 0, 0, 0);
            return new BackupResult(BackupOutcome.SkippedEditorRunning, "Отложено: Unreal Editor запущен");
        }

        InclusionPlan plan;
        try
        {
            plan = _inclusions.BuildPlan(project, token);
        }
        catch (OperationCanceledException)
        {
            return Cancelled(project.Name, stopwatch, "Бэкап отменён до начала копирования.");
        }

        if (plan.Files.Count == 0)
        {
            return Fail(BackupOutcome.Failed, "Не найдено файлов для бэкапа: проверьте пути проекта.", "backup.preflight", project.Name);
        }

        totalBytes = plan.TotalBytes;
        Report(CopyPhase.Preflight, null, 0, 0, plan.Files.Count);

        var projectDirectoryName = ShareLayout.SanitizeDirectoryName(project.Name);
        var latest = versions.Latest(projectDirectoryName);

        if (options.RespectStaleDays && latest is not null)
        {
            var lastManifest = versions.ReadManifest(latest);
            var changes = ChangeDetector.Analyze(plan, lastManifest);
            if (!changes.HasChanges)
            {
                _log.Info("backup.unchanged", "Изменений нет: версия не создаётся.", project: project.Name, version: latest.DirectoryName, result: "unchanged");
                Report(CopyPhase.Completed, null, totalBytes, plan.Files.Count, plan.Files.Count);
                return new BackupResult(BackupOutcome.Unchanged, "Изменений нет", latest.DirectoryName, latest.Version, latest.DirectoryPath);
            }

            var age = _clock.UtcNow - latest.CreatedUtc;
            if (age < TimeSpan.FromDays(_config.StaleDays))
            {
                _log.Info(
                    "backup.unchanged",
                    $"Бэкап свежий ({age.TotalDays:0.#} дн. из {_config.StaleDays}): версия не создаётся.",
                    project: project.Name,
                    version: latest.DirectoryName,
                    result: "fresh");
                Report(CopyPhase.Completed, null, totalBytes, plan.Files.Count, plan.Files.Count);
                return new BackupResult(BackupOutcome.Unchanged, "Бэкап ещё свежий", latest.DirectoryName, latest.Version, latest.DirectoryPath);
            }
        }

        // R7: share availability (trial write) and free space with 10 % headroom.
        ShareProbeResult probe;
        try
        {
            probe = await _shareProbe.ProbeAsync(layout.ShareRoot, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled(project.Name, stopwatch, "Бэкап отменён на этапе проверок.");
        }

        if (!probe.Accessible)
        {
            return Fail(
                BackupOutcome.NotPossible,
                $"Шара недоступна: {probe.Error}",
                "backup.preflight",
                project.Name,
                path: layout.ShareRoot);
        }

        var requiredBytes = (long)Math.Ceiling(totalBytes * _options.FreeSpaceFactor);
        if (probe.FreeBytes is { } freeBytes && freeBytes < requiredBytes)
        {
            return Fail(
                BackupOutcome.NotPossible,
                $"Недостаточно свободного места на шаре: требуется {FormatBytes(requiredBytes)}, доступно {FormatBytes(freeBytes)}.",
                "backup.preflight",
                project.Name,
                path: layout.ShareRoot);
        }

        var projectDirectory = layout.ProjectDirectory(projectDirectoryName);
        try
        {
            ShareLayout.EnsureInsideProject(layout.ShareRoot, projectDirectory);
        }
        catch (ShareContainmentException ex)
        {
            return Fail(BackupOutcome.NotPossible, ex.Message, "backup.preflight", project.Name);
        }

        LockAcquisition acquisition;
        try
        {
            acquisition = ProjectLock.Acquire(projectDirectory, _clock, _log, _options.LockStaleHours);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(BackupOutcome.NotPossible, $"Недоступен каталог проекта на шаре: {ex.Message}", "backup.preflight", project.Name, path: projectDirectory);
        }

        if (!acquisition.Acquired || acquisition.Lock is null)
        {
            return Fail(BackupOutcome.NotPossible, acquisition.Message, "backup.preflight", project.Name, path: projectDirectory);
        }

        using var projectLock = acquisition.Lock;

        try
        {
            return await ExecuteAsync(project, options, layout, projectDirectoryName, projectDirectory, plan, editorRunning, control, Report, stopwatch, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled(project.Name, stopwatch, "Операция отменена.");
        }
        catch (BackupFileException ex)
        {
            return Fail(BackupOutcome.Failed, ex.Message, "backup.copy", project.Name, version: null, path: ex.Path);
        }
        catch (ShareContainmentException ex)
        {
            return Fail(BackupOutcome.Failed, ex.Message, "backup.copy", project.Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail(BackupOutcome.NotPossible, $"Операция прервана: {ex.Message}", "backup.copy", project.Name);
        }
    }

    /// <summary>
    /// Recomputes SHA-256 for every file of a version and reports mismatches (S-05).
    /// An <c>unreal-editor-running</c> version is still verifiable; that state is a warning.
    /// </summary>
    public async Task<VerifyResult> VerifyAsync(string projectDirectoryName, string versionDirectoryName, Action<string>? report, CancellationToken cancellationToken)
    {
        var versions = TryGetVersions();
        if (versions is null)
        {
            return new VerifyResult(false, new[] { "Каталог бэкапов не настроен: укажите шару в настройках." }, null);
        }

        var projectDirectoryNameSafe = ShareLayout.SanitizeDirectoryName(projectDirectoryName);
        var version = versions.Find(projectDirectoryNameSafe, ShareLayout.SanitizeDirectoryName(versionDirectoryName));
        if (version is null)
        {
            return new VerifyResult(false, new[] { $"Версия не найдена: {versionDirectoryName}" }, null);
        }

        var manifest = versions.ReadManifest(version);
        if (manifest is null)
        {
            return new VerifyResult(false, new[] { $"Манифест версии не читается: {version.DirectoryName}" }, null);
        }

        var mismatches = new List<string>();
        var checkedCount = 0;

        foreach (var entry in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(version.DirectoryPath, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!ShareLayout.IsSameOrInside(version.DirectoryPath, path))
            {
                mismatches.Add($"Недопустимый путь в манифесте: {entry.Path}");
                continue;
            }

            try
            {
                var info = new FileInfo(LongPath.Ensure(path));
                if (!info.Exists)
                {
                    mismatches.Add($"Файл отсутствует: {entry.Path}");
                    continue;
                }

                if (info.Length != entry.Size)
                {
                    mismatches.Add($"Размер не совпал: {entry.Path}");
                    continue;
                }

                var actual = await ComputeHashAsync(path, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    mismatches.Add($"Контрольная сумма не совпала: {entry.Path}");
                }

                checkedCount++;
                if (checkedCount % 200 == 0)
                {
                    report?.Invoke($"проверено файлов: {checkedCount}/{manifest.Files.Count}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                mismatches.Add($"Файл не читается: {entry.Path} ({ex.Message})");
            }
        }

        var warning = manifest.IsUnrealEditorRunning
            ? "Версия помечена как неконсистентная: бэкап создавался при запущенном Unreal Editor."
            : null;

        return new VerifyResult(mismatches.Count == 0, mismatches, warning);
    }

    /// <summary>
    /// Deletes versions older than the retention window, never the latest one (R16).
    /// Every deletion and every failed deletion is logged.
    /// </summary>
    public IReadOnlyList<string> ApplyRetention(string projectDirectoryName)
    {
        var safeName = ShareLayout.SanitizeDirectoryName(projectDirectoryName);
        var layout = TryGetLayout();
        var versions = TryGetVersions();
        if (layout is null || versions is null)
        {
            return Array.Empty<string>();
        }

        var projectVersions = versions.List(safeName);
        if (projectVersions.Count == 0)
        {
            return Array.Empty<string>();
        }

        var latest = projectVersions
            .Where(v => v.IsComplete)
            .OrderByDescending(v => v.Version)
            .FirstOrDefault()
            ?? projectVersions.OrderByDescending(v => v.Version).First();

        var threshold = _clock.UtcNow.AddDays(-_config.RetentionDays);
        var deleted = new List<string>();

        foreach (var version in projectVersions)
        {
            if (string.Equals(version.DirectoryName, latest.DirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (version.CreatedUtc >= threshold)
            {
                continue;
            }

            if (VersionName.TryParseVersionNumber(version.DirectoryName) is null)
            {
                _log.Warn(
                    "retention.skip",
                    "Каталог не похож на версию бэкапа и не удалён.",
                    version: version.DirectoryName,
                    path: version.DirectoryPath,
                    result: "skipped");
                continue;
            }

            try
            {
                ShareLayout.EnsureInsideProject(layout.ProjectDirectory(safeName), version.DirectoryPath);
                _log.Info("retention.delete", "Удаление устаревшей версии.", version: version.DirectoryName, path: version.DirectoryPath, result: "deleting");
                Directory.Delete(LongPath.Ensure(version.DirectoryPath), recursive: true);
                _log.Info("retention.delete", "Устаревшая версия удалена.", version: version.DirectoryName, path: version.DirectoryPath, result: "deleted");
                deleted.Add(version.DirectoryName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                _log.Error(
                    "retention.delete",
                    $"Не удалось удалить устаревшую версию: {ex.Message}. Путь для ручной очистки: {version.DirectoryPath}",
                    version: version.DirectoryName,
                    path: version.DirectoryPath,
                    result: "failed");
            }
        }

        return deleted;
    }

    /// <summary>
    /// Startup recovery (R29): removes stale <c>.partial-*</c> directories older than the window
    /// and <c>.old-*</c> directories whose final version already exists.
    /// </summary>
    public IReadOnlyList<string> CleanupStaleArtifacts(string projectDirectoryName)
    {
        var safeName = ShareLayout.SanitizeDirectoryName(projectDirectoryName);
        var layout = TryGetLayout();
        if (layout is null)
        {
            return Array.Empty<string>();
        }

        var projectDirectory = layout.ProjectDirectory(safeName);
        if (!Directory.Exists(LongPath.Ensure(projectDirectory)))
        {
            return Array.Empty<string>();
        }

        var removed = new List<string>();
        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(LongPath.Ensure(projectDirectory));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _log.Warn("maintenance", $"Каталог проекта недоступен: {ex.Message}", path: projectDirectory, result: "skipped");
            return removed;
        }

        foreach (var directory in directories)
        {
            var name = Path.GetFileName(directory);
            string? reason = null;

            if (name.StartsWith(".partial-", StringComparison.OrdinalIgnoreCase))
            {
                var age = _clock.UtcNow - LastWrite(directory);
                if (age > TimeSpan.FromHours(Math.Max(1, _options.StalePartialHours)))
                {
                    reason = $"незавершённая копия старше {_options.StalePartialHours} ч";
                }
            }
            else if (name.Contains(".old-", StringComparison.OrdinalIgnoreCase))
            {
                var finalName = name[..name.LastIndexOf(".old-", StringComparison.OrdinalIgnoreCase)];
                if (Directory.Exists(LongPath.Ensure(Path.Combine(projectDirectory, finalName))))
                {
                    reason = "резервная копия перезаписи, финальная версия существует";
                }
            }

            if (reason is null)
            {
                continue;
            }

            try
            {
                Directory.Delete(LongPath.Ensure(directory), recursive: true);
                _log.Info("maintenance.cleanup", $"Удалён служебный каталог ({reason}).", path: directory, result: "deleted");
                removed.Add(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                _log.Error(
                    "maintenance.cleanup",
                    $"Не удалось удалить служебный каталог: {ex.Message}. Путь для ручной очистки: {directory}",
                    path: directory,
                    result: "failed");
            }
        }

        return removed;
    }

    private async Task<BackupResult> ExecuteAsync(
        DiscoveredProject project,
        BackupRunOptions options,
        ShareLayout layout,
        string projectDirectoryName,
        string projectDirectory,
        InclusionPlan plan,
        bool editorRunning,
        OperationControl? control,
        Action<CopyPhase, string?, long, int, int, bool> report,
        Stopwatch stopwatch,
        CancellationToken token)
    {
        var operationDate = options.OperationDate ?? LocalDate(_clock.UtcNow);
        var versions = TryGetVersions()!;

        int version;
        string finalName;

        if (!string.IsNullOrWhiteSpace(options.OverwriteVersionDirectory))
        {
            var existing = versions.Find(projectDirectoryName, options.OverwriteVersionDirectory);
            if (existing is null)
            {
                return Fail(BackupOutcome.NotPossible, $"Версия не найдена: {options.OverwriteVersionDirectory}", "backup.overwrite", project.Name, path: projectDirectory);
            }

            version = existing.Version;
            finalName = existing.DirectoryName;
        }
        else
        {
            version = versions.GetNextVersionNumber(projectDirectoryName);
            finalName = VersionName.Create(project.Name, version, operationDate);

            var guard = 0;
            while (Directory.Exists(LongPath.Ensure(Path.Combine(projectDirectory, finalName))))
            {
                version++;
                finalName = VersionName.Create(project.Name, version, operationDate);
                if (++guard > 1000)
                {
                    return Fail(BackupOutcome.Failed, "Не удалось подобрать свободный номер версии.", "backup.preflight", project.Name);
                }
            }
        }

        var partialDirectory = layout.PartialDirectory(projectDirectoryName, Guid.NewGuid().ToString("N"));
        var finalDirectory = Path.Combine(projectDirectory, finalName);
        ShareLayout.EnsureInsideProject(projectDirectory, partialDirectory);
        ShareLayout.EnsureInsideProject(projectDirectory, finalDirectory);

        var manifest = new BackupManifest
        {
            Version = version,
            CreatedUtc = _clock.UtcNow,
            SourcePath = project.ProjectDirectory,
            ProjectName = project.Name,
            Consistency = editorRunning ? BackupConsistency.UnrealEditorRunning : BackupConsistency.Normal,
        };

        try
        {
            Directory.CreateDirectory(LongPath.Ensure(partialDirectory));

            // Recreate the included folder tree first: empty directories (a fresh Unreal project
            // has an empty Content/) must exist in the version even when they hold no files.
            foreach (var directory in plan.Directories)
            {
                var destinationDirectory = Path.Combine(partialDirectory, directory.Replace('/', Path.DirectorySeparatorChar));
                if (!ShareLayout.IsSameOrInside(partialDirectory, destinationDirectory))
                {
                    throw new ShareContainmentException(partialDirectory, destinationDirectory);
                }

                Directory.CreateDirectory(LongPath.Ensure(destinationDirectory));
            }

            _log.Info(
                "backup.start",
                $"Копирование {plan.Files.Count} файлов ({FormatBytes(plan.TotalBytes)}) и {plan.Directories.Count} каталогов в {finalName}.",
                project: project.Name,
                version: finalName,
                path: partialDirectory,
                result: "started");

            var entries = new List<ManifestFileEntry>(plan.Files.Count);
            long copiedBytes = 0;
            var completed = 0;

            foreach (var file in plan.Files)
            {
                token.ThrowIfCancellationRequested();
                if (control is not null)
                {
                    await control.WaitIfPausedAsync(_delay, token).ConfigureAwait(false);
                }

                var destination = Path.Combine(partialDirectory, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!ShareLayout.IsSameOrInside(partialDirectory, destination))
                {
                    throw new ShareContainmentException(partialDirectory, destination);
                }

                var destinationDirectory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(destinationDirectory))
                {
                    Directory.CreateDirectory(LongPath.Ensure(destinationDirectory));
                }

                var sha = await CopyFileWithRetriesAsync(file, destination, delta =>
                {
                    copiedBytes += delta;
                    report(CopyPhase.Copying, file.RelativePath, copiedBytes, completed, plan.Files.Count, false);
                }, token).ConfigureAwait(false);

                entries.Add(new ManifestFileEntry
                {
                    Path = file.RelativePath,
                    Size = file.Size,
                    MtimeUtc = file.LastWriteUtc,
                    Sha256 = sha,
                });

                completed++;
                report(CopyPhase.Copying, file.RelativePath, copiedBytes, completed, plan.Files.Count, true);
            }

            if (_options.VerifyChecksums)
            {
                report(CopyPhase.Verifying, null, copiedBytes, completed, plan.Files.Count, true);
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.Combine(partialDirectory, entry.Path.Replace('/', Path.DirectorySeparatorChar));
                    var actual = await ComputeHashAsync(path, token).ConfigureAwait(false);
                    if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new BackupFileException($"Контрольная сумма не совпала после копирования: {entry.Path}", path);
                    }
                }
            }

            manifest.Files = entries;
            manifest.Directories = plan.Directories.ToList();
            manifest.FileCount = entries.Count;
            manifest.TotalBytes = entries.Sum(e => e.Size);

            // The manifest is written while the directory is still temporary: a version becomes
            // visible only together with its complete manifest.
            ManifestStore.Write(partialDirectory, manifest);

            report(CopyPhase.Finalizing, null, copiedBytes, completed, plan.Files.Count, true);

            if (!string.IsNullOrWhiteSpace(options.OverwriteVersionDirectory))
            {
                SwapVersion(projectDirectory, partialDirectory, finalDirectory, project.Name, finalName);
            }
            else
            {
                Directory.Move(LongPath.Ensure(partialDirectory), LongPath.Ensure(finalDirectory));
            }

            _log.Info(
                "backup.success",
                "Бэкап создан.",
                project: project.Name,
                version: finalName,
                path: finalDirectory,
                durationMs: stopwatch.ElapsedMilliseconds,
                result: "success");

            ApplyRetention(projectDirectoryName);

            report(CopyPhase.Completed, null, copiedBytes, completed, plan.Files.Count, true);

            return new BackupResult(BackupOutcome.Succeeded, $"Бэкап создан: {finalName}", finalName, version, finalDirectory);
        }
        catch (OperationCanceledException)
        {
            CleanupPartial(partialDirectory, "операция отменена");
            _log.Warn(
                "backup.cancelled",
                "Бэкап отменён, временный каталог удалён.",
                project: project.Name,
                version: finalName,
                path: partialDirectory,
                durationMs: stopwatch.ElapsedMilliseconds,
                result: "cancelled");
            report(CopyPhase.Cancelled, null, 0, 0, plan.Files.Count, true);
            return new BackupResult(BackupOutcome.Cancelled, "Бэкап отменён. Временный каталог удалён.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupFileException or ShareContainmentException)
        {
            var leftover = CleanupPartial(partialDirectory, "ошибка копирования");
            var suffix = leftover is null
                ? " Временный каталог удалён."
                : $" Не удалось удалить временный каталог: {leftover}";

            _log.Error(
                "backup.failed",
                $"Бэкап не создан: {ex.Message}.{suffix}",
                project: project.Name,
                version: finalName,
                path: finalDirectory,
                durationMs: stopwatch.ElapsedMilliseconds,
                result: "error");

            report(CopyPhase.Failed, null, 0, 0, plan.Files.Count, true);
            return new BackupResult(BackupOutcome.Failed, $"Бэкап не создан: {ex.Message}.{suffix}");
        }
    }

    private async Task<string> CopyFileWithRetriesAsync(IncludedFile file, string destination, Action<long> onBytes, CancellationToken token)
    {
        Exception? last = null;
        var attempts = Math.Max(1, _options.MaxFileAttempts);

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await CopyFileAsync(file, destination, onBytes, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
                if (attempt >= attempts)
                {
                    break;
                }

                var delay = _options.RetryDelays.Count == 0
                    ? TimeSpan.FromSeconds(1)
                    : _options.RetryDelays[Math.Min(attempt - 1, _options.RetryDelays.Count - 1)];

                _log.Warn(
                    "backup.retry",
                    $"Повтор копирования файла ({attempt}/{attempts}) через {delay.TotalSeconds:0} с: {ex.Message}",
                    path: file.FullPath,
                    result: "retry");

                await _delay.DelayAsync(delay, token).ConfigureAwait(false);
            }
        }

        throw new BackupFileException(
            $"Не удалось скопировать '{file.RelativePath}' после {attempts} попыток: {last?.Message}",
            file.FullPath,
            last);
    }

    private static async Task<string> CopyFileAsync(IncludedFile file, string destination, Action<long> onBytes, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            await using var source = new FileStream(
                LongPath.Ensure(file.FullPath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                buffer.Length,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await using var target = new FileStream(
                LongPath.Ensure(destination),
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                buffer.Length,
                FileOptions.Asynchronous);

            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                onBytes(read);
            }

            await target.FlushAsync(token).ConfigureAwait(false);
            target.Flush(flushToDisk: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        try
        {
            File.SetLastWriteTimeUtc(LongPath.Ensure(destination), file.LastWriteUtc.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal: the manifest keeps the source timestamp.
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task<string> ComputeHashAsync(string path, CancellationToken token)
    {
        await using var stream = new FileStream(
            LongPath.Ensure(path),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Atomic overwrite (R15): the old version is renamed aside, the new snapshot takes the final
    /// name, then the old directory is deleted. Any failure restores the old version.
    /// </summary>
    private void SwapVersion(string projectDirectory, string partialDirectory, string finalDirectory, string projectName, string finalName)
    {
        var oldDirectory = Path.Combine(projectDirectory, $"{finalName}.old-{Guid.NewGuid():N}");
        ShareLayout.EnsureInsideProject(projectDirectory, oldDirectory);

        if (Directory.Exists(LongPath.Ensure(oldDirectory)))
        {
            Directory.Delete(LongPath.Ensure(oldDirectory), recursive: true);
        }

        _log.Info("backup.overwrite", "Переименование старой версии перед подменой.", project: projectName, version: finalName, path: oldDirectory, result: "started");

        Directory.Move(LongPath.Ensure(finalDirectory), LongPath.Ensure(oldDirectory));

        try
        {
            Directory.Move(LongPath.Ensure(partialDirectory), LongPath.Ensure(finalDirectory));
        }
        catch
        {
            try
            {
                if (!Directory.Exists(LongPath.Ensure(finalDirectory)))
                {
                    Directory.Move(LongPath.Ensure(oldDirectory), LongPath.Ensure(finalDirectory));
                    _log.Warn("backup.overwrite", "Подмена не удалась, старая версия восстановлена.", project: projectName, version: finalName, path: finalDirectory, result: "restored");
                }
            }
            catch (Exception restoreEx) when (restoreEx is IOException or UnauthorizedAccessException)
            {
                _log.Error(
                    "backup.overwrite",
                    $"Не удалось восстановить старую версию: {restoreEx.Message}. Путь для ручной очистки: {oldDirectory}",
                    project: projectName,
                    version: finalName,
                    path: oldDirectory,
                    result: "error");
            }

            throw;
        }

        try
        {
            Directory.Delete(LongPath.Ensure(oldDirectory), recursive: true);
            _log.Info("backup.overwrite", "Старая версия удалена после подмены.", project: projectName, version: finalName, path: oldDirectory, result: "deleted");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _log.Error(
                "backup.overwrite",
                $"Не удалось удалить старую версию: {ex.Message}. Путь для ручной очистки: {oldDirectory}",
                project: projectName,
                version: finalName,
                path: oldDirectory,
                result: "failed");
        }
    }

    private string? CleanupPartial(string partialDirectory, string reason)
    {
        try
        {
            if (Directory.Exists(LongPath.Ensure(partialDirectory)))
            {
                Directory.Delete(LongPath.Ensure(partialDirectory), recursive: true);
            }

            _log.Info("backup.cleanup", $"Временный каталог удалён ({reason}).", path: partialDirectory, result: "deleted");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _log.Error(
                "backup.cleanup",
                $"Не удалось удалить временный каталог: {ex.Message}. Путь для ручной очистки: {partialDirectory}",
                path: partialDirectory,
                result: "failed");
            return partialDirectory;
        }
    }

    private BackupResult Fail(BackupOutcome outcome, string message, string operation, string? project = null, string? version = null, string? path = null)
    {
        _log.Error(operation, message, project: project, version: version, path: path, result: outcome == BackupOutcome.NotPossible ? "not-possible" : "error");
        return new BackupResult(outcome, message);
    }

    private BackupResult Cancelled(string project, Stopwatch stopwatch, string message)
    {
        _log.Warn("backup.cancelled", message, project: project, durationMs: stopwatch.ElapsedMilliseconds, result: "cancelled");
        return new BackupResult(BackupOutcome.Cancelled, message);
    }

    /// <summary>
    /// Returns the share layout, or <c>null</c> when no valid share is configured. A fresh install
    /// has no settings yet, so construction and read-only calls must never throw (first-run safety).
    /// </summary>
    private ShareLayout? TryGetLayout()
    {
        if (_layout is not null)
        {
            return _layout;
        }

        if (string.IsNullOrWhiteSpace(_config.ShareRoot))
        {
            return null;
        }

        try
        {
            _layout = new ShareLayout(_config.ShareRoot);
            return _layout;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _log.Warn("backup.layout", $"Некорректный каталог бэкапов: {ex.Message}", result: "invalid");
            return null;
        }
    }

    private VersionStore? TryGetVersions()
    {
        if (_versions is not null)
        {
            return _versions;
        }

        var layout = TryGetLayout();
        if (layout is null)
        {
            return null;
        }

        _versions = new VersionStore(layout);
        return _versions;
    }

    private static DateOnly LocalDate(DateTimeOffset moment)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, TimeZoneInfo.Local).DateTime);

    private static DateTimeOffset LastWrite(string directory)
    {
        try
        {
            return new DateTimeOffset(Directory.GetLastWriteTimeUtc(LongPath.Ensure(directory)), TimeSpan.Zero);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}

/// <summary>Recoverable per-file copy failure after all retries.</summary>
public sealed class BackupFileException : Exception
{
    public BackupFileException(string message, string? path = null, Exception? inner = null)
        : base(message, inner)
    {
        Path = path;
    }

    public string? Path { get; }
}

/// <summary>Result of <c>backup verify</c>.</summary>
public sealed record VerifyResult(bool IsValid, IReadOnlyList<string> Mismatches, string? Warning);
