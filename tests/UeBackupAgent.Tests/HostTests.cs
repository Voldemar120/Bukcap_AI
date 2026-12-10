using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Api;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Manifest;
using UeBackupAgent.Core.Session;
using UeBackupAgent.Core.SingleInstance;
using UeBackupAgent.Core.Versions;
using UeBackupAgent.Tests.TestSupport;

namespace UeBackupAgent.Tests;

internal static class HostTestSupport
{
    public const string Token = "test-token-0123456789";

    public static async Task<AgentApiServer> StartServerAsync(TestEnvironment environment, AgentService agent)
    {
        await agent.RefreshAsync();
        var sessionFile = new SessionFile(environment.Paths.SessionPath);
        return await AgentApiServer.StartAsync(agent, environment.Paths, sessionFile, environment.Log, environment.Config, port: 0, token: Token);
    }

    public static HttpClient CreateClient(AgentApiServer server)
        => new() { BaseAddress = new Uri(server.Url + "/") };

    /// <summary>Client without a cookie jar: models a foreign process that has no session cookie.</summary>
    public static HttpClient CreateAnonymousClient(AgentApiServer server)
        => new(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(server.Url + "/") };

    public static HttpRequestMessage Authorized(HttpMethod method, string path, string? json = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(AgentApiServer.TokenHeader, Token);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    public static string VersionNameFor(TestEnvironment environment, int version, string projectName = TestEnvironment.DefaultProjectName)
        => VersionName.Create(
            projectName,
            version,
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(environment.Clock.UtcNow, TimeZoneInfo.Local).DateTime));
}

[TestClass]
public sealed class ApiSecurityTests
{
    [TestMethod]
    public async Task EveryApiCallExceptHealth_RequiresToken()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateAnonymousClient(server);

        using var unauthorized = await http.GetAsync("api/projects");
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var badTokenRequest = new HttpRequestMessage(HttpMethod.Get, "api/projects");
        badTokenRequest.Headers.Add(AgentApiServer.TokenHeader, "wrong");
        using var badToken = await http.SendAsync(badTokenRequest);
        Assert.AreEqual(HttpStatusCode.Unauthorized, badToken.StatusCode);

        using var authorized = await http.SendAsync(HostTestSupport.Authorized(HttpMethod.Get, "api/projects"));
        Assert.AreEqual(HttpStatusCode.OK, authorized.StatusCode);

        using var health = await http.GetAsync("api/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
    }

