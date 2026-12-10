using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Change;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Discovery;
using UeBackupAgent.Core.Inclusion;
using UeBackupAgent.Core.Manifest;
using UeBackupAgent.Core.Storage;
using UeBackupAgent.Core.Versions;
using UeBackupAgent.Tests.TestSupport;

namespace UeBackupAgent.Tests;

[TestClass]
public sealed class ConfigTests
{
    [TestMethod]
    public void Defaults_MatchDecisionTable()
    {
        var config = AppConfig.CreateDefault();

        Assert.AreEqual(6, config.IntervalHours);
        Assert.AreEqual(7, config.StaleDays);
        Assert.AreEqual(90, config.RetentionDays);
        Assert.AreEqual(3, config.MaxScanDepth);
        Assert.AreEqual(5089, config.Port);
        Assert.AreEqual(AppConfig.CurrentSchemaVersion, config.SchemaVersion);
    }

    [TestMethod]
    public void Validate_AcceptsValidConfig()
    {
        using var environment = new TestEnvironment();
        Assert.IsTrue(environment.Config.Validate().IsValid, environment.Config.Validate().Summary);
    }

    [TestMethod]
    public void Validate_RejectsOutOfRangeValues()
    {
        var config = AppConfig.CreateDefault();
        config.ShareRoot = @"C:\backup";
        config.IntervalHours = 0;
        config.StaleDays = 400;
        config.RetentionDays = 0;
        config.MaxScanDepth = 99;
        config.Port = 80;

        var result = config.Validate();

        Assert.IsFalse(result.IsValid);
        Assert.AreEqual(5, result.Errors.Count);
    }

