using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using UeBackupAgent.Core.Logging;

namespace UeBackupAgent.App;

/// <summary>
/// Opens a URL or a folder with a chain of independent methods. Every attempt is logged, so a failure
/// on an unusual machine is diagnosable instead of silently doing nothing.
/// <para>
/// A URL is opened in Chrome/Edge/Firefox with an explicit new window first (a default browser may run
/// only in the background and swallow a handed-off URL), and success is confirmed by a new visible
/// window. A folder is opened in Total Commander when installed, because <c>explorer.exe</c> can fail
/// with <c>0xc0000142</c> on this machine while the created process still looks successful.
/// </para>
/// </summary>
internal static class ShellLauncher
{
    public sealed record OpenResult(bool Success, string Method, string? Error, string? Note = null);

    private delegate bool Starter(out string error);

    private enum VerifyMode
    {
        /// <summary>The URL is handed to a running browser; a new window may not appear, so completion is trusted.</summary>
        TrustHandoff,

        /// <summary>A new browser window must actually show the page before this counts as success.</summary>
        RequireWindow,
    }

    private static readonly string[] TotalCommanderCandidates =
    {
        @"C:\Program Files\totalcmd\TOTALCMD64.EXE",
        @"C:\Program Files\totalcmd\TOTALCMD.EXE",
        @"C:\Program Files (x86)\totalcmd\TOTALCMD.EXE",
        @"C:\totalcmd\TOTALCMD64.EXE",
        @"C:\totalcmd\TOTALCMD.EXE",
    };

    public static OpenResult OpenUrl(string url, AgentLog log)
    {
        var failures = new List<string>();
        var baseline = WindowProbe.CaptureVisibleWindows();

        // Old builds left a dedicated "Profile 1" behind; a running blank instance would swallow every
        // URL we hand to the shell, so it is removed once per launch attempt.
        CleanDedicatedProfiles();

        foreach (var attempt in BuildUrlAttempts(url))
        {
            log.Info("shell.url.try", $"Попытка: {attempt.Name}.", path: url, result: "attempt");

            string startError;
            try
            {
                if (!attempt.Start(out startError))
                {
                    failures.Add($"{attempt.Name}: {startError}");
                    log.Warn("shell.url.try", $"Не удалось запустить ({attempt.Name}): {startError}", path: url, result: "failed");
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures.Add($"{attempt.Name}: {ex.GetType().Name}: {ex.Message}");
                log.Warn("shell.url.try", $"Исключение ({attempt.Name}): {ex.Message}", path: url, result: "failed");
                continue;
            }

            if (attempt.Verify == VerifyMode.TrustHandoff)
            {
                // A handoff opens our page in the browser the user already runs. The page title then
                // appears in that window (or a new one), so any matching window ends the chain.
                if (WindowProbe.WaitForPageWindow(PageTitleMarker, TimeSpan.FromSeconds(8)))
                {
                    log.Info("shell.url", $"Интерфейс открыт: {attempt.Name}.", path: url, result: "success");
                    return new OpenResult(true, attempt.Name, null);
                }

                // The handoff was accepted but nothing visible appeared. Stop here on purpose: trying the
                // remaining methods would open more browser windows and tabs for the same URL.
                failures.Add($"{attempt.Name}: ссылка передана, но страница не появилась");
                log.Warn("shell.url.try", $"Ссылка передана ({attempt.Name}), но страница не появилась; цепочка остановлена.", path: url, result: "failed");
                break;
            }

            if (WindowProbe.WaitForPageWindow(baseline, PageTitleMarker, TimeSpan.FromSeconds(7))
                || WindowProbe.WaitForPageWindow(PageTitleMarker, TimeSpan.FromMilliseconds(300)))
            {
                log.Info("shell.url", $"Интерфейс открыт: {attempt.Name}.", path: url, result: "success");
                return new OpenResult(true, attempt.Name, null);
            }

            if (WindowProbe.HasNewBrowserWindow(baseline))
            {
                var titles = WindowProbe.NewBrowserWindowTitles(baseline);
                var actual = titles.Count == 0 ? "без заголовка" : string.Join(" | ", titles);
                failures.Add($"{attempt.Name}: окно открылось, но страница не загрузилась (заголовок: {actual})");
                log.Warn("shell.url.try", $"Окно открылось, но страница не загрузилась ({attempt.Name}); заголовок окна: {actual}.", path: url, result: "failed");
            }
            else
            {
                failures.Add($"{attempt.Name}: окно не появилось");
                log.Warn("shell.url.try", $"Окно не появилось после ({attempt.Name}).", path: url, result: "failed");
            }
        }

        var error = string.Join("; ", failures);
        var integrity = EnvironmentDiagnostics.GetIntegrity(ProfileRoot);
        log.Warn("shell.url", $"Не удалось открыть браузер ({integrity}): {error}", path: url, result: "failed");
        return new OpenResult(
            false,
            "none",
            $"{error}. Целостность процесса: {integrity}. Если это Low — приложение запущено в ограниченном контексте, "
            + "запустите exe двойным кликом из Проводника.");
    }

    public static OpenResult OpenFolder(string path, AgentLog log)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn("shell.folder", $"Каталог недоступен: {ex.Message}", path: path, result: "failed");
            return new OpenResult(false, "none", ex.Message);
        }