    [TestMethod]
    public async Task MutatingRequest_WithForeignKeyOrigin_IsRejected()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        using var request = HostTestSupport.Authorized(HttpMethod.Post, "api/control/pause");
        request.Headers.Add("Origin", "http://evil.example");
        using var response = await http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);

        using var localOriginRequest = HostTestSupport.Authorized(HttpMethod.Post, "api/control/pause");
        localOriginRequest.Headers.Add("Origin", $"http://127.0.0.1:{server.Port}");
        using var localOriginResponse = await http.SendAsync(localOriginRequest);
        Assert.AreEqual(HttpStatusCode.OK, localOriginResponse.StatusCode);

        using var cliRequest = HostTestSupport.Authorized(HttpMethod.Post, "api/control/resume");
        using var cliResponse = await http.SendAsync(cliRequest);
        Assert.AreEqual(HttpStatusCode.OK, cliResponse.StatusCode, "CLI requests have no Origin header and stay allowed");
    }

    [TestMethod]
    public async Task StaticFiles_ServeIndexWithInjectedToken_AndRejectTraversal()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        using var index = await http.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, index.StatusCode);
        var html = await index.Content.ReadAsStringAsync();
        StringAssert.Contains(html, server.Token);
        Assert.AreEqual("no-store", index.Headers.CacheControl?.ToString());
        StringAssert.Contains(index.Content.Headers.ContentType?.MediaType ?? string.Empty, "text/html");

        using var script = await http.GetAsync("app.js");
        Assert.AreEqual(HttpStatusCode.OK, script.StatusCode);

        // ASP.NET Core normalises "%2e%2e/" dot segments before the endpoint runs, so the encoded
        // slash form and a raw socket request are the meaningful traversal probes.
        foreach (var attempt in new[] { "/..%2fapp.js", "/..%2f..%2fapp.js", "/..%2fUeBackupAgent.Core.csproj" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server.Url + attempt, UriKind.Absolute));
            using var response = await http.SendAsync(request);
            Assert.AreNotEqual(HttpStatusCode.OK, response.StatusCode, $"path traversal must not succeed: {attempt}");
        }

        // HttpClient normalises "/../" before sending, so a raw request proves the server-side guard.
        var rawStatus = await SendRawAsync(server.Port, "GET /../app.js HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        StringAssert.Contains(rawStatus, "400", "raw traversal request must be rejected");
    }

    private static async Task<string> SendRawAsync(int port, string request)
    {
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();

        var payload = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(payload);
        await stream.FlushAsync();

        using var reader = new StreamReader(stream, Encoding.ASCII);
        return await reader.ReadToEndAsync();
    }

    [TestMethod]
    public async Task ConfigApi_NeverReturnsTheSharePassword()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        using var put = HostTestSupport.Authorized(HttpMethod.Put, "api/config/secrets", "{\"password\":\"TopSecret123!\"}");
        using var putResponse = await http.SendAsync(put);
        Assert.AreEqual(HttpStatusCode.OK, putResponse.StatusCode);

        using var get = await http.SendAsync(HostTestSupport.Authorized(HttpMethod.Get, "api/config"));
        var body = await get.Content.ReadAsStringAsync();

        Assert.IsFalse(body.Contains("TopSecret123!", StringComparison.Ordinal));
        StringAssert.Contains(body, "hasSharePassword");
        Assert.IsTrue(new SecretStore(environment.Paths.SecretsPath).HasSharePassword());
    }

    [TestMethod]
    public async Task Cancel_RequiresExplicitConfirmation()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        using var withoutConfirm = HostTestSupport.Authorized(HttpMethod.Post, "api/control/cancel", "{}");
        using var rejected = await http.SendAsync(withoutConfirm);
        Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);

        using var confirmed = HostTestSupport.Authorized(HttpMethod.Post, "api/control/cancel", "{\"confirm\":true}");
        using var accepted = await http.SendAsync(confirmed);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
    }

    [TestMethod]
    public async Task ConfigImport_RejectsUnknownFields()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        var payload = "{\"shareRoot\":\"" + environment.ShareRoot.Replace("\\", "\\\\", StringComparison.Ordinal) + "\",\"unknown\":true}";
        using var response = await http.SendAsync(HostTestSupport.Authorized(HttpMethod.Post, "api/config/import", payload));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "unknown");
    }

    [TestMethod]
    public async Task BackupEndpoint_CreatesVersion_AndVerifyEndpointReportsIt()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        using var backup = await http.SendAsync(HostTestSupport.Authorized(HttpMethod.Post, "api/projects/MyGame/backup", "{\"force\":false}"));
        Assert.AreEqual(HttpStatusCode.OK, backup.StatusCode);
        var body = await backup.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "Succeeded");

        var version = HostTestSupport.VersionNameFor(environment, 1);
        using var verify = await http.SendAsync(HostTestSupport.Authorized(HttpMethod.Get, $"api/projects/MyGame/versions/{version}/verify"));
        Assert.AreEqual(HttpStatusCode.OK, verify.StatusCode);
        StringAssert.Contains(await verify.Content.ReadAsStringAsync(), "\"isValid\":true");
    }

    [TestMethod]
    public async Task StaticFiles_AreNeverCached_AndDeniedRequestsAreThrottledInLog()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        foreach (var path in new[] { "/", "/app.js", "/styles.css" })
        {
            using var response = await http.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
            Assert.AreEqual("no-store", response.Headers.CacheControl?.ToString(), $"no-store expected for {path}");
        }

        for (var i = 0; i < 5; i++)
        {
            // No cookie jar: the request cannot be authorized by the session cookie.
            using var anonymous = HostTestSupport.CreateAnonymousClient(server);
            using var unauthorized = await anonymous.GetAsync("api/projects");
            Assert.AreEqual(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }

        var deniedLines = environment.Log.ReadTail(200)
            .Count(line => line.Contains("api.denied", StringComparison.Ordinal));

        Assert.AreEqual(1, deniedLines, "a stale tab must not flood the log with one line per second");
    }

    [TestMethod]
    public async Task StalePageToken_RecoversThroughSessionCookie()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);

        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(server.Url + "/") };

        // Loading the page gives the browser the current process token as a session cookie.
        using var page = await http.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        Assert.IsTrue(
            handler.CookieContainer.GetCookies(new Uri(server.Url))[AgentApiServer.TokenCookie] is not null,
            "the UI must receive the session cookie");

        // A tab left over from a previous process sends an outdated header token.
        using var staleHeader = new HttpRequestMessage(HttpMethod.Get, "api/projects");
        staleHeader.Headers.Add(AgentApiServer.TokenHeader, "token-from-a-previous-process");
        using var recovered = await http.SendAsync(staleHeader);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode, "the fresh cookie must authorize the stale tab");

        // Header-less requests are authorized by the cookie alone (the UI does not depend on it).
        using var cookieOnly = await http.GetAsync("api/projects");
        Assert.AreEqual(HttpStatusCode.OK, cookieOnly.StatusCode);
    }

    [TestMethod]
    public async Task FreshBrowserProfile_LoadsPageFromQueryUrl()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);

        // Exactly what the launcher opens in a brand-new browser profile: the URL carries a cache
        // buster, and the browser has no cookie yet.
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(server.Url + "/") };

        using var page = await http.GetAsync("/?v=1796901381762");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "<title>UE Backup Agent</title>");
        Assert.IsFalse(html.Contains(AgentApiServer.TokenPlaceholder, StringComparison.Ordinal), "the page must carry a real token");
        Assert.IsNotNull(
            handler.CookieContainer.GetCookies(new Uri(server.Url))[AgentApiServer.TokenCookie],
            "the first visit must set the session cookie");

        using var status = await http.GetAsync("api/status");
        Assert.AreEqual(HttpStatusCode.OK, status.StatusCode, "the fresh cookie must authorize the following calls");

        using var css = await http.GetAsync("styles.css");
        Assert.AreEqual(HttpStatusCode.OK, css.StatusCode);
        StringAssert.Contains(await css.Content.ReadAsStringAsync(), ".badge", "the redesigned stylesheet must be served");

        // The launcher opens the page under the name "localhost" (proxy bypass lists often contain it,
        // while the raw loopback IP is proxied). The server must accept that host name as well.
        var localhostBase = server.Url.Replace("127.0.0.1", "localhost", StringComparison.OrdinalIgnoreCase);
        using var localhostClient = new HttpClient { BaseAddress = new Uri(localhostBase + "/") };
        using var localhostPage = await localhostClient.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.OK, localhostPage.StatusCode, "the page must load through localhost");
        StringAssert.Contains(await localhostPage.Content.ReadAsStringAsync(), "<title>UE Backup Agent</title>");
    }

    [TestMethod]
    public async Task UnknownProject_ReturnsNotFound()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);
        using var http = HostTestSupport.CreateClient(server);

        using var response = await http.SendAsync(HostTestSupport.Authorized(HttpMethod.Post, "api/projects/does-not-exist/backup", "{}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}

[TestClass]
public sealed class SingleInstanceTests
{
    [TestMethod]
    public void SecondAcquire_ReportsAlreadyRunning()
    {
        var user = "ueba-test-" + Guid.NewGuid().ToString("N");

        using (var first = SingleInstanceGuard.TryAcquire(out var firstAlready, user))
        {
            Assert.IsFalse(firstAlready);
            Assert.IsNotNull(first);

            var second = SingleInstanceGuard.TryAcquire(out var secondAlready, user);
            Assert.IsTrue(secondAlready);
            Assert.IsNull(second);
        }

        using var third = SingleInstanceGuard.TryAcquire(out var thirdAlready, user);
        Assert.IsFalse(thirdAlready, "mutex must be released when the first instance exits");
    }

    [TestMethod]
    public async Task SecondInstanceLauncher_OpensUrlOfRunningInstance()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);

        string? opened = null;
        var launched = SecondInstanceLauncher.TryOpenExistingInterface(
            environment.Paths,
            url => { opened = url; return true; },
            TimeSpan.FromSeconds(3));

        Assert.IsTrue(launched);
        Assert.AreEqual(server.Url + "/", opened);
    }

    [TestMethod]
    public void SessionFile_RoundTripsAndIsProtected()
    {
        using var environment = new TestEnvironment();
        var store = new SessionFile(environment.Paths.SessionPath);
        var session = new AgentSession(5089, "token-value", 1234, DateTimeOffset.UtcNow);

        store.Write(session);
        var read = store.Read();

        Assert.IsNotNull(read);
        Assert.AreEqual(session.Port, read!.Port);
        Assert.AreEqual(session.Token, read.Token);
        Assert.IsFalse(File.ReadAllText(environment.Paths.SessionPath).Contains("token-value", StringComparison.Ordinal));

        store.Delete();
        Assert.IsNull(store.Read());
    }
}