    [TestMethod]
    public void Validate_RejectsRelativeShareAndTraversal()
    {
        var config = AppConfig.CreateDefault();
        config.ShareRoot = @"..\relative";
        config.ProjectRoots.Add("relative-root");

        var result = config.Validate();

        Assert.IsFalse(result.IsValid);
        Assert.IsTrue(result.Errors.Any(e => e.Contains("абсолютным", StringComparison.Ordinal)));
        Assert.IsTrue(result.Errors.Any(e => e.Contains("..", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void SaveAndLoad_RoundTripsWithoutLeavingTempFiles()
    {
        using var environment = new TestEnvironment();
        var store = new ConfigStore(environment.Paths.ConfigPath);

        environment.Config.ProjectRoots.Add(Path.Combine(environment.Root, "second"));
        environment.Config.ExcludedPlugins.Add("ThirdParty");
        store.Save(environment.Config);

        var loaded = store.Load();

        Assert.AreEqual(2, loaded.ProjectRoots.Count);
        Assert.AreEqual("ThirdParty", loaded.ExcludedPlugins.Single());
        Assert.AreEqual(environment.Config.ShareRoot, loaded.ShareRoot);
        Assert.AreEqual(1, Directory.GetFiles(environment.DataRoot).Length, "atomic write must not leave temp files");
    }

    [TestMethod]
    public void Export_DoesNotContainSecrets()
    {
        using var environment = new TestEnvironment();
        environment.Config.ShareUser = "domain\\user";

        var json = ConfigStore.Export(environment.Config).ToLowerInvariant();

        Assert.IsFalse(json.Contains("password", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("secret", StringComparison.Ordinal));
        Assert.IsFalse(json.Contains("token", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Import_AcceptsExportedDocument()
    {
        using var environment = new TestEnvironment();
        var store = new ConfigStore(environment.Paths.ConfigPath);
        var json = ConfigStore.Export(environment.Config);

        var imported = store.Import(json);

        Assert.AreEqual(environment.Config.ShareRoot, imported.ShareRoot);
        Assert.IsTrue(imported.Validate().IsValid);
    }

    [TestMethod]
    public void Import_RejectsUnknownField()
    {
        using var environment = new TestEnvironment();
        var store = new ConfigStore(environment.Paths.ConfigPath);
        var document = JsonSerializer.Serialize(new { shareRoot = environment.ShareRoot, unexpected = 1 });

        var exception = Assert.ThrowsExactly<ConfigException>(() => store.Import(document));
        StringAssert.Contains(exception.Message, "unexpected");
    }

    [TestMethod]
    public void Import_RejectsWrongTypes()
    {
        using var environment = new TestEnvironment();
        var store = new ConfigStore(environment.Paths.ConfigPath);

        Assert.ThrowsExactly<ConfigException>(() => store.Import("{\"shareRoot\": 42}"));
        Assert.ThrowsExactly<ConfigException>(() => store.Import("{\"projectRoots\": \"C:\\\\one\"}"));
        Assert.ThrowsExactly<ConfigException>(() => store.Import("[]"));
        Assert.ThrowsExactly<ConfigException>(() => store.Import("not json"));
    }

    [TestMethod]
    public void Import_RejectsInvalidValues()
    {
        using var environment = new TestEnvironment();
        var store = new ConfigStore(environment.Paths.ConfigPath);
        var document = JsonSerializer.Serialize(new { shareRoot = environment.ShareRoot, port = 1 });

        Assert.ThrowsExactly<ConfigException>(() => store.Import(document));
    }
}

[TestClass]
public sealed class AtomicFileTests
{
    [TestMethod]
    public void Write_OverwritesExistingFile_WithoutLeavingTemporaryFiles()
    {
        using var environment = new TestEnvironment();
        var path = Path.Combine(environment.Root, "nested", "file.txt");

        AtomicFile.WriteAllText(path, "first", new System.Text.UTF8Encoding(false));
        AtomicFile.WriteAllText(path, "second", new System.Text.UTF8Encoding(false));

        Assert.AreEqual("second", File.ReadAllText(path));
        Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Length);
    }
}

[TestClass]
public sealed class AppPathsTests
{
    [TestMethod]
    public void Default_DataAndLogsLiveInApplicationRoot()
    {
        var previousData = Environment.GetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable);
        var previousLogs = Environment.GetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable, null);
            Environment.SetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable, null);

            var paths = AppPaths.CreateDefault();
            var root = AppPaths.ResolveApplicationRoot();

            Assert.AreEqual(Path.Combine(root, "data"), paths.DataRoot);
            Assert.AreEqual(Path.Combine(root, "logs"), paths.LogRoot);
            Assert.IsTrue(root.Length > 0);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable, previousData);
            Environment.SetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable, previousLogs);
        }
    }

    [TestMethod]
    public void Default_RespectsEnvironmentOverrides()
    {
        var previousData = Environment.GetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable);
        var previousLogs = Environment.GetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable);
        try
        {
            using var environment = new TestEnvironment();
            var dataRoot = Path.Combine(environment.Root, "custom-data");
            var logRoot = Path.Combine(environment.Root, "custom-logs");

            Environment.SetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable, dataRoot);
            Environment.SetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable, logRoot);

            var paths = AppPaths.CreateDefault();

            Assert.AreEqual(Path.GetFullPath(dataRoot), paths.DataRoot);
            Assert.AreEqual(Path.GetFullPath(logRoot), paths.LogRoot);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataRootEnvironmentVariable, previousData);
            Environment.SetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable, previousLogs);
        }
    }

    [TestMethod]
    public void EnsureDirectories_CreatesWritableFoldersWithoutLeftovers()
    {
        using var environment = new TestEnvironment();
        var paths = new AppPaths(Path.Combine(environment.Root, "probe-data"), Path.Combine(environment.Root, "probe-logs"));

        paths.EnsureDirectories();

        Assert.IsTrue(Directory.Exists(paths.DataRoot));
        Assert.IsTrue(Directory.Exists(paths.LogRoot));
        Assert.AreEqual(0, Directory.GetFiles(paths.DataRoot).Length);
        Assert.AreEqual(0, Directory.GetFiles(paths.LogRoot).Length);
    }
}

[TestClass]
public sealed class SecretStoreTests
{
    [TestMethod]
    public void Dpapi_RoundTripsAndClears()
    {
        using var environment = new TestEnvironment();
        var store = new SecretStore(environment.Paths.SecretsPath);

        Assert.IsFalse(store.HasSharePassword());

        store.SetSharePassword("P@ssw0rd!");
        Assert.AreEqual("P@ssw0rd!", store.GetSharePassword());
        Assert.IsTrue(store.HasSharePassword());

        var raw = File.ReadAllText(environment.Paths.SecretsPath);
        Assert.IsFalse(raw.Contains("P@ssw0rd!", StringComparison.Ordinal), "secret must be DPAPI-protected on disk");

        store.Clear();
        Assert.IsFalse(store.HasSharePassword());
    }
}

