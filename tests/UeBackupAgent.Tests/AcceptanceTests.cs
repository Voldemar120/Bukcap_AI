using System.Net.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Manifest;
using UeBackupAgent.Core.SingleInstance;
using UeBackupAgent.Core.Versions;
using UeBackupAgent.Tests.TestSupport;

namespace UeBackupAgent.Tests;

/// <summary>
/// Acceptance scenarios A1–A13 of the task. Every scenario runs against a temporary local folder
/// used as the "share"; no real network share is touched.
/// </summary>
[TestClass]
public sealed class AcceptanceTests
{
    private static DiscoveredProject Single(TestEnvironment environment)
        => environment.Scan().Single();

    private static string ExpectedVersion(TestEnvironment environment, int version, string project = TestEnvironment.DefaultProjectName)
        => VersionName.Create(
            project,
            version,
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(environment.Clock.UtcNow, TimeZoneInfo.Local).DateTime));

    private static string[] VersionDirectories(TestEnvironment environment, string project = TestEnvironment.DefaultProjectName)
    {
        var directory = environment.VersionsDirectory(project);
        return Directory.Exists(directory)
            ? Directory.GetDirectories(directory).Where(d => !Path.GetFileName(d).StartsWith(".partial-", StringComparison.OrdinalIgnoreCase)).ToArray()
            : Array.Empty<string>();
    }

    [TestMethod]
    public async Task A1_CleanProject_CreatesV1_AndSecondRunCreatesNothing()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = Single(environment);
        var engine = environment.CreateEngine();

        var first = await engine.RunAsync(project, BackupRunOptions.Scheduled, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Succeeded, first.Outcome, first.Message);
        Assert.AreEqual(1, first.Version);
        Assert.AreEqual(ExpectedVersion(environment, 1), first.VersionName);

        var manifest = ManifestStore.Read(first.VersionPath!, out var manifestError);
        Assert.IsNull(manifestError);
        Assert.IsNotNull(manifest);
        Assert.AreEqual(1, manifest!.Version);
        Assert.IsFalse(string.IsNullOrWhiteSpace(manifest.ProjectName));
        Assert.IsFalse(string.IsNullOrWhiteSpace(manifest.SourcePath));
        Assert.IsTrue(manifest.Files.Count > 0);
        Assert.IsTrue(manifest.Files.All(f => f.Sha256.Length == 64 && f.Size >= 0));
        Assert.AreEqual(BackupConsistency.Normal, manifest.Consistency);

        var second = await engine.RunAsync(project, BackupRunOptions.Scheduled, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Unchanged, second.Outcome, second.Message);
        Assert.AreEqual(1, VersionDirectories(environment).Length);
    }

    [TestMethod]
    public async Task A2_ContentChangeWithoutUprojectChange_CreatesV2()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = Single(environment);
        var engine = environment.CreateEngine();

        var v1 = await engine.RunAsync(project, BackupRunOptions.Scheduled, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Succeeded, v1.Outcome, v1.Message);

        var uprojectBefore = File.GetLastWriteTimeUtc(builder.ProjectFile);
        builder.File("Content/Data/asset.uasset", "changed content, same uproject");
        File.SetLastWriteTimeUtc(builder.ProjectFile, uprojectBefore);
        environment.Clock.Advance(TimeSpan.FromDays(8));

        var v2 = await engine.RunAsync(project, BackupRunOptions.Scheduled, null, null, CancellationToken.None);

        Assert.AreEqual(BackupOutcome.Succeeded, v2.Outcome, v2.Message);
        Assert.AreEqual(2, v2.Version);
        Assert.AreEqual(uprojectBefore, File.GetLastWriteTimeUtc(builder.ProjectFile));
        Assert.AreEqual(2, VersionDirectories(environment).Length);
    }

    [TestMethod]
    public async Task A3_EditorRunning_ProjectDeferred_NoTemporaryDirectory()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(31337, "UnrealEditor.exe", builder.ProjectFile));

        await using var agent = environment.CreateAgent();
        var projects = await agent.RefreshAsync();
        var result = await agent.BackupAsync(TestEnvironment.DefaultProjectName);

        Assert.AreEqual("Отложено: Unreal Editor запущен", projects.Single().Status);
        Assert.AreEqual(BackupOutcome.SkippedEditorRunning, result.Outcome);
        Assert.AreEqual(2, result.ExitCode);
        Assert.AreEqual(0, VersionDirectories(environment).Length);
        Assert.IsFalse(Directory.Exists(environment.VersionsDirectory(TestEnvironment.DefaultProjectName)));
    }

    [TestMethod]
    public async Task A4_ShareUnavailable_LogsError_NoPartial_AndAgentKeepsWorking()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        environment.Probe.Accessible = false;
        environment.Probe.Error = "\\\\server\\backup недоступна";

        await using var agent = environment.CreateAgent();
        await agent.RefreshAsync();

        var failed = await agent.BackupAsync(TestEnvironment.DefaultProjectName);

        Assert.AreEqual(BackupOutcome.NotPossible, failed.Outcome);
        Assert.AreEqual(2, failed.ExitCode);
        StringAssert.Contains(string.Join('\n', environment.Log.ReadTail(100)), "Шара недоступна");
        Assert.AreEqual(0, VersionDirectories(environment).Length);
        Assert.AreEqual(0, Directory.Exists(environment.VersionsDirectory(TestEnvironment.DefaultProjectName))
            ? Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName), ".partial-*").Length
            : 0);

        // The agent survives the failure and succeeds once the share is reachable again.
        environment.Probe.Accessible = true;
        var recovered = await agent.BackupAsync(TestEnvironment.DefaultProjectName);
        Assert.AreEqual(BackupOutcome.Succeeded, recovered.Outcome, recovered.Message);
        Assert.AreEqual(1, VersionDirectories(environment).Length);
    }

    [TestMethod]
    public async Task A5_OverwriteInterruptedDuringCopy_KeepsSelectedVersionVerifiable()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        for (var i = 0; i < 5; i++)
        {
            builder.File($"Content/Data/bulk{i}.uasset", new string('a', 8192));
        }

        var project = Single(environment);
        var engine = environment.CreateEngine();
        var v1 = await engine.RunAsync(project, BackupRunOptions.Manual, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Succeeded, v1.Outcome, v1.Message);

        var before = ManifestStore.Read(v1.VersionPath!);
        Assert.IsNotNull(before);

        builder.File("Content/Data/bulk5.uasset", "new payload");
        var control = new OperationControl();

        var interrupted = await engine.RunAsync(
            project,
            new BackupRunOptions { OverwriteVersionDirectory = v1.VersionName },
            control,
            progress =>
            {
                if (progress.FilesCompleted >= 1)
                {
                    control.Cancel();
                }
            },
            CancellationToken.None);

        Assert.AreEqual(BackupOutcome.Cancelled, interrupted.Outcome);

        var after = ManifestStore.Read(v1.VersionPath!);
        Assert.IsNotNull(after, "selected version must still exist");
        Assert.AreEqual(before!.CreatedUtc, after!.CreatedUtc, "old version must be untouched");
        Assert.AreEqual(0, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName), ".partial-*").Length);

        var verify = await engine.VerifyAsync(TestEnvironment.DefaultProjectName, v1.VersionName!, null, CancellationToken.None);
        Assert.IsTrue(verify.IsValid, string.Join("; ", verify.Mismatches));
    }

    [TestMethod]
    public async Task A6_SecondInstance_OpensFirstInterface_WithoutWritingVersions()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        await agent.RefreshAsync();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);

        var before = VersionDirectories(environment).Length;

        string? opened = null;
        var openedOk = SecondInstanceLauncher.TryOpenExistingInterface(
            environment.Paths,
            url => { opened = url; return true; },
            TimeSpan.FromSeconds(3));

        Assert.IsTrue(openedOk, "second instance must find and open the first interface");
        Assert.AreEqual(server.Url + "/", opened);
        Assert.AreEqual(before, VersionDirectories(environment).Length, "a second instance must not create versions");

        // Only the first instance answers: its token is the one in the protected session file.
        using var http = new HttpClient();
        using var health = await http.GetAsync("http://127.0.0.1:" + server.Port + "/api/health");
        Assert.IsTrue(health.IsSuccessStatusCode);
    }

    [TestMethod]
    public async Task A7_PauseStopsBytes_ResumeContinues_CancelRemovesTemporaryDirectory()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        for (var i = 0; i < 8; i++)
        {
            builder.File($"Content/Data/bulk{i}.uasset", new string('b', 8192));
        }

        var project = Single(environment);
        var engine = environment.CreateEngine();
        var control = new OperationControl();

        long bytesAtPause = -1;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var runTask = engine.RunAsync(project, BackupRunOptions.Manual, control, progress =>
        {
            if (progress.FilesCompleted >= 1 && bytesAtPause < 0)
            {
                bytesAtPause = progress.BytesCopied;
                control.Pause();
                paused.TrySetResult();
            }
        }, CancellationToken.None);

        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(250);
        Assert.IsFalse(runTask.IsCompleted, "copying must be stopped while paused");

        control.Resume();
        var resumed = await runTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.AreEqual(BackupOutcome.Succeeded, resumed.Outcome, resumed.Message);
        var manifest = ManifestStore.Read(resumed.VersionPath!);
        Assert.IsNotNull(manifest);
        Assert.IsTrue(bytesAtPause < manifest!.TotalBytes, "pause must happen before the copy completes");

        // Cancel path on an independent run.
        var cancelControl = new OperationControl();
        var cancelled = await engine.RunAsync(project, BackupRunOptions.Manual, cancelControl, progress =>
        {
            if (progress.FilesCompleted >= 1)
            {
                cancelControl.Cancel();
            }
        }, CancellationToken.None);

        Assert.AreEqual(BackupOutcome.Cancelled, cancelled.Outcome);
        Assert.AreEqual(0, Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName), ".partial-*").Length);
    }

    [TestMethod]
    public async Task A8_VersionOlderThanRetention_IsDeleted_LatestKept_BothLogged()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = Single(environment);
        var engine = environment.CreateEngine();

        var v1 = await engine.RunAsync(project, BackupRunOptions.Manual, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Succeeded, v1.Outcome, v1.Message);

        environment.Clock.Advance(TimeSpan.FromDays(100));
        var v2 = await engine.RunAsync(project, BackupRunOptions.Manual, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Succeeded, v2.Outcome, v2.Message);

        Assert.IsFalse(Directory.Exists(v1.VersionPath!), "version older than 90 days must be deleted");
        Assert.IsTrue(Directory.Exists(v2.VersionPath!), "the latest version must never be deleted");

        var log = string.Join('\n', environment.Log.ReadTail(200));
        StringAssert.Contains(log, "result=deleting");
        StringAssert.Contains(log, "result=deleted");
        StringAssert.Contains(log, v1.VersionName!);
    }

    [TestMethod]
    public async Task A9_PathLongerThan260Characters_CopiesAndManifestIsReadable()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();

        var relative = "Content/" + string.Join("/", Enumerable.Range(0, 8).Select(i => $"deep{i}xxxxxxxxxxxxxxxx")) + "/deepasset.uasset";
        builder.File(relative, "deep");

        var source = Path.Combine(builder.Directory, relative.Replace('/', Path.DirectorySeparatorChar));
        Assert.IsTrue(source.Length > 260, $"path must exceed MAX_PATH, actual {source.Length}");

        var result = await environment.CreateEngine().RunAsync(Single(environment), BackupRunOptions.Manual, null, null, CancellationToken.None);

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        var manifest = ManifestStore.Read(result.VersionPath!);
        Assert.IsNotNull(manifest, "manifest must be readable for long paths");
        Assert.IsTrue(manifest!.Files.Any(f => f.Path == relative));
    }

    [TestMethod]
    public async Task A10_CyrillicAndSpacesInName_ProducesValidVersionName()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject("Мой Проект (тест)");
        var project = Single(environment);
        var engine = environment.CreateEngine();

        var result = await engine.RunAsync(project, BackupRunOptions.Manual, null, null, CancellationToken.None);

        Assert.AreEqual(BackupOutcome.Succeeded, result.Outcome, result.Message);
        Assert.AreEqual("Мой Проект (тест)_v1_" + ResultDate(environment), result.VersionName);
        Assert.IsTrue(Directory.Exists(result.VersionPath));

        var verify = await engine.VerifyAsync(project.Name, result.VersionName!, null, CancellationToken.None);
        Assert.IsTrue(verify.IsValid, string.Join("; ", verify.Mismatches));
    }

    [TestMethod]
    public async Task A11_CliCreate_WorksWithAndWithoutRunningApplication()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        var output = new StringWriter();
        var error = new StringWriter();
        var cli = environment.CreateCli();

        var withoutApp = await cli.RunAsync(new[] { "backup", "create", "MyGame" }, output, error);
        Assert.AreEqual(0, withoutApp, "autonomous CLI must return 0: " + error);

        // Start the application host and repeat: the CLI now goes through the loopback API.
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);

        var second = new StringWriter();
        var secondError = new StringWriter();
        var withApp = await cli.RunAsync(new[] { "backup", "create", "MyGame" }, second, secondError);

        Assert.AreEqual(0, withApp, "CLI through the running application must return 0: " + secondError);
        Assert.AreEqual(2, VersionDirectories(environment).Length);
        StringAssert.Contains(second.ToString(), "OK:");
    }

    [TestMethod]
    public async Task A12_InsufficientFreeSpace_DoesNotStartCopying_ReturnsTwo()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        environment.Probe.FreeBytes = 1;

        var error = new StringWriter();
        var code = await environment.CreateCli().RunAsync(new[] { "backup", "create", "MyGame" }, new StringWriter(), error);

        Assert.AreEqual(2, code);
        StringAssert.Contains(error.ToString(), "Недостаточно");
        Assert.AreEqual(0, VersionDirectories(environment).Length);
        Assert.AreEqual(0, Directory.Exists(environment.VersionsDirectory(TestEnvironment.DefaultProjectName))
            ? Directory.GetDirectories(environment.VersionsDirectory(TestEnvironment.DefaultProjectName), ".partial-*").Length
            : 0);
    }

    [TestMethod]
    public async Task A13_ForceWhileEditorRuns_CreatesInconsistentVersion_VerifyWarns_DeletionNotBlocked()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(555, "UnrealEditor.exe", builder.ProjectFile));

        var output = new StringWriter();
        var error = new StringWriter();
        var code = await environment.CreateCli().RunAsync(new[] { "backup", "create", "MyGame", "--force" }, output, error);

        Assert.AreEqual(0, code, error.ToString());

        var versionDirectory = VersionDirectories(environment).Single();
        var manifest = ManifestStore.Read(versionDirectory);
        Assert.IsNotNull(manifest);
        Assert.AreEqual(BackupConsistency.UnrealEditorRunning, manifest!.Consistency);

        var verifyOutput = new StringWriter();
        var verifyError = new StringWriter();
        var verifyCode = await environment.CreateCli().RunAsync(
            new[] { "backup", "verify", "MyGame", Path.GetFileName(versionDirectory) },
            verifyOutput,
            verifyError);

        Assert.AreEqual(0, verifyCode, "verify must return 0 for an inconsistent but intact version");
        StringAssert.Contains(verifyOutput.ToString(), "Предупреждение");

        // The inconsistent version is not protected from retention deletion: a newer normal
        // version replaces it once it ages out.
        var engine = environment.CreateEngine();
        environment.Clock.Advance(TimeSpan.FromDays(100));
        environment.ProcessQuery.Processes.Clear();
        var v2 = await engine.RunAsync(Single(environment), BackupRunOptions.Manual, null, null, CancellationToken.None);
        Assert.AreEqual(BackupOutcome.Succeeded, v2.Outcome, v2.Message);

        Assert.IsFalse(Directory.Exists(versionDirectory), "an inconsistent version must still be deletable by retention");
        Assert.IsTrue(Directory.Exists(v2.VersionPath!));
    }

    private static string ResultDate(TestEnvironment environment)
        => TimeZoneInfo.ConvertTime(environment.Clock.UtcNow, TimeZoneInfo.Local).ToString("dd-MM-yyyy");
}
