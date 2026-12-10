using Microsoft.VisualStudio.TestTools.UnitTesting;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Locks;
using UeBackupAgent.Core.Manifest;
using UeBackupAgent.Core.Storage;
using UeBackupAgent.Core.Versions;
using UeBackupAgent.Tests.TestSupport;

namespace UeBackupAgent.Tests;

[TestClass]
public sealed class BackupEngineTests
{
    private static DiscoveredProject SingleProject(TestEnvironment environment)
        => environment.Scan().Single();

    private static Task<BackupResult> RunAsync(
        BackupEngine engine,
        DiscoveredProject project,
        BackupRunOptions? options = null,
        OperationControl? control = null,
        Action<CopyProgress>? progress = null)
        => engine.RunAsync(project, options ?? BackupRunOptions.Manual, control, progress, CancellationToken.None);

    private static string ExpectedVersionName(TestEnvironment environment, int version)
        => VersionName.Create(
            TestEnvironment.DefaultProjectName,
            version,
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(environment.Clock.UtcNow, TimeZoneInfo.Local).DateTime));

    private static string[] PartialDirectories(TestEnvironment environment)
    {
        var projectVersions = environment.VersionsDirectory(TestEnvironment.DefaultProjectName);
        return Directory.Exists(projectVersions)
            ? Directory.GetDirectories(projectVersions, ".partial-*")
            : Array.Empty<string>();
    }

    [TestMethod]
    public async Task CreatesV1_WithValidManifest()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = SingleProject(environment);

        var result = await RunAsync(environment.CreateEngine(), project);

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        Assert.AreEqual(1, result.Version);
        Assert.AreEqual(ExpectedVersionName(environment, 1), result.VersionName);

        var manifest = ManifestStore.Read(result.VersionPath!, out var error);
        Assert.IsNull(error);
        Assert.IsNotNull(manifest);
        Assert.AreEqual(1, manifest!.Version);
        Assert.AreEqual(BackupConsistency.Normal, manifest.Consistency);
        Assert.IsTrue(manifest.Files.Any(f => f.Path == "MyGame.uproject"));
        Assert.IsTrue(manifest.Files.Any(f => f.Path == "Content/Data/asset.uasset"));
        Assert.AreEqual(manifest.Files.Count, manifest.FileCount);
        Assert.IsTrue(manifest.TotalBytes > 0);
        Assert.IsTrue(manifest.Files.All(f => f.Sha256.Length == 64));
    }

    [TestMethod]
    public async Task EmptyContentDirectory_IsPreservedInVersion()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();

        // A fresh Unreal project: Content exists but holds only empty folders.
        var content = Path.Combine(builder.Directory, "Content");
        Directory.Delete(content, recursive: true);
        Directory.CreateDirectory(Path.Combine(content, "Maps"));
        Directory.CreateDirectory(Path.Combine(content, "Characters"));
        Directory.CreateDirectory(Path.Combine(content, "Characters", "Hero"));

        var result = await RunAsync(environment.CreateEngine(), SingleProject(environment));

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        Assert.IsTrue(Directory.Exists(Path.Combine(result.VersionPath!, "Content")), "Content must exist in the version");
        Assert.IsTrue(Directory.Exists(Path.Combine(result.VersionPath!, "Content", "Maps")));
        Assert.IsTrue(Directory.Exists(Path.Combine(result.VersionPath!, "Content", "Characters", "Hero")));

        var manifest = ManifestStore.Read(result.VersionPath!);
        Assert.IsNotNull(manifest);
        CollectionAssert.Contains(manifest!.Directories.ToList(), "Content");
        CollectionAssert.Contains(manifest.Directories.ToList(), "Content/Characters/Hero");
    }

    [TestMethod]
    public async Task SecondScheduledRun_WithoutChanges_CreatesNoNewVersion()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = SingleProject(environment);
        var engine = environment.CreateEngine();

        var first = await RunAsync(engine, project, BackupRunOptions.Scheduled);
        environment.Clock.Advance(TimeSpan.FromDays(8));
        var second = await RunAsync(engine, project, BackupRunOptions.Scheduled);

        Assert.AreEqual(BackupOutcome.Succeeded, first.Outcome, first.Message);
        Assert.AreEqual(BackupOutcome.Unchanged, second.Outcome, second.Message);
        Assert.AreEqual(1, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)).Length);
    }

    [TestMethod]
    public async Task ScheduledRun_WithinStaleWindow_IsSkipped()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = SingleProject(environment);
        var engine = environment.CreateEngine();

        await RunAsync(engine, project, BackupRunOptions.Scheduled);

        // Changed, but the last backup is only one day old.
        builder.File("Content/Data/second.uasset", "second");
        environment.Clock.Advance(TimeSpan.FromDays(1));
        var result = await RunAsync(engine, project, BackupRunOptions.Scheduled);

        Assert.AreEqual(BackupOutcome.Unchanged, result.Outcome, result.Message);
        Assert.AreEqual(1, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)).Length);
    }

    [TestMethod]
    public async Task ChangedContent_CreatesV2()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = SingleProject(environment);
        var engine = environment.CreateEngine();

        await RunAsync(engine, project, BackupRunOptions.Scheduled);

        // .uproject stays untouched: only a file inside Content/ changes.
        builder.File("Content/Data/asset.uasset", "asset-changed-content");
        environment.Clock.Advance(TimeSpan.FromDays(8));

        var second = await RunAsync(engine, project, BackupRunOptions.Scheduled);

        Assert.AreEqual(BackupOutcome.Succeeded, second.Outcome, second.Message);
        Assert.AreEqual(2, second.Version);
        Assert.AreEqual(2, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)).Length);
    }

    [TestMethod]
    public async Task EditorRunning_DefersBackup_WithoutCreatingAnything()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(
            4242,
            "UnrealEditor.exe",
            $"\"{builder.ProjectFile}\" -project=\"{builder.ProjectFile}\""));

        var project = SingleProject(environment);

        var result = await RunAsync(environment.CreateEngine(), project);

        Assert.AreEqual(BackupOutcome.SkippedEditorRunning, result.Outcome);
        Assert.AreEqual(2, result.ExitCode);
        Assert.IsFalse(Directory.Exists(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)));
        Assert.AreEqual(0, PartialDirectories(environment).Length);
    }

    [TestMethod]
    public async Task EditorRunning_WithForce_MarksVersionInconsistent()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(4242, "UE4Editor.exe", builder.ProjectFile));
        var project = SingleProject(environment);
        var engine = environment.CreateEngine();

        var result = await RunAsync(engine, project, BackupRunOptions.Manual with { Force = true });

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        var manifest = ManifestStore.Read(result.VersionPath!);
        Assert.IsNotNull(manifest);
        Assert.AreEqual(BackupConsistency.UnrealEditorRunning, manifest!.Consistency);

        var verify = await engine.VerifyAsync(TestEnvironment.DefaultProjectName, result.VersionName!, null, CancellationToken.None);
        Assert.IsTrue(verify.IsValid);
        Assert.IsNotNull(verify.Warning);
    }

    [TestMethod]
    public async Task ShareUnavailable_ReturnsNotPossible_AndLeavesNothing()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        environment.Probe.Accessible = false;
        environment.Probe.Error = "нет доступа к \\\\server\\backup";

        var result = await RunAsync(environment.CreateEngine(), SingleProject(environment));

        Assert.AreEqual(BackupOutcome.NotPossible, result.Outcome);
        Assert.AreEqual(2, result.ExitCode);
        StringAssert.Contains(result.Message, "Шара недоступна");
        Assert.IsFalse(Directory.Exists(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)));
        StringAssert.Contains(string.Join('\n', environment.Log.ReadTail(50)), "Шара недоступна");
    }

    [TestMethod]
    public async Task InsufficientSpace_DoesNotStartCopying()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        environment.Probe.FreeBytes = 0; // project is bigger than the reported free space

        var result = await RunAsync(environment.CreateEngine(), SingleProject(environment));

        Assert.AreEqual(BackupOutcome.NotPossible, result.Outcome);
        Assert.AreEqual(2, result.ExitCode);
        StringAssert.Contains(result.Message, "Недостаточно");
        Assert.IsFalse(Directory.Exists(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)));
    }

    [TestMethod]
    public async Task FileLocked_RetriesWithOneAndFiveSeconds_ThenFailsWithoutPartial()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var lockedPath = Path.Combine(builder.Directory, "Content", "Data", "locked.uasset");
        File.WriteAllText(lockedPath, "locked");
        environment.ProcessQuery.Processes.Clear();

        using var hold = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await RunAsync(environment.CreateEngine(), SingleProject(environment));

        Assert.AreEqual(BackupOutcome.Failed, result.Outcome);
        CollectionAssert.AreEqual(
            new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5) },
            environment.Delay.Delays.ToArray());
        Assert.AreEqual(0, PartialDirectories(environment).Length);
        StringAssert.Contains(result.Message, "Не удалось скопировать");
    }

    [TestMethod]
    public async Task Pause_StopsAfterCurrentFile_ResumeCompletes()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        for (var i = 0; i < 6; i++)
        {
            builder.File($"Content/Data/bulk{i}.uasset", new string('x', 4096));
        }

        var project = SingleProject(environment);
        var engine = environment.CreateEngine();
        var control = new OperationControl();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long bytesAtPause = -1;

        var runTask = RunAsync(engine, project, BackupRunOptions.Manual, control, progress =>
        {
            if (progress.FilesCompleted >= 1 && bytesAtPause < 0)
            {
                bytesAtPause = progress.BytesCopied;
                control.Pause();
                paused.TrySetResult();
            }
        });

        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300);

        Assert.IsTrue(control.IsPaused);
        Assert.IsFalse(runTask.IsCompleted, "engine must wait at a file boundary while paused");

        control.Resume();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        var manifest = ManifestStore.Read(result.VersionPath!);
        Assert.IsNotNull(manifest);
        Assert.IsTrue(manifest!.Files.Any(f => f.Path.Contains("bulk5", StringComparison.Ordinal)));
        Assert.IsTrue(bytesAtPause < manifest.TotalBytes);
    }

    [TestMethod]
    public async Task Cancel_DeletesPartialDirectory()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        for (var i = 0; i < 5; i++)
        {
            builder.File($"Content/Data/bulk{i}.uasset", new string('y', 4096));
        }

        var project = SingleProject(environment);
        var engine = environment.CreateEngine();
        var control = new OperationControl();

        var result = await RunAsync(engine, project, BackupRunOptions.Manual, control, progress =>
        {
            if (progress.FilesCompleted >= 1)
            {
                control.Cancel();
            }
        });

        Assert.AreEqual(BackupOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(1, result.ExitCode);
        Assert.AreEqual(0, PartialDirectories(environment).Length);

        // Only the project container (created for the lock) may remain: no final version at all.
        var projectDirectory = environment.VersionsDirectory(TestEnvironment.DefaultProjectName);
        var remaining = Directory.Exists(projectDirectory)
            ? Directory.GetDirectories(projectDirectory).Select(Path.GetFileName).ToArray()
            : Array.Empty<string>();
        Assert.AreEqual(0, remaining.Length, "no final version may appear: " + string.Join(", ", remaining));
    }

    [TestMethod]
    public async Task Overwrite_ReplacesVersionAtomically()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = SingleProject(environment);
        var engine = environment.CreateEngine();

        var v1 = await RunAsync(engine, project);
        Assert.AreEqual(BackupOutcome.Succeeded, v1.Outcome, v1.Message);
        var before = ManifestStore.Read(v1.VersionPath!);
        Assert.IsNotNull(before);

        builder.File("Content/Data/asset.uasset", "completely different payload for the overwrite");
        environment.Clock.Advance(TimeSpan.FromMinutes(5));
        var overwrite = await RunAsync(engine, project, new BackupRunOptions { OverwriteVersionDirectory = v1.VersionName });

        Assert.AreEqual(BackupOutcome.Succeeded, overwrite.Outcome, overwrite.Message);
        Assert.AreEqual(1, overwrite.Version);
        Assert.AreEqual(v1.VersionName, overwrite.VersionName);
        Assert.IsTrue(Directory.Exists(overwrite.VersionPath));

        var after = ManifestStore.Read(overwrite.VersionPath!);
        Assert.IsNotNull(after);
        Assert.AreNotEqual(before!.CreatedUtc, after!.CreatedUtc);
        Assert.AreNotEqual(
            before.Files.Single(f => f.Path == "Content/Data/asset.uasset").Sha256,
            after.Files.Single(f => f.Path == "Content/Data/asset.uasset").Sha256);

        Assert.AreEqual(1, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)).Length);
        Assert.AreEqual(0, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName), "*.old-*").Length);

        var verify = await engine.VerifyAsync(TestEnvironment.DefaultProjectName, overwrite.VersionName!, null, CancellationToken.None);
        Assert.IsTrue(verify.IsValid, string.Join("; ", verify.Mismatches));
    }

    [TestMethod]
    public async Task Overwrite_CancelledDuringCopy_KeepsOldVersionIntact()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        for (var i = 0; i < 5; i++)
        {
            builder.File($"Content/Data/bulk{i}.uasset", new string('z', 8192));
        }

        var project = SingleProject(environment);
        var engine = environment.CreateEngine();
        var v1 = await RunAsync(engine, project);
        Assert.AreEqual(BackupOutcome.Succeeded, v1.Outcome, v1.Message);
        var before = ManifestStore.Read(v1.VersionPath!);
        Assert.IsNotNull(before);

        builder.File("Content/Data/bulk5.uasset", new string('q', 4096));
        var control = new OperationControl();

        var result = await RunAsync(engine, project, new BackupRunOptions { OverwriteVersionDirectory = v1.VersionName }, control, progress =>
        {
            if (progress.FilesCompleted >= 1)
            {
                control.Cancel();
            }
        });

        Assert.AreEqual(BackupOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(0, PartialDirectories(environment).Length);

        var after = ManifestStore.Read(v1.VersionPath!);
        Assert.IsNotNull(after, "the selected version must still exist");
        Assert.AreEqual(before!.CreatedUtc, after!.CreatedUtc, "the old version must not be replaced");

        var verify = await engine.VerifyAsync(TestEnvironment.DefaultProjectName, v1.VersionName!, null, CancellationToken.None);
        Assert.IsTrue(verify.IsValid, string.Join("; ", verify.Mismatches));
    }

    [TestMethod]
    public async Task Retention_DeletesOldVersions_ButNeverTheLatest()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = SingleProject(environment);
        var engine = environment.CreateEngine();

        var v1 = await RunAsync(engine, project);
        Assert.AreEqual(BackupOutcome.Succeeded, v1.Outcome, v1.Message);

        environment.Clock.Advance(TimeSpan.FromDays(100));
        var v2 = await RunAsync(engine, project, BackupRunOptions.Manual);
        Assert.AreEqual(BackupOutcome.Succeeded, v2.Outcome, v2.Message);

        Assert.IsFalse(Directory.Exists(v1.VersionPath!), "version older than retention must be deleted");
        Assert.IsTrue(Directory.Exists(v2.VersionPath!));

        var log = string.Join('\n', environment.Log.ReadTail(200));
        StringAssert.Contains(log, "retention.delete");
        StringAssert.Contains(log, "result=deleted");
    }

    [TestMethod]
    public async Task Retention_KeepsSingleOldVersionBecauseItIsTheLatest()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var engine = environment.CreateEngine();
        var v1 = await RunAsync(engine, SingleProject(environment));

        environment.Clock.Advance(TimeSpan.FromDays(200));
        var deleted = engine.ApplyRetention(TestEnvironment.DefaultProjectName);

        Assert.AreEqual(0, deleted.Count);
        Assert.IsTrue(Directory.Exists(v1.VersionPath!));
    }

    [TestMethod]
    public void CleanupStaleArtifacts_RemovesStalePartialAndOrphanOld()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var projectDirectory = environment.VersionsDirectory(TestEnvironment.DefaultProjectName);
        Directory.CreateDirectory(projectDirectory);

        var stalePartial = Path.Combine(projectDirectory, ".partial-stale0001");
        Directory.CreateDirectory(stalePartial);
        Directory.SetLastWriteTimeUtc(stalePartial, environment.Clock.UtcNow.UtcDateTime.AddDays(-3));

        var freshPartial = Path.Combine(projectDirectory, ".partial-fresh0002");
        Directory.CreateDirectory(freshPartial);

        var finalVersion = Path.Combine(projectDirectory, "MyGame_v1_09-12-2026");
        Directory.CreateDirectory(finalVersion);
        var orphanOld = Path.Combine(projectDirectory, "MyGame_v1_09-12-2026.old-abc123");
        Directory.CreateDirectory(orphanOld);

        var removed = environment.CreateEngine().CleanupStaleArtifacts(TestEnvironment.DefaultProjectName);

        Assert.IsFalse(Directory.Exists(stalePartial));
        Assert.IsTrue(Directory.Exists(freshPartial), "fresh partial directory must be kept");
        Assert.IsFalse(Directory.Exists(orphanOld));
        Assert.IsTrue(Directory.Exists(finalVersion));
        Assert.AreEqual(2, removed.Count);
        StringAssert.Contains(string.Join('\n', environment.Log.ReadTail(50)), "maintenance.cleanup");
    }

    [TestMethod]
    public async Task Verify_DetectsCorruptedFile()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var engine = environment.CreateEngine();
        var result = await RunAsync(engine, SingleProject(environment));
        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);

        var target = Path.Combine(result.VersionPath!, "Content", "Data", "asset.uasset");
        File.WriteAllText(target, "corrupted payload");

        var verify = await engine.VerifyAsync(TestEnvironment.DefaultProjectName, result.VersionName!, null, CancellationToken.None);

        Assert.IsFalse(verify.IsValid);
        Assert.IsTrue(verify.Mismatches.Any(m => m.Contains("asset.uasset", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task LongPathsBeyond260Characters_AreCopiedAndManifestIsReadable()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();

        var segments = string.Join("/", Enumerable.Range(0, 8).Select(i => $"level{i}xxxxxxxxxxxxxxxx"));
        var relative = $"Content/{segments}/deepasset.uasset";
        builder.File(relative, "deep payload");

        var sourcePath = Path.Combine(builder.Directory, relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.IsTrue(sourcePath.Length > 260, $"test path must exceed MAX_PATH, actual {sourcePath.Length}");

        var result = await RunAsync(environment.CreateEngine(), SingleProject(environment));

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        var manifest = ManifestStore.Read(result.VersionPath!);
        Assert.IsNotNull(manifest);
        Assert.IsTrue(manifest!.Files.Any(f => f.Path == relative), "deep file must be in the manifest");
        Assert.IsTrue(File.Exists(Path.Combine(result.VersionPath!, relative.Replace('/', Path.DirectorySeparatorChar))));
    }

    [TestMethod]
    public async Task CyrillicNameWithSpacesAndBrackets_Works()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject("Мой Проект (тест)");
        var project = environment.Scan().Single();
        var engine = environment.CreateEngine();

        var result = await RunAsync(engine, project);

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        StringAssert.Contains(result.VersionName!, "Мой Проект (тест)_v1_");
        Assert.IsTrue(Directory.Exists(result.VersionPath));

        var verify = await engine.VerifyAsync(project.Name, result.VersionName!, null, CancellationToken.None);
        Assert.IsTrue(verify.IsValid, string.Join("; ", verify.Mismatches));
        Assert.IsTrue(File.Exists(builder.ProjectFile));
    }

    [TestMethod]
    public async Task ProjectLock_BusyAndStaleTakeover()
    {
        using var environment = new TestEnvironment();
        var projectDirectory = Path.Combine(environment.ShareRoot, "LockedProject");
        Directory.CreateDirectory(projectDirectory);

        var first = ProjectLock.Acquire(projectDirectory, environment.Clock, environment.Log, staleHours: 2, machineName: "MACHINE-A", processId: 111);
        Assert.IsTrue(first.Acquired);
        Assert.IsNotNull(first.Lock);

        var second = ProjectLock.Acquire(projectDirectory, environment.Clock, environment.Log, staleHours: 2, machineName: "MACHINE-B", processId: 222);
        Assert.IsFalse(second.Acquired, "a fresh lock must block other processes");

        first.Lock!.Dispose();

        // A lock file from another machine, three hours old, must be taken over.
        var lockFile = Path.Combine(projectDirectory, ProjectLock.FileName);
        File.WriteAllText(lockFile, """{"processId":999,"machineName":"MACHINE-C","createdUtc":"2026-12-09T04:00:00+00:00"}""");
        File.SetLastWriteTimeUtc(lockFile, environment.Clock.UtcNow.UtcDateTime.AddHours(-3));

        var third = ProjectLock.Acquire(projectDirectory, environment.Clock, environment.Log, staleHours: 2, machineName: "MACHINE-B", processId: 333);
        Assert.IsTrue(third.Acquired);
        Assert.IsTrue(third.StaleTakenOver);
        third.Lock!.Dispose();
    }
}

[TestClass]
public sealed class AgentServiceTests
{
    [TestMethod]
    public async Task Refresh_ListsProjectsWithStatuses()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        var projects = await agent.RefreshAsync();

        Assert.AreEqual(1, projects.Count);
        Assert.AreEqual("Нет бэкапа", projects[0].Status);
        Assert.IsTrue(projects[0].NeedsBackup);
        Assert.IsNotNull(projects[0].LastModifiedUtc);
    }

    [TestMethod]
    public async Task ManualBackup_UpdatesProjectStatus()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        await agent.RefreshAsync();
        var result = await agent.BackupAsync(TestEnvironment.DefaultProjectName);

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        var projects = agent.Projects;
        Assert.AreEqual("Бэкап актуален", projects[0].Status);
        Assert.IsFalse(projects[0].NeedsBackup);
        Assert.AreEqual(1, projects[0].VersionCount);
    }

    [TestMethod]
    public async Task EditorRunning_StatusIsDeferred()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(777, "UnrealEditor.exe", builder.ProjectFile));

        await using var agent = environment.CreateAgent();
        var projects = await agent.RefreshAsync();

        Assert.AreEqual(1, projects.Count);
        Assert.AreEqual("Отложено: Unreal Editor запущен", projects[0].Status);
        Assert.IsTrue(projects[0].EditorRunning);
    }

    [TestMethod]
    public async Task ScheduledCycle_SkipsUnchangedProject()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        var first = await agent.RunCycleAsync();
        var second = await agent.RunCycleAsync();

        Assert.AreEqual(BackupOutcome.Succeeded, first.Single().Outcome);
        Assert.AreEqual(BackupOutcome.Unchanged, second.Single().Outcome);
    }

    [TestMethod]
    public async Task UpdateConfig_PersistsAndRescans()
    {
        using var environment = new TestEnvironment();
        var project = environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await agent.RefreshAsync();

        var updated = environment.Config.Clone();
        updated.ProjectRoots.Clear();
        updated.StaleDays = 30;

        await agent.UpdateConfigAsync(updated);

        Assert.AreEqual(30, environment.ConfigStore.Load().StaleDays);
        Assert.AreEqual(0, agent.Projects.Count);
        Assert.IsTrue(Directory.Exists(project.Directory));
    }

    [TestMethod]
    public async Task Status_ReportsPausedDuringOperation()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        for (var i = 0; i < 6; i++)
        {
            builder.File($"Content/Data/bulk{i}.uasset", new string('p', 4096));
        }

        await using var agent = environment.CreateAgent();
        await agent.RefreshAsync();

        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Drive the engine directly through the agent so the status snapshot is observable.
        var runTask = Task.Run(async () =>
        {
            var backup = agent.BackupAsync(TestEnvironment.DefaultProjectName);
            while (!started.Task.IsCompleted)
            {
                var status = agent.GetStatus();
                if (status.State == AgentState.Copying && status.Progress is not null)
                {
                    agent.Pause();
                    started.TrySetResult();
                }

                await Task.Yield();
            }

            var result = await backup;
            return result;
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var pausedStatus = agent.GetStatus();
        Assert.IsTrue(pausedStatus.Paused, "agent must report the paused state");
        Assert.AreEqual(AgentState.Copying, pausedStatus.State);

        agent.Resume();
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
    }
}
