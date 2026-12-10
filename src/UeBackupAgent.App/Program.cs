using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Api;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Cli;
using UeBackupAgent.Core.Logging;
using UeBackupAgent.Core.Session;
using UeBackupAgent.Core.SingleInstance;
using UeBackupAgent.Core.Windows;

namespace UeBackupAgent.App;

internal static class Program
{
    private const string ProductName = "UE Backup Agent";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A desktop app must never die with an unhandled-exception dialog: report and exit.
            var report = TryWriteStartupError(ex, args);
            ShowError(
                $"Критическая ошибка запуска: {ex.GetType().Name}: {ex.Message}" +
                (report is null ? string.Empty : $"\r\n\r\nПодробности: {report}"));
            return 1;
        }
    }

    /// <summary>Writes the full startup exception next to the logs so a crash is diagnosable.</summary>
    private static string? TryWriteStartupError(Exception exception, string[] args)
    {
        try
        {
            var configured = Environment.GetEnvironmentVariable(AppPaths.LogRootEnvironmentVariable);
            var directory = string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(AppPaths.ResolveApplicationRoot(), "logs")
                : configured;

            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"startup-error-{DateTime.Now:yyyy-MM-dd-HHmmss}.log");
            File.WriteAllText(
                path,
                $"{DateTimeOffset.Now:O}{Environment.NewLine}args: {string.Join(' ', args)}{Environment.NewLine}{exception}");
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static int Run(string[] args)
    {
        if (IsCliInvocation(args))
        {
            return RunCli(args);
        }

        if (!TryPreparePaths(out var paths, out var pathError))
        {
            ShowError($"Не удалось подготовить каталоги данных. Проверьте права на запись.\r\n\r\n{pathError}");
            return 1;
        }

        // Diagnostics runs before the server, tray and window: it must work exactly when the normal
        // startup cannot (restricted profile, blocked child processes, unreadable browser profile).
        if (args.Any(a => string.Equals(a, "--diagnose", StringComparison.OrdinalIgnoreCase)))
        {
            return RunDiagnostics(paths, args);
        }

        var guard = SingleInstanceGuard.TryAcquire(out var alreadyRunning);
        if (alreadyRunning)
        {
            // R17/A6: the second copy opens the interface of the first one and exits.
            if (TryOpenExistingInterface(paths))
            {
                return 0;
            }

            // The first instance exists but does not answer (a failed shutdown used to leave such a
            // zombie). Offer to finish it instead of dead-ending on "already running".
            if (!ConfirmTerminateUnresponsive(paths))
            {
                return 1;
            }

            guard = SingleInstanceGuard.TryAcquire(out alreadyRunning);
            if (alreadyRunning)
            {
                ShowError("Не удалось завершить предыдущий экземпляр. Завершите его вручную в Диспетчере задач и запустите снова.");
                return 1;
            }
        }

        using var instanceGuard = guard;
        return RunGui(paths, args);
    }

    private static int RunDiagnostics(AppPaths paths, string[] args)
    {
        string report;
        try
        {
            report = EnvironmentDiagnostics.Run(paths.DataRoot, paths.LogRoot);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            report = $"Не удалось собрать диагностику: {ex.Message}";
        }

        var quiet = args.Any(a => string.Equals(a, "--quiet", StringComparison.OrdinalIgnoreCase));
        if (!quiet)
        {
            var shown = report.Length > 4000 ? report[..4000] + "\r\n…\r\n(полный отчёт — в папке logs)" : report;
            MessageBox.Show(shown, "UE Backup Agent — диагностика", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        return 0;
    }

    /// <summary>
    /// Tries the default location first (project folder), then the executable folder, then the
    /// per-user temp folder. A restricted profile or read-only installation therefore still starts.
    /// </summary>
    private static bool TryPreparePaths(out AppPaths paths, out string error)
    {
        var errors = new List<string>();
        var executableDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var candidates = new List<AppPaths>();
        try
        {
            candidates.Add(AppPaths.CreateDefault());
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            errors.Add($"по умолчанию: {ex.Message}");
        }

        candidates.Add(new AppPaths(Path.Combine(executableDirectory, "data"), Path.Combine(executableDirectory, "logs")));
        candidates.Add(new AppPaths(
            Path.Combine(Path.GetTempPath(), "UeBackupAgent", "data"),
            Path.Combine(Path.GetTempPath(), "UeBackupAgent", "logs")));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (!seen.Add(candidate.DataRoot + "|" + candidate.LogRoot))
            {
                continue;
            }

            try
            {
                candidate.EnsureDirectories();
                paths = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                errors.Add($"{candidate.DataRoot}: {ex.Message}");
            }
        }

        paths = null!;
        error = string.Join("\r\n", errors);
        return false;
    }

    private static bool IsCliInvocation(string[] args)
    {
        if (args.Length == 0)
        {
            return false;
        }

        var first = args[0];
        if (first is "-h" or "--help" or "help" or "/?")
        {
            return true;
        }

        return string.Equals(first, "backup", StringComparison.OrdinalIgnoreCase);
    }

    private static int RunCli(string[] args)
    {
        AttachConsole(-1);

        var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };

        return CliApplication.CreateDefault()
            .RunAsync(args, stdout, stderr)
            .GetAwaiter()
            .GetResult();
    }

    private static int RunGui(AppPaths paths, string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        // Native dark theme for the window frame and standard controls (title bar, dialogs, lists).
        Application.SetColorMode(SystemColorMode.Dark);

        var notifyIcon = new NotifyIcon { Visible = false };
        var notifier = new TrayNotifier(notifyIcon);

        AgentRuntime runtime;
        try
        {
            runtime = AgentRuntime.Create(paths, notifier: notifier);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowError($"Не удалось запустить агент: {ex.Message}\r\n\r\nДанные: {paths.DataRoot}");
            notifyIcon.Dispose();
            return 1;
        }

        ApplyAutostart(runtime);

        // UI exceptions must never surface as the raw .NET JIT dialog.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, threadArgs) =>
        {
            try
            {
                runtime.Log.Error("app.ui", $"Необработанная ошибка интерфейса: {threadArgs.Exception}", result: "error");
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException)
            {
                // Logging is best effort here.
            }

            MessageBox.Show(
                $"Ошибка интерфейса: {threadArgs.Exception.Message}",
                ProductName,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };

        // Hidden diagnostic: render the status window to a PNG without starting the HTTP server.
        if (TryGetScreenshotTarget(args, out var screenshotPath, out var screenshotTarget))
        {
            return CaptureWindow(runtime, paths, notifyIcon, screenshotPath, screenshotTarget);
        }

        var sessionFile = new SessionFile(paths.SessionPath);
        AgentApiServer server;
        try
        {
            server = AgentApiServer
                .StartAsync(runtime.Agent, paths, sessionFile, runtime.Log, runtime.Config)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Net.Sockets.SocketException or UnauthorizedAccessException)
        {
            runtime.Log.Error("app.start", $"Не удалось запустить локальный интерфейс: {ex}", result: "error");
            ShowError(
                $"Не удалось запустить локальный интерфейс на 127.0.0.1:{runtime.Config.Port}: {ex.Message}\r\n\r\n" +
                "Возможно, порт занят — укажите другой в настройках или в data\\config.json.");
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
            notifyIcon.Dispose();
            return 1;
        }
        runtime.Log.Info(
            "app.start",
            $"Данные: {paths.DataRoot}; логи: {paths.LogRoot}; интерфейс: {server.Url}; elevated={IsElevated()}; job={IsInJob()}.",
            result: "success");

        runtime.Agent.StartScheduler();
        _ = Task.Run(() => runtime.Agent.RefreshAsync());

        var minimized = args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        var window = new StatusWindow(runtime, server.Url, paths);
        ShellLauncher.ProfileRoot = paths.DataRoot;

        // A Low-integrity process cannot write to the user profile or open the running browser's
        // channel, so browser launches fail instantly. Tell the operator instead of failing silently.
        var integrity = EnvironmentDiagnostics.GetIntegrity(paths.DataRoot);
        runtime.Log.Info("app.context", $"Уровень целостности процесса: {integrity}.", result: "success");
        if (string.Equals(integrity, "Low", StringComparison.OrdinalIgnoreCase))
        {
            window.ShowContextWarning(
                "Ограниченный контекст (Low integrity): браузер и Проводник открыть не удастся. "
                + "Запустите exe обычным двойным кликом из Проводника.");
        }

        // A second launch asks the running instance to bring this window back.
        server.Ui.ShowWindow = window.RequestShow;
        server.Ui.ExitApplication = window.RequestExit;

        using var context = new TrayContext(notifyIcon, runtime, server, paths, window);

        // The window is shown before the browser opens, so it can never be mistaken for the browser
        // window that the launcher waits for.
        if (!minimized)
        {
            window.Show();
        }

        if (!minimized && !string.Equals(integrity, "Low", StringComparison.OrdinalIgnoreCase)
            && !args.Any(a => string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase)))
        {
            // Silent on failure: on hardened machines the browser simply cannot start, and the app is
            // fully usable through the native project panel.
            window.OpenBrowser(silent: true);
        }

        Application.Run(context);
        return 0;
    }
    private enum ScreenshotTarget
    {
        None,
        Status,
        Projects,
        Settings,
    }

    private static bool TryGetScreenshotTarget(string[] args, out string path, out ScreenshotTarget target)
    {
        path = string.Empty;
        target = ScreenshotTarget.None;

        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--screenshot":
                    path = args[i + 1];
                    target = ScreenshotTarget.Status;
                    return true;
                case "--screenshot-projects":
                    path = args[i + 1];
                    target = ScreenshotTarget.Projects;
                    return true;
                case "--screenshot-settings":
                    path = args[i + 1];
                    target = ScreenshotTarget.Settings;
                    return true;
            }
        }

        return false;
    }

    private static int CaptureWindow(AgentRuntime runtime, AppPaths paths, NotifyIcon notifyIcon, string path, ScreenshotTarget target)
    {
        Form window = target switch
        {
            ScreenshotTarget.Projects => new ProjectsForm(runtime),
            ScreenshotTarget.Settings => new SettingsDialog(runtime),
            _ => new StatusWindow(runtime, $"http://127.0.0.1:{runtime.Config.Port}/", paths),
        };

        try
        {
            window.Show();
            Application.DoEvents();

            var until = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < until)
            {
                Application.DoEvents();
                Thread.Sleep(50);
            }

            using var bitmap = new System.Drawing.Bitmap(window.Width, window.Height);
            window.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, window.Width, window.Height));

            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            ShowError($"Не удалось сохранить снимок окна: {ex.Message}");
            return 1;
        }
        finally
        {
            if (window is StatusWindow status)
            {
                status.CloseForExit();
            }

            window.Dispose();
            window.Dispose();
            notifyIcon.Dispose();
            runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void ApplyAutostart(AgentRuntime runtime)    {
        try
        {
            var manager = new AutostartManager();
            var currentlyEnabled = manager.IsEnabled();
            var executable = Environment.ProcessPath ?? Application.ExecutablePath;

            if (runtime.Config.AutoStart && !currentlyEnabled)
            {
                manager.SetEnabled(true, executable);
            }
            else if (!runtime.Config.AutoStart && currentlyEnabled)
            {
                manager.SetEnabled(false, executable);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
        {
            runtime.Log.Warn("autostart", $"Не удалось настроить автозапуск: {ex.Message}", result: "warning");
        }
    }

    private static bool TryOpenExistingInterface(AppPaths paths)
    {
        var log = new AgentLog(paths.LogRoot, SystemClock.Instance);

        return SecondInstanceLauncher.TryOpenExistingInterface(paths, url =>
        {
            // Nonce: never restore a cached tab holding an old process token.
            var target = $"{url}?v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            return ShellLauncher.OpenUrl(target, log).Success;
        });
    }

    /// <summary>
    /// Finds the unresponsive instance (from the session file and by process name) and asks the user
    /// whether to terminate it. Returns true when no instance is left running.
    /// </summary>
    private static bool ConfirmTerminateUnresponsive(AppPaths paths)
    {
        var session = new SessionFile(paths.SessionPath).Read();
        var processes = Process.GetProcessesByName("UeBackupAgent")
            .Where(process => process.Id != Environment.ProcessId)
            .ToArray();

        if (processes.Length == 0)
        {
            // Mutex held but no process found: a stale handle; nothing to confirm, try again.
            return session is null || !IsAlive(session.ProcessId);
        }

        var pids = string.Join(", ", processes.Select(p => p.Id));
        var answer = MessageBox.Show(
            $"Приложение уже запущено (PID {pids}), но локальный интерфейс не отвечает: http://127.0.0.1:{(session?.Port ?? 5089)}/.\r\n\r\n"
            + "Завершить этот экземпляр и запустить приложение заново?",
            ProductName,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (answer != DialogResult.Yes)
        {
            return false;
        }

        foreach (var process in processes)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // Report below if anything is still running.
            }
            finally
            {
                process.Dispose();
            }
        }

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (Process.GetProcessesByName("UeBackupAgent").All(p => p.Id == Environment.ProcessId))
            {
                new SessionFile(paths.SessionPath).Delete();
                return true;
            }

            Thread.Sleep(250);
        }

        return false;
    }

    private static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void ShowError(string message)
        => MessageBox.Show(message, ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);

    /// <summary>Elevated processes cannot always start explorer.exe (0xc0000142); logged for diagnosis.</summary>
    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// A job object (agent/sandbox) restricts child processes: browsers then exit with codes such as
    /// 0x80000003. Logged so the launch context is visible in the log.
    /// </summary>
    private static bool IsInJob()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return IsProcessInJob(process.Handle, IntPtr.Zero, out var inJob) && inJob;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool inJob);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);
}
