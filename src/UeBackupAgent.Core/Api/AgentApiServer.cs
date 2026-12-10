using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Logging;
using UeBackupAgent.Core.Session;
using UeBackupAgent.Core.Versions;

namespace UeBackupAgent.Core.Api;

/// <summary>
/// Loopback-only HTTP interface (S-01): Kestrel on 127.0.0.1, per-process bearer token for every
/// API call except health, Origin validation for state-changing requests, embedded static files
/// and path-traversal rejection.
/// </summary>
public sealed class AgentApiServer : IAsyncDisposable
{
    public const string TokenHeader = "X-Agent-Token";
    public const string TokenCookie = "ueba_token";
    public const string TokenPlaceholder = "__UEBA_TOKEN__";

    private readonly WebApplication _app;
    private readonly AgentLog _log;

    private AgentApiServer(WebApplication app, int port, string token, AgentLog log, UiBridge ui)
    {
        _app = app;
        Port = port;
        Token = token;
        _log = log;
        Ui = ui;
    }

    public int Port { get; }

    public string Token { get; }

    public UiBridge Ui { get; }

    public string Url => $"http://127.0.0.1:{Port}";

    public static string GenerateToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static async Task<AgentApiServer> StartAsync(
        AgentService agent,
        AppPaths paths,
        SessionFile sessionFile,
        AgentLog log,
        AppConfig config,
        int? port = null,
        string? token = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var effectiveToken = string.IsNullOrWhiteSpace(token) ? GenerateToken() : token;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, port ?? config.Port, listen => listen.Protocols = HttpProtocols.Http1);
        });

        var app = builder.Build();
        var ui = new UiBridge();
        Map(app, agent, paths, effectiveToken, log, ui);

        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        var addressFeature = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>();

        var boundUrl = addressFeature?.Addresses.FirstOrDefault();
        var actualPort = boundUrl is null ? config.Port : new Uri(boundUrl).Port;

        var server = new AgentApiServer(app, actualPort, effectiveToken, log, ui);

        // The session file is a convenience for the CLI (port + token). If it cannot be written, the
        // application must still run: the CLI simply falls back to autonomous mode.
        try
        {
            sessionFile.Write(new AgentSession(actualPort, effectiveToken, Environment.ProcessId, DateTimeOffset.UtcNow));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            log.Warn(
                "api.session",
                $"Не удалось записать файл сессии: {ex.Message}. CLI будет работать автономно.",
                path: sessionFile.Path,
                result: "warning");
        }

        log.Info("api.start", $"Локальный интерфейс запущен на 127.0.0.1:{actualPort}.", result: "success");
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown timeout is acceptable.
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void Map(WebApplication app, AgentService agent, AppPaths paths, string token, AgentLog log, UiBridge ui)
    {
        var deniedThrottle = new DeniedLogThrottle(log);

        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;

            if (context.Request.Host.Host is not ("127.0.0.1" or "localhost" or "::1"))
            {
                deniedThrottle.Report(context, "invalid-host");
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("invalid host").ConfigureAwait(false);
                return;
            }

            if (path.Value?.Contains("..", StringComparison.Ordinal) == true)
            {
                deniedThrottle.Report(context, "traversal");
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("invalid path").ConfigureAwait(false);
                return;
            }

            // Keep the browser's session cookie in sync with this process token. A tab from a
            // previous process then recovers on its next request instead of failing forever.
            EnsureSessionCookie(context, token);

            if (path.StartsWithSegments("/api") &&
                !path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryAuthorize(context, token))
                {
                    deniedThrottle.Report(context, "unauthorized");
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsync("unauthorized").ConfigureAwait(false);
                    return;
                }

                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
                    !IsAllowedOrigin(context, token))
                {
                    deniedThrottle.Report(context, "bad-origin");
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("forbidden origin").ConfigureAwait(false);
                    return;
                }
            }

            await next(context).ConfigureAwait(false);
        });

        app.MapGet("/api/health", () => Results.Json(new { status = "ok", pid = Environment.ProcessId }));

        // A second launch (or the tray menu) asks the running instance to bring its window back.
        app.MapPost("/api/ui/show", () =>
        {
            ui.ShowWindow?.Invoke();
            return Results.Json(new { ok = true });
        });

        // Graceful shutdown with the same guarantees as the "Выход" button.
        app.MapPost("/api/application/exit", () =>
        {
            var handler = ui.ExitApplication;
            if (handler is null)
            {
                return Results.Json(new { ok = false, message = "Выход недоступен в этой сборке." });
            }

            _ = Task.Run(handler);
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/status", (HttpContext context) =>
        {
            agent.MarkUiActivity();
            return Results.Json(agent.GetStatus());
        });

        app.MapGet("/api/projects", (HttpContext context) =>
        {
            agent.MarkUiActivity();
            return Results.Json(agent.Projects);
        });

        app.MapPost("/api/projects/rescan", async (HttpContext context) =>
        {
            agent.MarkUiActivity();
            var projects = await agent.RefreshAsync(context.RequestAborted).ConfigureAwait(false);
            return Results.Json(projects);
        });

        app.MapGet("/api/projects/{name}/versions", async (string name, HttpContext context) =>
        {
            agent.MarkUiActivity();
            if (await ResolveProjectAsync(agent, name, context.RequestAborted).ConfigureAwait(false) is null)
            {
                return Results.NotFound(new { message = "Проект не найден" });
            }

            return Results.Json(agent.ListVersions(name));
        });

        app.MapGet("/api/projects/{name}/versions/{version}/verify", async (string name, string version, HttpContext context) =>
        {
            agent.MarkUiActivity();
            if (VersionName.TryParseVersionNumber(version) is null)
            {
                return Results.BadRequest(new { message = "Некорректное имя версии" });
            }

            var result = await agent.VerifyAsync(name, version, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(new
            {
                isValid = result.IsValid,
                mismatches = result.Mismatches,
                warning = result.Warning,
            });
        });

        app.MapPost("/api/projects/{name}/backup", async (string name, HttpContext context) =>
        {
            agent.MarkUiActivity();
            if (await ResolveProjectAsync(agent, name, context.RequestAborted).ConfigureAwait(false) is null)
            {
                return Results.NotFound(new { message = "Проект не найден" });
            }

            var force = await ReadBoolAsync(context, "force").ConfigureAwait(false);
            var result = await agent.BackupAsync(name, force, null, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ToDto(result));
        });

        app.MapPost("/api/projects/{name}/versions/{version}/overwrite", async (string name, string version, HttpContext context) =>
        {
            agent.MarkUiActivity();
            if (await ResolveProjectAsync(agent, name, context.RequestAborted).ConfigureAwait(false) is null)
            {
                return Results.NotFound(new { message = "Проект не найден" });
            }

            if (VersionName.TryParseVersionNumber(version) is null)
            {
                return Results.BadRequest(new { message = "Некорректное имя версии" });
            }

            var force = await ReadBoolAsync(context, "force").ConfigureAwait(false);
            var result = await agent.BackupAsync(name, force, version, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(ToDto(result));
        });

        app.MapPost("/api/backup/all", async (HttpContext context) =>
        {
            agent.MarkUiActivity();
            var force = await ReadBoolAsync(context, "force").ConfigureAwait(false);
            var results = await agent.BackupAllAsync(force, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(results.Select(ToDto));
        });

        app.MapPost("/api/control/pause", () =>
        {
            agent.Pause();
            return Results.Json(agent.GetStatus());
        });

        app.MapPost("/api/control/resume", () =>
        {
            agent.Resume();
            return Results.Json(agent.GetStatus());
        });

        app.MapPost("/api/control/cancel", async (HttpContext context) =>
        {
            var confirm = await ReadBoolAsync(context, "confirm").ConfigureAwait(false);
            if (!confirm)
            {
                return Results.BadRequest(new { message = "Требуется подтверждение отмены" });
            }

            agent.Cancel();
            return Results.Json(agent.GetStatus());
        });

        app.MapGet("/api/log", (HttpContext context) =>
        {
            var lines = 200;
            if (int.TryParse(context.Request.Query["lines"].ToString(), out var requested))
            {
                lines = Math.Clamp(requested, 10, 2000);
            }

            return Results.Text(string.Join('\n', agent.ReadLogTail(lines)), "text/plain; charset=utf-8");
        });

        var secrets = new SecretStore(paths.SecretsPath);

        app.MapGet("/api/config", () => Results.Json(new
        {
            config = agent.Config,
            hasSharePassword = secrets.HasSharePassword(),
            paths = new { data = paths.DataRoot, logs = paths.LogRoot },
            schemaVersion = AppConfig.CurrentSchemaVersion,
        }));

        app.MapPut("/api/config", async (HttpContext context) =>
        {
            var body = await ReadBodyAsync(context).ConfigureAwait(false);
            if (body is null)
            {
                return Results.BadRequest(new { message = "Тело запроса пусто" });
            }

            try
            {
                var imported = new ConfigStore(paths.ConfigPath).Import(body);
                var updated = await agent.UpdateConfigAsync(imported, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(new { config = updated });
            }
            catch (ConfigException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        app.MapPut("/api/config/secrets", async (HttpContext context) =>
        {
            var body = await ReadBodyAsync(context).ConfigureAwait(false);
            if (body is null)
            {
                return Results.BadRequest(new { message = "Тело запроса пусто" });
            }

            string? password = null;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("password", out var element) && element.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    password = element.GetString();
                }
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(new { message = "Некорректный JSON" });
            }

            secrets.SetSharePassword(string.IsNullOrEmpty(password) ? null : password);
            log.Info("config.secrets", "Учётные данные шары обновлены.", result: "success");
            return Results.Json(new { hasSharePassword = secrets.HasSharePassword() });
        });

        app.MapGet("/api/config/export", () =>
        {
            var json = ConfigStore.Export(agent.Config);
            return Results.File(Encoding.UTF8.GetBytes(json), "application/json", "ue-backup-agent-config.json");
        });

        app.MapPost("/api/config/import", async (HttpContext context) =>
        {
            var body = await ReadBodyAsync(context).ConfigureAwait(false);
            if (body is null)
            {
                return Results.BadRequest(new { message = "Тело запроса пусто" });
            }

            try
            {
                var imported = new ConfigStore(paths.ConfigPath).Import(body);
                var updated = await agent.UpdateConfigAsync(imported, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(new { config = updated });
            }
            catch (ConfigException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        });

        app.MapGet("/api/version", () => Results.Json(new
        {
            version = typeof(AgentApiServer).Assembly.GetName().Version?.ToString() ?? "0.0.0",
            port = agent.Config.Port,
        }));

        app.MapGet("/{**path}", (string? path) => ServeStatic(path, token));

        app.MapGet("/", () => ServeStatic("/index.html", token));
    }

    private static IResult ServeStatic(string? logicalPath, string token)
    {
        var target = string.IsNullOrWhiteSpace(logicalPath) ? "/index.html" : logicalPath;

        if (target.Contains("..", StringComparison.Ordinal))
        {
            return Results.BadRequest("invalid path");
        }

        var content = EmbeddedWebRoot.ReadText(target);
        if (content is null)
        {
            return Results.NotFound();
        }

        if (target.Equals("/index.html", StringComparison.OrdinalIgnoreCase) ||
            target.Equals("/", StringComparison.OrdinalIgnoreCase))
        {
            content = content.Replace(TokenPlaceholder, token, StringComparison.Ordinal);
            return WithNoStore(Results.Text(content, "text/html; charset=utf-8", Encoding.UTF8, StatusCodes.Status200OK));
        }

        return WithNoStore(Results.Text(content, EmbeddedWebRoot.ContentType(target), Encoding.UTF8, StatusCodes.Status200OK));
    }

    private static IResult WithNoStore(IResult result)
        => new NoStoreResult(result);

    private static bool TryAuthorize(HttpContext context, string token)
    {
        if (context.Request.Headers.TryGetValue(TokenHeader, out var provided) &&
            FixedTimeEquals(provided.ToString(), token))
        {
            return true;
        }

        return context.Request.Cookies.TryGetValue(TokenCookie, out var fromCookie) &&
               FixedTimeEquals(fromCookie, token);
    }

    /// <summary>Refreshes the session cookie when the browser still holds a token from another process.</summary>
    private static void EnsureSessionCookie(HttpContext context, string token)
    {
        if (context.Request.Cookies.TryGetValue(TokenCookie, out var existing) && FixedTimeEquals(existing, token))
        {
            return;
        }

        context.Response.Cookies.Append(TokenCookie, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            IsEssential = true,
            Secure = false,
        });
    }

    private static bool FixedTimeEquals(string? left, string right)
    {
        if (left is null || right.Length == 0)
        {
            return false;
        }

        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static bool IsAllowedOrigin(HttpContext context, string token)
    {
        // Same-origin browser requests carry an Origin header; CLI requests do not.
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        var port = context.Connection.LocalPort;
        return origin.Equals($"http://127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
            || origin.Equals($"http://localhost:{port}", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ProjectView?> ResolveProjectAsync(AgentService agent, string name, CancellationToken cancellationToken)
    {
        if (!IsSafeProjectName(name))
        {
            return null;
        }

        var found = FindProject(agent, name);
        if (found is not null)
        {
            return found;
        }

        // The list may be stale (for example right after start): rescan once before failing.
        await agent.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return FindProject(agent, name);
    }

    private static ProjectView? FindProject(AgentService agent, string name)
        => agent.Projects.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Rejects path separators and traversal before a name reaches the file system (S-02).</summary>
    private static bool IsSafeProjectName(string name)
        => name.Length is > 0 and <= 100 &&
           name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) < 0 &&
           !name.Contains("..", StringComparison.Ordinal);

    private static async Task<bool> ReadBoolAsync(HttpContext context, string property)
    {
        var body = await ReadBodyAsync(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(property, out var element) &&
                   element.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static async Task<string?> ReadBodyAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    private static object ToDto(BackupResult result) => new
    {
        outcome = result.Outcome.ToString(),
        message = result.Message,
        versionName = result.VersionName,
        version = result.Version,
        exitCode = result.ExitCode,
    };

    /// <summary>
    /// A browser tab holding a token from a previous process retries once per second. Logging every
    /// attempt would bury real events, so only one line per minute is written and the rest counted.
    /// </summary>
    private sealed class DeniedLogThrottle
    {
        private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

        private readonly AgentLog _log;
        private readonly object _gate = new();
        private DateTimeOffset _lastWritten = DateTimeOffset.MinValue;
        private int _suppressed;

        public DeniedLogThrottle(AgentLog log) => _log = log;

        public void Report(HttpContext context, string reason)
        {
            int suppressed;
            lock (_gate)
            {
                var now = DateTimeOffset.UtcNow;
                if (_lastWritten != DateTimeOffset.MinValue && now - _lastWritten < Window)
                {
                    _suppressed++;
                    return;
                }

                suppressed = _suppressed;
                _suppressed = 0;
                _lastWritten = now;
            }

            var suffix = suppressed > 0 ? $" (подавлено {suppressed} повторных)" : string.Empty;
            _log.Warn("api.denied", $"Запрос отклонён: {reason}{suffix}.", path: context.Request.Path, result: "denied");
        }
    }

    /// <summary>Wraps a result and forces <c>Cache-Control: no-store</c> for the token-bearing page.</summary>
    private sealed class NoStoreResult : IResult
    {
        private readonly IResult _inner;

        public NoStoreResult(IResult inner) => _inner = inner;

        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            return _inner.ExecuteAsync(httpContext);
        }
    }
}