        var failures = new List<string>();

        foreach (var attempt in BuildFolderAttempts(path))
        {
            log.Info("shell.folder.try", $"Попытка: {attempt.Name}.", path: path, result: "attempt");

            string startError;
            try
            {
                if (!attempt.Start(out startError))
                {
                    failures.Add($"{attempt.Name}: {startError}");
                    log.Warn("shell.folder.try", $"Не удалось ({attempt.Name}): {startError}", path: path, result: "failed");
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures.Add($"{attempt.Name}: {ex.GetType().Name}: {ex.Message}");
                log.Warn("shell.folder.try", $"Исключение ({attempt.Name}): {ex.Message}", path: path, result: "failed");
                continue;
            }

            log.Info("shell.folder", $"Каталог открыт: {attempt.Name}.", path: path, result: "success");
            return new OpenResult(true, attempt.Name, null);
        }

        var error = string.Join("; ", failures);
        log.Warn("shell.folder", $"Не удалось открыть каталог: {error}", path: path, result: "failed");
        return new OpenResult(false, "none", error);
    }

    private static List<(string Name, Starter Start, VerifyMode Verify)> BuildUrlAttempts(string url)
    {
        var attempts = new List<(string Name, Starter Start, VerifyMode Verify)>();

        // Hand the URL to the shell first: this is exactly what Word does when a link is clicked, and it
        // reaches the browser the user already runs with their normal profile.
        attempts.Add(("cmd start (клик по ссылке)", (out string error) => TryStart(
            () => Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"\" \"{url}\"") { UseShellExecute = false }),
            out error), VerifyMode.TrustHandoff));

        attempts.Add(("rundll32 url.dll", (out string error) => TryStartRundll32(url, out error), VerifyMode.TrustHandoff));

        attempts.Add(("оболочка Windows", (out string error) => TryStart(
            () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }),
            out error), VerifyMode.TrustHandoff));

        if (TryGetDefaultBrowserCommand(out var command) && TryExtractExecutable(command, out var defaultBrowser))
        {
            var browser = defaultBrowser;
            attempts.Add(("команда браузера из реестра", (out string error) => TryStartCommand(command, url, out error), VerifyMode.TrustHandoff));

            if (!IsElevated())
            {
                attempts.Add(($"браузер по умолчанию ({Path.GetFileName(browser)}) --new-window", (out string error) => TryStartBrowser(browser, url, out error), VerifyMode.RequireWindow));
            }
        }

        // A scheduled task runs the URL open outside this process. Only a plain task is created: /ru and
        // /it are rejected with exit code 1 on machines where task creation is restricted to admins.
        attempts.Add(("Планировщик задач", (out string error) => TryStartViaScheduler(url, out error), VerifyMode.TrustHandoff));

        // Direct launches only when the agent is NOT elevated: an elevated process starts a second,
        // elevated browser instance instead of joining the one the user already runs, which produced
        // extra windows with an empty profile.
        if (!IsElevated())
        {
            foreach (var browser in EnumerateKnownBrowsers())
            {
                var executable = browser;
                attempts.Add(($"{Path.GetFileName(executable)} (--new-window)", (out string error) => TryStartBrowser(executable, url, out error), VerifyMode.RequireWindow));
            }
        }

        return attempts;
    }

    /// <summary>True when the agent runs with administrator rights (a separate browser instance then appears).</summary>
    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the URL through a one-shot Windows scheduled task. The scheduler service starts the
    /// default browser in the interactive session, escaping any restriction on processes spawned
    /// directly by this application.
    /// </summary>
    private static bool TryStartViaScheduler(string url, out string error)
    {
        error = string.Empty;
        var taskName = $"UEBA-Open-{Guid.NewGuid():N}"[..24];
        string? script = null;

        try
        {
            var directory = string.IsNullOrEmpty(ProfileRoot) ? Path.GetTempPath() : ProfileRoot;
            Directory.CreateDirectory(directory);
            script = Path.Combine(directory, $"open-url-{Guid.NewGuid():N}.cmd");
            File.WriteAllText(script, $"@start \"\" \"{url}\"\r\n", Encoding.Default);

            // A plain task is created on purpose: /ru and /it make schtasks exit with code 1 on machines
            // where task creation is restricted to administrators.
            if (!RunProcess("schtasks.exe", $"/create /tn \"{taskName}\" /tr \"\\\"{script}\\\"\" /sc once /st 00:00 /f", out var createCode) || createCode != 0)
            {
                error = $"schtasks /create вернул код {createCode}";
                return false;
            }

            if (!RunProcess("schtasks.exe", $"/run /tn \"{taskName}\"", out var runCode) || runCode != 0)
            {
                error = $"schtasks /run вернул код {runCode}";
                return false;
            }

            // Give the scheduler a moment to start the task, then clean up the one-shot task. The .cmd
            // script is left behind on purpose: deleting it before the task runs would break the launch.
            Thread.Sleep(3000);
            RunProcess("schtasks.exe", $"/delete /tn \"{taskName}\" /f", out _);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (string.Equals(error, string.Empty, StringComparison.Ordinal) == false && script is not null)
            {
                try { File.Delete(script); } catch (IOException) { /* ignore */ }
            }
        }
    }

    private static bool TryStartRundll32(string url, out string error)
        => TryStart(
            () => Process.Start(new ProcessStartInfo("rundll32.exe", $"url.dll,FileProtocolHandler \"{url}\"") { UseShellExecute = false }),
            out error);

    private static bool RunProcess(string executable, string arguments, out int exitCode)
    {
        exitCode = -1;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false, CreateNoWindow = true });
            if (process is null)
            {
                return false;
            }

            if (!process.WaitForExit(12000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already exited.
                }

                return false;
            }

            exitCode = process.ExitCode;
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static List<(string Name, Starter Start)> BuildFolderAttempts(string path)
    {
        var attempts = new List<(string Name, Starter Start)>();

        // Total Commander first: it works here and navigates to the folder. Explorer COM is NOT used
        // for folders — it internally starts explorer.exe, which fails with 0xc0000142 on this machine
        // and shows a system error dialog while the COM call hangs.
        var totalCommander = TotalCommanderCandidates.FirstOrDefault(File.Exists);
        if (totalCommander is not null)
        {
            var executable = totalCommander;

            attempts.Add(("Total Commander (/O /T /L)", (out string error) => TryStart(
                () => Process.Start(new ProcessStartInfo(executable, $"/O /T /L=\"{path}\"") { UseShellExecute = false }),
                out error)));

            attempts.Add(("Total Commander (/T /L)", (out string error) => TryStart(
                () => Process.Start(new ProcessStartInfo(executable, $"/T /L=\"{path}\"") { UseShellExecute = false }),
                out error)));

            attempts.Add(("Total Commander (/O /L)", (out string error) => TryStart(
                () => Process.Start(new ProcessStartInfo(executable, $"/O /L=\"{path}\"") { UseShellExecute = false }),
                out error)));

            attempts.Add(("Total Commander (/L)", (out string error) => TryStart(
                () => Process.Start(new ProcessStartInfo(executable, $"/L=\"{path}\"") { UseShellExecute = false }),
                out error)));
        }

        // Explorer only when Total Commander is unavailable or failed.
        attempts.Add(("Проводник", (out string error) =>
        {
            var explorerError = StartExplorerAndCheck(path);
            error = explorerError ?? string.Empty;
            return explorerError is null;
        }));

        attempts.Add(("cmd start", (out string error) => TryStart(
            () => Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"\" \"{path}\"") { UseShellExecute = false }),
            out error)));

        attempts.Add(("оболочка Windows", (out string error) => TryStart(
            () => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }),
            out error)));

        return attempts;
    }

    /// <summary>
    /// Starts explorer.exe and detects the Windows initialization failure (<c>0xc0000142</c>), which
    /// otherwise looks like success because the process object was created.
    /// </summary>
    private static string? StartExplorerAndCheck(string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            if (process is null)
            {
                return "процесс не создан";
            }

            if (process.WaitForExit(700) && process.ExitCode != 0)
            {
                return $"explorer.exe завершился с кодом 0x{process.ExitCode:X8}";
            }

            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    /// <summary>Data folder used for a dedicated browser profile; set once at startup.</summary>
    public static string? ProfileRoot { get; set; }

    /// <summary>Title of the served page; a browser window is only accepted when it shows it.</summary>
    private const string PageTitleMarker = "UE Backup Agent";

    private static bool IsChromium(string executable)
        => Path.GetFileName(executable).ToLowerInvariant() is "chrome.exe" or "msedge.exe" or "brave.exe" or "vivaldi.exe";

    private static bool TryStartBrowser(string executable, string url, out string error)
    {
        var name = Path.GetFileName(executable).ToLowerInvariant();
        var arguments = name switch
        {
            "chrome.exe" or "msedge.exe" or "browser.exe" or "brave.exe" or "vivaldi.exe" => $"--new-window \"{url}\" --no-proxy-server",
            "firefox.exe" => $"-new-window \"{url}\"",
            _ => $"\"{url}\"",
        };

        return TryStartBrowserProcess(executable, arguments, out error);
    }

    /// <summary>
    /// Deletes browser profiles that earlier builds created under the agent data folder. A blank
    /// "Profile 1" instance used to capture every later URL handoff, which is why the page never loaded.
    /// </summary>
    private static void CleanDedicatedProfiles()
    {
        if (string.IsNullOrEmpty(ProfileRoot))
        {
            return;
        }

        try
        {
            var directory = Path.Combine(ProfileRoot, "browser-profile");
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use by a running browser; harmless.
        }
    }

    private static bool TryStartBrowserProcess(string executable, string arguments, out string error)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false });
            if (process is null)
            {
                error = "процесс не создан";
                return false;
            }

            // A browser hands the URL to an already running instance and exits with code 0. A non-zero
            // exit right away means the process could not start at all (for example a restricted
            // launch context where child GUI processes fail with 0xc0000142 or vendor-specific codes).
            if (process.WaitForExit(900) && process.ExitCode != 0)
            {
                error = $"завершился с кодом 0x{process.ExitCode:X8}";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or FileNotFoundException or ObjectDisposedException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryStart(Func<Process?> action, out string error)
    {
        error = string.Empty;
        try
        {
            using var process = action();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or FileNotFoundException or ObjectDisposedException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Reads <c>HKCU\...\UrlAssociations\http\UserChoice</c> and its open command.</summary>
    private static bool TryGetDefaultBrowserCommand(out string command)
    {
        command = string.Empty;

        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice");
            if (choice?.GetValue("ProgId") is not string progId || progId.Length == 0)
            {
                return false;
            }

            using var openCommand = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
            if (openCommand?.GetValue(null) is not string raw || raw.Length == 0)
            {
                return false;
            }

            command = raw;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    private static bool TryExtractExecutable(string command, out string executable)
    {
        executable = string.Empty;
        var trimmed = command.TrimStart();
        string candidate;

        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end <= 1)
            {
                return false;
            }

            candidate = trimmed[1..end];
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            candidate = space < 0 ? trimmed : trimmed[..space];
        }

        if (!File.Exists(candidate))
        {
            return false;
        }

        executable = candidate;
        return true;
    }

    /// <summary>Runs the registered command with the URL substituted for <c>%1</c>.</summary>
    private static bool TryStartCommand(string command, string url, out string error)
    {
        error = string.Empty;

        var trimmed = command.TrimStart();
        string executablePath;
        string rawExecutable;

        if (trimmed.StartsWith('"'))
        {
            var end = trimmed.IndexOf('"', 1);
            if (end <= 1)
            {
                error = "команда браузера не разобрана";
                return false;
            }

            executablePath = trimmed[1..end];
            rawExecutable = trimmed[..(end + 1)];
        }
        else
        {
            var space = trimmed.IndexOf(' ');
            executablePath = space < 0 ? trimmed : trimmed[..space];
            rawExecutable = executablePath;
        }

        var arguments = command[rawExecutable.Length..]
            .Replace("%1", $"\"{url}\"", StringComparison.OrdinalIgnoreCase)
            .Replace("%L", $"\"{url}\"", StringComparison.OrdinalIgnoreCase)
            .Trim();

        if (!File.Exists(executablePath))
        {
            error = $"не найден {executablePath}";
            return false;
        }

        return TryStart(() => Process.Start(new ProcessStartInfo(executablePath, arguments) { UseShellExecute = false }), out error);
    }

    /// <summary>Shell.Application.ShellExecute: the shell runs outside this process and its job.</summary>
    private static bool TryComShellExecute(string url, out string error)
        => TryComAction("Shell.Application", "ShellExecute", new object[] { url, string.Empty, string.Empty, "open", 1 }, out error);

    /// <summary>
    /// Invokes a COM method with a hard timeout. COM activation can block indefinitely when the shell
    /// is unresponsive (observed in restricted contexts), and the UI must never freeze because of it.
    /// </summary>
    private static bool TryComAction(string progId, string method, object[] arguments, out string error)
    {
        error = string.Empty;
        Exception? failure = null;

        var call = Task.Run(() =>
        {
            object? instance = null;
            try
            {
                var type = Type.GetTypeFromProgID(progId);
                if (type is null)
                {
                    failure = new InvalidOperationException($"{progId} недоступен");
                    return false;
                }

                instance = Activator.CreateInstance(type);
                if (instance is null)
                {
                    failure = new InvalidOperationException($"{progId} не создан");
                    return false;
                }

                type.InvokeMember(method, BindingFlags.InvokeMethod, null, instance, arguments);
                return true;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or COMException or TargetInvocationException
                                           or MissingMethodException or InvalidCastException or UnauthorizedAccessException)
            {
                failure = ex;
                return false;
            }
            finally
            {
                if (instance is not null)
                {
                    try
                    {
                        Marshal.FinalReleaseComObject(instance);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        // Already released.
                    }
                }
            }
        });

        if (!call.Wait(TimeSpan.FromSeconds(4)))
        {
            error = "таймаут COM (4 с)";
            return false;
        }

        if (!call.Result)
        {
            error = failure?.Message ?? "вызов не удался";
            return false;
        }

        return true;
    }

    /// <summary>Chrome first, then Edge, then Firefox.</summary>
    private static IEnumerable<string> EnumerateKnownBrowsers()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new[]
        {
            Path.Combine(programFiles, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(programFilesX86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(localAppData, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(programFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(programFiles, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(programFiles, @"Mozilla Firefox\firefox.exe"),
            Path.Combine(programFilesX86, @"Mozilla Firefox\firefox.exe"),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            if (seen.Add(candidate) && File.Exists(candidate))
            {
                yield return candidate;
            }
        }
    }
}
