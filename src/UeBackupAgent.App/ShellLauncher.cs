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
    public sealed record OpenResult(bool Success, string Method, string? Error);

    private delegate bool Starter(out string error);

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

            if (!WindowProbe.WaitForBrowserWindow(baseline, TimeSpan.FromSeconds(6)))
            {
                failures.Add($"{attempt.Name}: окно не появилось");
                log.Warn("shell.url.try", $"Окно не появилось после ({attempt.Name}).", path: url, result: "failed");
                continue;
            }

            log.Info("shell.url", $"Интерфейс открыт: {attempt.Name}.", path: url, result: "success");
            return new OpenResult(true, attempt.Name, null);
        }

        var error = string.Join("; ", failures);
        log.Warn("shell.url", $"Не удалось открыть браузер: {error}", path: url, result: "failed");
        return new OpenResult(false, "none", error);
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

    private static List<(string Name, Starter Start)> BuildUrlAttempts(string url)
    {
        var attempts = new List<(string Name, Starter Start)>();

        // 1. Explorer COM first: the shell runs outside this process (and outside its job), so the
        //    browser starts in a normal context even when direct child processes fail to initialize
        //    (0x80000003 / 0x15 observed from this process).
        attempts.Add(("Explorer COM (ShellExecute)", (out string error) => TryComShellExecute(url, out error)));

        // 2. Chrome (preferred), then the other known browsers with an explicit new window.
        foreach (var browser in EnumerateKnownBrowsers())
        {
            var executable = browser;
            attempts.Add(($"{Path.GetFileName(executable)} (--new-window)", (out string error) => TryStartBrowser(executable, url, out error)));
        }

        if (TryGetDefaultBrowserCommand(out var command) && TryExtractExecutable(command, out var defaultBrowser))
        {
            var browser = defaultBrowser;
            attempts.Add(($"браузер по умолчанию ({Path.GetFileName(browser)}) --new-window", (out string error) => TryStartBrowser(browser, url, out error)));
            attempts.Add(("команда браузера из реестра", (out string error) => TryStartCommand(command, url, out error)));
        }

        attempts.Add(("оболочка Windows", (out string error) => TryStart(
            () => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }),
            out error)));

        attempts.Add(("explorer.exe", (out string error) =>
        {
            var explorerError = StartExplorerAndCheck(url);
            error = explorerError ?? string.Empty;
            return explorerError is null;
        }));

        return attempts;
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

    private static bool TryStartBrowser(string executable, string url, out string error)
    {
        var name = Path.GetFileName(executable).ToLowerInvariant();
        var arguments = name switch
        {
            "chrome.exe" or "msedge.exe" or "browser.exe" or "brave.exe" or "vivaldi.exe" => $"--new-window \"{url}\"",
            "firefox.exe" => $"-new-window \"{url}\"",
            _ => $"\"{url}\"",
        };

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
