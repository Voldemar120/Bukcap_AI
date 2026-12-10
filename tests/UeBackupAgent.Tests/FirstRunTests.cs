using Microsoft.VisualStudio.TestTools.UnitTesting;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Tests.TestSupport;

namespace UeBackupAgent.Tests;

/// <summary>
/// First-run behaviour: a clean installation has no settings at all. The application must start,
/// serve the interface and explain what to configure instead of crashing.
/// </summary>
[TestClass]
public sealed class FirstRunTests
{
    private static TestEnvironment WithoutShare()
        => new(config => config.ShareRoot = string.Empty);

    [TestMethod]
    public async Task Engine_WithNoShareConfigured_DoesNotThrow_AndReportsNotPossible()
    {
        using var environment = WithoutShare();
        environment.CreateProject();

        var engine = environment.CreateEngine(); // must not throw on a fresh install
        var result = await engine.RunAsync(
            environment.Scan().Single(),
            BackupRunOptions.Manual,
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(BackupOutcome.NotPossible, result.Outcome);
        Assert.AreEqual(2, result.ExitCode);
        StringAssert.Contains(result.Message, "каталог бэкапов");
    }

    [TestMethod]
    public async Task VerifyAndMaintenance_WithoutShare_ReturnEmptyResultsInsteadOfThrowing()
    {
        using var environment = WithoutShare();
        var engine = environment.CreateEngine();

        var verify = await engine.VerifyAsync("MyGame", "MyGame_v1_09-12-2026", null, CancellationToken.None);

        Assert.IsFalse(verify.IsValid);
        Assert.AreEqual(0, engine.ApplyRetention("MyGame").Count);
        Assert.AreEqual(0, engine.CleanupStaleArtifacts("MyGame").Count);
    }

    [TestMethod]
    public async Task AgentService_StartsWithNoConfiguration_AndExplainsMissingShare()
    {
        using var environment = WithoutShare();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        var projects = await agent.RefreshAsync();

        Assert.AreEqual(1, projects.Count);
        Assert.AreEqual("Каталог бэкапов не настроен", projects[0].Status);
        Assert.IsNotNull(agent.GetStatus());
        Assert.AreEqual(0, agent.ListVersions("MyGame").Count);
    }

    [TestMethod]
    public async Task AgentRuntime_FirstStart_CreatesDataAndLogFolders()
    {
        using var environment = new TestEnvironment();
        var paths = new AppPaths(
            Path.Combine(environment.Root, "fresh-data"),
            Path.Combine(environment.Root, "fresh-logs"));

        // No config.json at all: exactly the first start on a new machine.
        await using var runtime = AgentRuntime.Create(
            paths,
            environment.Clock,
            environment.Notifier,
            environment.Delay,
            environment.Probe,
            environment.ProcessQuery);

        Assert.IsNotNull(runtime.Agent);
        Assert.IsTrue(Directory.Exists(paths.DataRoot));
        Assert.IsTrue(Directory.Exists(paths.LogRoot));
        Assert.IsNull(runtime.ConfigError);

        var projects = await runtime.Agent.RefreshAsync();
        Assert.AreEqual(0, projects.Count);
    }

    [TestMethod]
    public async Task AgentRuntime_WithUnreadableConfig_StartsAndExposesConfigError()
    {
        using var environment = new TestEnvironment();
        var paths = new AppPaths(
            Path.Combine(environment.Root, "broken-data"),
            Path.Combine(environment.Root, "broken-logs"));
        Directory.CreateDirectory(paths.DataRoot);
        File.WriteAllText(paths.ConfigPath, "{ not a config }");

        await using var runtime = AgentRuntime.Create(
            paths,
            environment.Clock,
            environment.Notifier,
            environment.Delay,
            environment.Probe,
            environment.ProcessQuery);

        Assert.IsNotNull(runtime.ConfigError);
        Assert.IsNotNull(runtime.Agent);
    }
}