[TestClass]
public sealed class AgentLogTests
{
    [TestMethod]
    public void Write_ContainsAllRequiredFields()
    {
        using var environment = new TestEnvironment();
        environment.Log.Info("backup.create", "версия создана", project: "MyGame", version: "MyGame_v1_09-12-2026", path: @"C:\share", durationMs: 42, result: "success");

        var line = environment.Log.ReadTail(10).Single();

        StringAssert.Contains(line, "op=backup.create");
        StringAssert.Contains(line, "project=MyGame");
        StringAssert.Contains(line, "version=MyGame_v1_09-12-2026");
        StringAssert.Contains(line, "durationMs=42");
        StringAssert.Contains(line, "result=success");
        StringAssert.Contains(line, "path=C:\\share");
        StringAssert.Contains(line, "level=INFO");
    }

    [TestMethod]
    public void Write_RedactsSecrets()
    {
        using var environment = new TestEnvironment();
        environment.Log.Info("auth", "password=SuperSecret token=abc123 secret: TopSecret");

        var line = environment.Log.ReadTail(10).Single();

        Assert.IsFalse(line.Contains("SuperSecret", StringComparison.Ordinal));
        Assert.IsFalse(line.Contains("abc123", StringComparison.Ordinal));
        Assert.IsFalse(line.Contains("TopSecret", StringComparison.Ordinal));
        StringAssert.Contains(line, "password=***");
    }

    [TestMethod]
    public void ReadTail_ReturnsLastLines()
    {
        using var environment = new TestEnvironment();
        for (var i = 0; i < 20; i++)
        {
            environment.Log.Info("test", $"line {i}");
        }

        var tail = environment.Log.ReadTail(5);

        Assert.AreEqual(5, tail.Count);
        StringAssert.Contains(tail[^1], "line 19");
    }

    [TestMethod]
    public void PruneExpired_RemovesOnlyOldFiles()
    {
        using var environment = new TestEnvironment();
        environment.Clock.UtcNow = new DateTimeOffset(2026, 12, 9, 7, 0, 0, TimeSpan.Zero);
        environment.Log.Info("test", "today");

        var logDirectory = environment.LogRoot;
        Directory.CreateDirectory(logDirectory);
        var oldFile = Path.Combine(logDirectory, "ue-backup-agent-2026-01-01.log");
        File.WriteAllText(oldFile, "old");

        var removed = environment.Log.PruneExpired();

        Assert.AreEqual(1, removed.Count);
        Assert.IsFalse(File.Exists(oldFile));
        Assert.AreEqual(1, Directory.GetFiles(logDirectory, "*.log").Length);
    }
}

[TestClass]
public sealed class ProjectScannerTests
{
    [TestMethod]
    public void FindsProjects_UpToMaxDepth()
    {
        using var environment = new TestEnvironment();
        environment.Config.MaxScanDepth = 3;

        new ProjectBuilder(environment, "Shallow");
        new ProjectBuilder(environment, "Deep", Path.Combine(environment.ProjectsRoot, "a", "b"));

        var scanner = new ProjectScanner(environment.Config, environment.Log);
        var projects = scanner.Scan();

        CollectionAssert.AreEquivalent(new[] { "Shallow", "Deep" }, projects.Select(p => p.Name).ToArray());
    }

    [TestMethod]
    public void DoesNotFindProjectBeyondMaxDepth()
    {
        using var environment = new TestEnvironment();
        environment.Config.MaxScanDepth = 1;

        new ProjectBuilder(environment, "Near", environment.ProjectsRoot);
        var tooDeep = Path.Combine(environment.ProjectsRoot, "one", "two");
        Directory.CreateDirectory(tooDeep);
        new ProjectBuilder(environment, "TooDeep", tooDeep);

        var scanner = new ProjectScanner(environment.Config, environment.Log);
        var projects = scanner.Scan();

        CollectionAssert.AreEquivalent(new[] { "Near" }, projects.Select(p => p.Name).ToArray());
    }

    [TestMethod]
    public void SkipsExcludedDirectories()
    {
        using var environment = new TestEnvironment();

        new ProjectBuilder(environment, "Hidden", Path.Combine(environment.ProjectsRoot, "Saved"));
        new ProjectBuilder(environment, "Visible");

        var scanner = new ProjectScanner(environment.Config, environment.Log);
        var projects = scanner.Scan();

        CollectionAssert.AreEquivalent(new[] { "Visible" }, projects.Select(p => p.Name).ToArray());
    }