[TestClass]
public sealed class CliTests
{
    [TestMethod]
    public async Task Help_ReturnsZero()
    {
        using var environment = new TestEnvironment();
        var (code, output, _) = await RunCli(environment, "--help");

        Assert.AreEqual(0, code);
        StringAssert.Contains(output, "backup create");
    }

    [TestMethod]
    public async Task List_PrintsProjects()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var (code, output, _) = await RunCli(environment, "backup", "list");

        Assert.AreEqual(0, code);
        StringAssert.Contains(output, "MyGame");
        StringAssert.Contains(output, "последний бэкап: нет");
    }

    [TestMethod]
    public async Task Create_CreatesVersionAndReturnsZero()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var (code, output, _) = await RunCli(environment, "backup", "create", "MyGame");

        Assert.AreEqual(0, code);
        StringAssert.Contains(output, "OK:");
        Assert.AreEqual(1, Directory.GetDirectories(environment.VersionsDirectory("MyGame")).Length);
    }

    [TestMethod]
    public async Task Create_WhenEditorRuns_ReturnsTwo()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(9001, "UnrealEditor.exe", builder.ProjectFile));

        var (code, _, error) = await RunCli(environment, "backup", "create", "MyGame");

        Assert.AreEqual(2, code);
        StringAssert.Contains(error, "Отложено");
    }

    [TestMethod]
    public async Task Create_Force_WhileEditorRuns_ReturnsZeroAndMarksInconsistent()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        environment.ProcessQuery.Processes.Add(new ProcessSnapshot(9001, "UnrealEditor.exe", builder.ProjectFile));

        var (code, _, _) = await RunCli(environment, "backup", "create", "MyGame", "--force");

        Assert.AreEqual(0, code);
        var versionDirectory = Directory.GetDirectories(environment.VersionsDirectory("MyGame")).Single();
        var manifest = ManifestStore.Read(versionDirectory);
        Assert.IsNotNull(manifest);
        Assert.AreEqual(BackupConsistency.UnrealEditorRunning, manifest!.Consistency);
    }

    [TestMethod]
    public async Task Overwrite_ReturnsZero_AndReplacesVersion()
    {
        using var environment = new TestEnvironment();
        var builder = environment.CreateProject();
        var (createCode, _, _) = await RunCli(environment, "backup", "create", "MyGame");
        Assert.AreEqual(0, createCode);

        builder.File("Content/Data/asset.uasset", "changed before overwrite");
        var version = HostTestSupport.VersionNameFor(environment, 1);
        var (code, output, _) = await RunCli(environment, "backup", "overwrite", "MyGame", version);

        Assert.AreEqual(0, code, output);
        Assert.AreEqual(1, Directory.GetDirectories(environment.VersionsDirectory("MyGame")).Length);
    }

    [TestMethod]
    public async Task Verify_ReturnsZeroForIntactAndOneForCorruptedVersion()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var (createCode, _, _) = await RunCli(environment, "backup", "create", "MyGame");
        Assert.AreEqual(0, createCode);
        var version = HostTestSupport.VersionNameFor(environment, 1);

        var (okCode, okOutput, _) = await RunCli(environment, "backup", "verify", "MyGame", version);
        Assert.AreEqual(0, okCode, okOutput);

        var versionDirectory = Directory.GetDirectories(environment.VersionsDirectory("MyGame")).Single();
        // Same length as the original payload so the size check passes and the checksum is compared.
        File.WriteAllText(Path.Combine(versionDirectory, "Content", "Data", "asset.uasset"), "corrupted123");

        var (badCode, _, error) = await RunCli(environment, "backup", "verify", "MyGame", version);
        Assert.AreEqual(1, badCode);
        StringAssert.Contains(error, "Контрольная сумма");
    }

    [TestMethod]
    public async Task Check_ReportsProjectsNeedingBackup()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        var (code, output, _) = await RunCli(environment, "backup", "check");

        Assert.AreEqual(0, code);
        StringAssert.Contains(output, "Требуется бэкап");
        StringAssert.Contains(output, "MyGame");
    }

    [TestMethod]
    public async Task InsufficientSpace_ReturnsTwo()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();
        environment.Probe.FreeBytes = 0;

        var (code, _, error) = await RunCli(environment, "backup", "create", "MyGame");

        Assert.AreEqual(2, code);
        StringAssert.Contains(error, "Недостаточно");
    }

    [TestMethod]
    public async Task UnknownCommand_ReturnsOne()
    {
        using var environment = new TestEnvironment();
        var (code, _, error) = await RunCli(environment, "backup", "explode");

        Assert.AreEqual(1, code);
        StringAssert.Contains(error, "Неизвестная подкоманда");
    }

    [TestMethod]
    public async Task Create_WithRunningApplication_UsesLoopbackApi()
    {
        using var environment = new TestEnvironment();
        environment.CreateProject();

        await using var agent = environment.CreateAgent();
        await using var server = await HostTestSupport.StartServerAsync(environment, agent);

        // The session file written by the server is enough for the CLI to prefer the API path.
        var (code, output, _) = await RunCli(environment, "backup", "create", "MyGame");

        Assert.AreEqual(0, code, output);
        Assert.AreEqual(1, Directory.GetDirectories(environment.VersionsDirectory("MyGame")).Length);
    }

    private static async Task<(int Code, string Output, string Error)> RunCli(TestEnvironment environment, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var application = environment.CreateCli();

        var code = await application.RunAsync(args, output, error);

        return (code, output.ToString(), error.ToString());
    }
}