    [TestMethod]
    public void DuplicateNames_GetDeterministicSuffix()
    {
        using var environment = new TestEnvironment();
        new ProjectBuilder(environment, "Same", Path.Combine(environment.ProjectsRoot, "Alpha"));
        new ProjectBuilder(environment, "Same", Path.Combine(environment.ProjectsRoot, "Beta"));

        var scanner = new ProjectScanner(environment.Config, environment.Log);
        var first = scanner.Scan();
        var second = scanner.Scan();

        Assert.AreEqual(2, first.Count);
        var names = first.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.AreEqual("Same", names[0]);
        StringAssert.StartsWith(names[1], "Same_");
        Assert.AreEqual(8, names[1].Length - "Same_".Length);

        // Deterministic across runs.
        CollectionAssert.AreEquivalent(first.Select(p => p.Name).ToArray(), second.Select(p => p.Name).ToArray());
        Assert.IsTrue(first.Single(p => p.Name.StartsWith("Same_", StringComparison.Ordinal)).HasNameCollision);
    }

    [TestMethod]
    public void MissingRoot_IsIgnored()
    {
        using var environment = new TestEnvironment();
        environment.Config.ProjectRoots.Add(Path.Combine(environment.Root, "missing"));

        var scanner = new ProjectScanner(environment.Config, environment.Log);
        var projects = scanner.Scan();

        Assert.AreEqual(0, projects.Count);
    }

    [TestMethod]
    public void NoRoots_ReturnsEmpty()
    {
        using var environment = new TestEnvironment();
        environment.Config.ProjectRoots.Clear();

        Assert.AreEqual(0, new ProjectScanner(environment.Config, environment.Log).Scan().Count);
    }
}

[TestClass]
public sealed class InclusionRulesTests
{
    private static InclusionPlan BuildPlan(TestEnvironment environment, DiscoveredProject project)
        => new InclusionRules(environment.Config).BuildPlan(project);

    [TestMethod]
    public void IncludesOnlyProjectTrees()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        builder.File("Content/Maps/map.umap", "map");
        builder.File("Other/ignored.txt", "ignored");
        builder.File("Saved/ignored.sav", "ignored");
        builder.File("Intermediate/ignored.bin", "ignored");
        builder.File("Build/ignored.bin", "ignored");
        builder.File("Binaries/ignored.dll", "ignored");
        builder.File("DerivedDataCache/x.ddc", "ignored");
        builder.File(".git/HEAD", "ref");
        builder.File(".uprojectdirs", "Plugins");

        var project = environment.Scan().Single();
        var plan = BuildPlan(environment, project);
        var paths = plan.Files.Select(f => f.RelativePath).ToList();

        Assert.IsTrue(paths.Contains("MyGame.uproject"));
        Assert.IsTrue(paths.Contains(".uprojectdirs"));
        Assert.IsTrue(paths.Contains("Content/Maps/map.umap"));
        Assert.IsTrue(paths.Contains("Config/DefaultEngine.ini"));
        Assert.IsTrue(paths.Contains("Source/Primary/Module.cpp"));
        Assert.IsTrue(paths.Contains("Content/Data/asset.uasset"));

        Assert.IsFalse(paths.Any(p => p.StartsWith("Other/", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.StartsWith("Saved/", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.StartsWith("Intermediate/", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.StartsWith("Build/", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.StartsWith("Binaries/", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.StartsWith("DerivedDataCache/", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.StartsWith(".git/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void IncludesOwnPlugins_ExcludesMarketplaceAndConfigured()
    {
        using var environment = new TestEnvironment();
        environment.Config.ExcludedPlugins.Add("SkipMe");

        var builder = environment.CreateProject();
        builder.Plugin("OwnPlugin");
        builder.Plugin("MarketPlugin", marketplaceUrl: "https://www.unrealengine.com/marketplace/x");
        builder.Plugin("SkipMe");

        var project = environment.Scan().Single();
        var plan = BuildPlan(environment, project);
        var paths = plan.Files.Select(f => f.RelativePath).ToList();

        Assert.IsTrue(paths.Contains("Plugins/OwnPlugin/OwnPlugin.uplugin"));
        Assert.IsTrue(paths.Contains("Plugins/OwnPlugin/Source.cpp"));
        Assert.IsFalse(paths.Any(p => p.Contains("MarketPlugin", StringComparison.Ordinal)));
        Assert.IsFalse(paths.Any(p => p.Contains("SkipMe", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void NestedPlugin_IsIncludedOnce()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        builder.Plugin("OwnPlugin");
        builder.NestedPlugin("OwnPlugin", "NestedPlugin");

        var project = environment.Scan().Single();
        var plan = BuildPlan(environment, project);
        var paths = plan.Files.Select(f => f.RelativePath).ToList();

        Assert.AreEqual(1, paths.Count(p => p.Equals("Plugins/OwnPlugin/OwnPlugin.uplugin", StringComparison.OrdinalIgnoreCase)));
        Assert.AreEqual(1, paths.Count(p => p.EndsWith("NestedPlugin.uplugin", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void EmptyUplugin_IsOwnPlugin()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        builder.Plugin("LocalPlugin");
        var path = Path.Combine(builder.Directory, "Plugins", "LocalPlugin", "LocalPlugin.uplugin");
        File.WriteAllText(path, "{ \"FileVersion\": 3, \"MarketplaceURL\": \"\" }");

        var project = environment.Scan().Single();

        Assert.IsTrue(BuildPlan(environment, project).Files.Any(f => f.RelativePath.Contains("LocalPlugin.uplugin", StringComparison.Ordinal)));
    }
}

[TestClass]
public sealed class ManifestTests
{
    [TestMethod]
    public void RoundTripsAndRecomputesTotals()
    {
        using var environment = new TestEnvironment();
        var directory = Path.Combine(environment.Root, "v1");
        Directory.CreateDirectory(directory);

        var manifest = new BackupManifest
        {
            Version = 1,
            CreatedUtc = DateTimeOffset.UtcNow,
            SourcePath = @"C:\projects\MyGame",
            ProjectName = "MyGame",
            Files =
            {
                new ManifestFileEntry { Path = "Content/a.uasset", Size = 10, MtimeUtc = DateTimeOffset.UtcNow, Sha256 = new string('a', 64) },
                new ManifestFileEntry { Path = "MyGame.uproject", Size = 20, MtimeUtc = DateTimeOffset.UtcNow, Sha256 = new string('b', 64) },
            },
        };

        ManifestStore.Write(directory, manifest);
        var read = ManifestStore.Read(directory, out var error);

        Assert.IsNull(error);
        Assert.IsNotNull(read);
        Assert.AreEqual(1, read!.Version);
        Assert.AreEqual(2, read.FileCount);
        Assert.AreEqual(30, read.TotalBytes);
        Assert.AreEqual(BackupConsistency.Normal, read.Consistency);
    }

    [TestMethod]
    public void RejectsUnknownConsistency()
    {
        using var environment = new TestEnvironment();
        var directory = Path.Combine(environment.Root, "bad");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "manifest.json"), "{ \"schemaVersion\": 1, \"version\": 1, \"consistency\": \"oops\", \"files\": [] }");

        var read = ManifestStore.Read(directory, out var error);

        Assert.IsNull(read);
        StringAssert.Contains(error!, "consistency");
    }

    [TestMethod]
    public void MissingManifest_ReturnsNull()
    {
        using var environment = new TestEnvironment();
        var directory = Path.Combine(environment.Root, "empty");
        Directory.CreateDirectory(directory);

        Assert.IsNull(ManifestStore.Read(directory, out var error));
        Assert.IsNotNull(error);
    }
}

[TestClass]
public sealed class VersionNameTests
{
    [TestMethod]
    public void UsesDayMonthYear()
    {
        Assert.AreEqual("MyGame_v1_09-12-2026", VersionName.Create("MyGame", 1, new DateOnly(2026, 12, 9)));
        Assert.AreEqual("MyGame_v12_01-01-2027", VersionName.Create("MyGame", 12, new DateOnly(2027, 1, 1)));
    }

    [TestMethod]
    public void ReplacesInvalidWindowsCharacters()
    {
        var name = VersionName.Create("My:Game?*", 2, new DateOnly(2026, 12, 9));

        Assert.IsFalse(name.IndexOfAny(new[] { ':', '?', '*' }) >= 0);
        StringAssert.Contains(name, "_v2_09-12-2026");
    }

    [TestMethod]
    public void LimitsNameToOneHundredCharacters()
    {
        var name = VersionName.Create(new string('x', 150), 12345, new DateOnly(2026, 12, 9));

        Assert.IsTrue(name.Length <= 100, $"actual length {name.Length}");
        StringAssert.EndsWith(name, "_v12345_09-12-2026");
    }

    [TestMethod]
    public void ParsesVersionNumber()
    {
        Assert.AreEqual(12, VersionName.TryParseVersionNumber("MyGame_v12_09-12-2026"));
        Assert.AreEqual(3, VersionName.TryParseVersionNumber("Project_v3_01-01-2027"));
        Assert.IsNull(VersionName.TryParseVersionNumber("MyGame"));
        Assert.IsNull(VersionName.TryParseVersionNumber(null));
    }
}

[TestClass]
public sealed class ChangeDetectorTests
{
    private static BackupManifest ManifestFrom(InclusionPlan plan, DateTimeOffset created)
        => new()
        {
            Version = 1,
            CreatedUtc = created,
            ProjectName = "MyGame",
            SourcePath = "source",
            Directories = plan.Directories.ToList(),
            Files = plan.Files.Select(f => new ManifestFileEntry
            {
                Path = f.RelativePath,
                Size = f.Size,
                MtimeUtc = f.LastWriteUtc,
                Sha256 = new string('0', 64),
            }).ToList(),
        };

    [TestMethod]
    public void NewProject_HasChanges()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = environment.Scan().Single();
        var plan = new InclusionRules(environment.Config).BuildPlan(project);

        var changes = ChangeDetector.Analyze(plan, null);

        Assert.IsTrue(changes.HasChanges);
        Assert.AreEqual(plan.Files.Count, changes.Added.Count);
    }

    [TestMethod]
    public void IdenticalProject_HasNoChanges()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var project = environment.Scan().Single();
        var rules = new InclusionRules(environment.Config);

        var first = rules.BuildPlan(project);
        var manifest = ManifestFrom(first, DateTimeOffset.UtcNow);
        var second = rules.BuildPlan(project);

        Assert.IsFalse(ChangeDetector.HasChanges(second, manifest));
    }

    [TestMethod]
    public void ChangedContent_WithoutUprojectChange_IsDetected()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = environment.Scan().Single();
        var rules = new InclusionRules(environment.Config);

        var plan = rules.BuildPlan(project);
        var manifest = ManifestFrom(plan, DateTimeOffset.UtcNow);

        // .uproject is untouched: only a Content file changes.
        var content = Path.Combine(builder.Directory, "Content", "Data", "asset.uasset");
        File.WriteAllText(content, "asset-changed-with-different-size");
        File.SetLastWriteTimeUtc(content, DateTime.UtcNow.AddMinutes(5));

        var after = rules.BuildPlan(project);
        var changes = ChangeDetector.Analyze(after, manifest);

        Assert.IsTrue(changes.HasChanges);
        CollectionAssert.Contains(changes.Modified.ToList(), "Content/Data/asset.uasset");
    }

    [TestMethod]
    public void AddedAndRemovedFiles_AreReported()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = environment.Scan().Single();
        var rules = new InclusionRules(environment.Config);
        var plan = rules.BuildPlan(project);
        var manifest = ManifestFrom(plan, DateTimeOffset.UtcNow);

        builder.File("Content/New/new.uasset", "new");
        File.Delete(Path.Combine(builder.Directory, "Source", "Primary", "Module.cpp"));

        var changes = ChangeDetector.Analyze(rules.BuildPlan(project), manifest);

        CollectionAssert.Contains(changes.Added.ToList(), "Content/New/new.uasset");
        CollectionAssert.Contains(changes.Removed.ToList(), "Source/Primary/Module.cpp");
    }

    [TestMethod]
    public void AddedEmptyDirectory_IsDetected()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var project = environment.Scan().Single();
        var rules = new InclusionRules(environment.Config);
        var plan = rules.BuildPlan(project);
        var manifest = ManifestFrom(plan, DateTimeOffset.UtcNow);

        Directory.CreateDirectory(Path.Combine(builder.Directory, "Content", "NewEmptyFolder"));

        var changes = ChangeDetector.Analyze(rules.BuildPlan(project), manifest);

        Assert.IsTrue(changes.HasChanges);
        CollectionAssert.Contains(changes.Added.ToList(), "Content/NewEmptyFolder/");
    }
}
