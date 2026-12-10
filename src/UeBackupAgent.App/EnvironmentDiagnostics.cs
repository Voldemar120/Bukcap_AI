using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UeBackupAgent.App;

/// <summary>
/// Collects environment facts that explain why starting a browser or Explorer from this process fails
/// (for example "процесс завершился с кодом 0x80000003" or "0xc0000142"). The report is written to the
/// log folder so it can be attached to a bug report without exposing secrets.
/// </summary>
internal static class EnvironmentDiagnostics
{
    public static string Run(string dataRoot, string logRoot)
    {
        var report = new StringBuilder();
        var stamp = DateTimeOffset.Now;
        report.AppendLine($"UE Backup Agent — диагностика окружения {stamp:yyyy-MM-dd HH:mm:ss zzz}");
        report.AppendLine(new string('-', 78));

        // Every section is guarded: a partial report is far more useful than no report at all.
        Guard(report, "Процесс и токен", () => AppendIdentity(report));
        Guard(report, "Переменные окружения", () => AppendEnvironment(report));
        Guard(report, "Политики Windows", () => AppendPolicies(report, dataRoot));
        Guard(report, "Проверка записи", () => AppendWriteChecks(report, dataRoot, logRoot));
        Guard(report, "Дочерние процессы", () => AppendChildProcessChecks(report, dataRoot));
        Guard(report, "Браузеры", () => AppendBrowserChecks(report, dataRoot));

        report.AppendLine(new string('-', 78));
        report.AppendLine("Конец отчёта.");

        Directory.CreateDirectory(logRoot);
        var path = Path.Combine(logRoot, $"diagnostic-{stamp:yyyyMMdd-HHmmss}.txt");
        File.WriteAllText(path, report.ToString(), Encoding.UTF8);
        report.AppendLine($"Отчёт сохранён: {path}");
        return report.ToString();
    }

    private static void Guard(StringBuilder report, string section, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            report.AppendLine($"[{section}] ОШИБКА СБОРА: {ex.GetType().Name}: {ex.Message}");
            report.AppendLine();
        }
    }

    private static void AppendIdentity(StringBuilder report)
    {
        report.AppendLine("[Процесс и токен]");

        using var process = Process.GetCurrentProcess();
        report.AppendLine($"exe            : {Environment.ProcessPath}");
        report.AppendLine($"pid            : {process.Id}");
        report.AppendLine($"сессия Windows : {process.SessionId}");
        report.AppendLine($"elevated       : {IsElevated()}");
        report.AppendLine($"в job-объекте  : {IsInJob()}");
        report.AppendLine($"AppContainer   : {IsAppContainer()}");
        report.AppendLine($"целостность    : {GetIntegrityLevel()}");
        report.AppendLine($"пользователь   : {WindowsIdentity.GetCurrent().Name}");
        report.AppendLine($"SID            : {WindowsIdentity.GetCurrent().User?.Value}");
        report.AppendLine($"ОС             : {Environment.OSVersion}");
        report.AppendLine($"64-бит процесс : {Environment.Is64BitProcess}");
        report.AppendLine($"CLR            : {Environment.Version}");
        report.AppendLine();
    }

    private static void AppendEnvironment(StringBuilder report)
    {
        report.AppendLine("[Переменные окружения]");
        foreach (var name in new[] { "USERPROFILE", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "SystemRoot", "USERNAME", "USERDOMAIN" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            report.AppendLine($"{name,-13}: {(string.IsNullOrEmpty(value) ? "(не задано)" : value)}");
        }

        report.AppendLine($"текущий каталог: {Environment.CurrentDirectory}");
        report.AppendLine($"PATH (длина)   : {Environment.GetEnvironmentVariable("PATH")?.Length ?? 0}");
        report.AppendLine();
    }

    /// <summary>
    /// Returns the integrity level of the current process ("Low", "Medium", "High", "System" or
    /// "неизвестно"). A sandboxed process runs at Low integrity and cannot write to the user profile or
    /// open the running browser's channel, so browsers started from it fail immediately.
    /// </summary>
    public static string GetIntegrity(string? workDirectory = null)
    {
        try
        {
            // The temp folder of a restricted process is often read-only, so the probe file goes to the
            // agent data folder when one is known.
            var directory = !string.IsNullOrEmpty(workDirectory) && Directory.Exists(workDirectory)
                ? workDirectory
                : Path.GetTempPath();

            var file = Path.Combine(directory, $"ueba-integrity-{Guid.NewGuid():N}.txt");
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c whoami /groups /fo csv > \"{file}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using (var process = Process.Start(startInfo))
            {
                if (process is null || !process.WaitForExit(5000))
                {
                    try { process?.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    return "неизвестно";
                }
            }

            if (!File.Exists(file))
            {
                return "неизвестно";
            }

            var text = File.ReadAllText(file);
            File.Delete(file);

            return MapIntegrity(text);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "неизвестно";
        }
    }

    private static string MapIntegrity(string whoamiCsv)
    {
        var match = System.Text.RegularExpressions.Regex.Match(whoamiCsv, @"S-1-16-(?<rid>\d+)");
        if (!match.Success)
        {
            return "неизвестно";
        }

        return match.Groups["rid"].Value switch
        {
            "4096" => "Low",
            "8192" => "Medium",
            "8448" => "Medium Plus",
            "12288" => "High",
            "16384" => "System",
            var other => $"неизвестно (S-1-16-{other})",
        };
    }

    private static void AppendPolicies(StringBuilder report, string dataRoot)
    {
        report.AppendLine("[Политики Windows]");
        var executable = Path.GetFileName(Environment.ProcessPath ?? "UeBackupAgent.exe");

        // whoami /groups is authoritative for the process integrity label and needs no elevation. The
        // integrity SID (S-1-16-…) is language-independent, unlike the localized group name.
        report.AppendLine("Уровень целостности (S-1-16-…):");
        report.AppendLine(Indent(RunPowerShell(
            "whoami /groups /fo csv | Select-String 'S-1-16-' | ForEach-Object { $_.Line }",
            dataRoot) ?? "(не удалось получить)"));
        report.AppendLine($"    → интерпретация: {GetIntegrity(dataRoot)}");

        report.AppendLine("Exploit Protection из реестра (IFEO для этого exe):");
        report.AppendLine(Indent(ReadIfeoMitigations(executable)));

        report.AppendLine("Exploit Protection, действующий профиль процесса:");
        report.AppendLine(Indent(RunPowerShell(
            "Get-ProcessMitigation -Name $env:UEBA_DIAG_PROC | Out-String",
            dataRoot, processName: Path.GetFileNameWithoutExtension(executable)) ?? "(не удалось получить)"));

        report.AppendLine("Defender: Controlled Folder Access и правила ASR:");
        report.AppendLine(Indent(RunPowerShell(
            "Get-MpPreference | Select-Object EnableControlledFolderAccess, AttackSurfaceReductionRules_Ids, AttackSurfaceReductionRules_Actions | Format-List | Out-String",
            dataRoot) ?? "(не удалось получить)"));

        report.AppendLine("AppLocker (действующая политика):");
        report.AppendLine(Indent(RunPowerShell(
            "& { try { Get-AppLockerPolicy -Effective -Xml } catch { 'AppLocker недоступен: ' + $_.Exception.Message } }",
            dataRoot) ?? "(не удалось получить)"));

        report.AppendLine();
    }

    /// <summary>Reads per-program mitigation values that Windows keeps in the IFEO registry key.</summary>
    private static string ReadIfeoMitigations(string executable)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\" + executable);

            if (key is null)
            {
                return "(запись IFEO отсутствует — для этого exe отдельных митигаций нет)";
            }

            var lines = new List<string>();
            foreach (var name in key.GetValueNames())
            {
                lines.Add($"{name} = {key.GetValue(name)}");
            }

            return lines.Count == 0
                ? "(запись IFEO пуста — для этого exe отдельных митигаций нет)"
                : string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return $"(нет доступа к реестру: {ex.Message})";
        }
    }

    /// <summary>
    /// Runs a PowerShell snippet and reads its output from a file. A file is used instead of a pipe so
    /// the probe also works in restricted environments where named pipes are unavailable. Errors are
    /// captured into the same file instead of being lost.
    /// </summary>
    private static string? RunPowerShell(string command, string dataRoot, string? processName = null)
    {
        try
        {
            Directory.CreateDirectory(dataRoot);
            var outputFile = Path.Combine(dataRoot, $"policy-{Guid.NewGuid():N}.txt");
            var arguments =
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{command} 2>&1 | Out-File -FilePath '{outputFile}' -Encoding UTF8\"";

            var startInfo = new ProcessStartInfo("powershell.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            if (!string.IsNullOrEmpty(processName))
            {
                startInfo.Environment["UEBA_DIAG_PROC"] = processName;
            }

            using var process = Process.Start(startInfo);

            if (process is null)
            {
                return null;
            }

            if (!process.WaitForExit(20000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return "(таймаут)";
            }

            if (!File.Exists(outputFile))
            {
                return "(нет вывода)";
            }

            var text = File.ReadAllText(outputFile).Trim();
            File.Delete(outputFile);
            return text.Length == 0 ? "(пусто)" : text;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"(ошибка проверки: {ex.Message})";
        }
    }

    private static string Indent(string text)
    {
        var builder = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            builder.Append("    ").AppendLine(line.TrimEnd('\r'));
        }

        return builder.ToString().TrimEnd();
    }

    private static void AppendWriteChecks(StringBuilder report, string dataRoot, string logRoot)
    {
        report.AppendLine("[Проверка записи]");
        foreach (var (name, directory) in new[]
                 {
                     ("data", dataRoot),
                     ("logs", logRoot),
                     ("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
                     ("%TEMP%", Path.GetTempPath()),
                 })
        {
            report.AppendLine($"{name,-15}: {ProbeWrite(directory)}");
        }

        report.AppendLine();
    }

    private static void AppendChildProcessChecks(StringBuilder report, string dataRoot)
    {
        report.AppendLine("[Дочерние процессы]");

        var probeFile = Path.Combine(dataRoot, $"child-probe-{Guid.NewGuid():N}.txt");
        try
        {
            Directory.CreateDirectory(dataRoot);
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c echo ok>\"{probeFile}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = false,
                RedirectStandardOutput = false,
            };

            using var process = Process.Start(startInfo);
            var exited = process is not null && process.WaitForExit(5000);
            var contents = File.Exists(probeFile) ? File.ReadAllText(probeFile).Trim() : "(файл не создан)";
            report.AppendLine($"cmd.exe запуск : {(process is null ? "процесс не создан" : "создан")}, выход={exited switch { true => process!.ExitCode.ToString(), false => "таймаут", }}, файл={contents}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            report.AppendLine($"cmd.exe запуск : ошибка {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { File.Delete(probeFile); } catch (IOException) { /* ignore */ }
        }

        report.AppendLine($"Explorer.exe   : {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")}");
        report.AppendLine();
    }

    private static void AppendBrowserChecks(StringBuilder report, string dataRoot)
    {
        report.AppendLine("[Браузеры]");

        foreach (var browser in EnumerateBrowsers())
        {
            report.AppendLine($"--- {browser.Name} ({browser.Path})");

            try
            {
                var info = FileVersionInfo.GetVersionInfo(browser.Path);
                report.AppendLine($"версия         : {info.FileVersion ?? info.ProductVersion ?? "неизвестно"}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.AppendLine($"версия         : ошибка чтения {ex.Message}");
            }

            if (browser.ProfileDirectory is not null)
            {
                report.AppendLine($"профиль        : {browser.ProfileDirectory}");
                report.AppendLine($"профиль доступ : {ProbeProfile(browser.ProfileDirectory)}");
            }

            report.AppendLine($"запуск (свой профиль): {TryLaunch(browser.Path, dataRoot)}");
            report.AppendLine($"запуск (обычный)     : {TryLaunch(browser.Path, dataRoot, profileRoot: null)}");
        }

        report.AppendLine();
    }

    private static string ProbeProfile(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return "каталога нет";
            }

            var lockFile = Path.Combine(directory, "Local State");
            if (!File.Exists(lockFile))
            {
                return "нет файла Local State";
            }

            using var stream = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return $"открыт на чтение/запись, {stream.Length} байт";
        }
        catch (UnauthorizedAccessException ex)
        {
            return $"доступ запрещён: {ex.Message}";
        }
        catch (IOException ex)
        {
            return $"ошибка ввода-вывода: {ex.Message}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"ошибка проверки: {ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>Starts a browser with a dedicated profile (or the normal one) and reports the first outcome.</summary>
    private static string TryLaunch(string executable, string dataRoot, string? profileRoot = null)
    {
        try
        {
            var arguments = new StringBuilder("--new-window about:blank");
            if (profileRoot is not null)
            {
                var profile = Path.Combine(dataRoot, "browser-profile", "diagnostic");
                Directory.CreateDirectory(profile);
                arguments.Append($" --user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check");
            }

            using var process = Process.Start(new ProcessStartInfo(executable, arguments.ToString()) { UseShellExecute = false });
            if (process is null)
            {
                return "процесс не создан";
            }

            var appeared = WindowProbe.WaitForBrowserWindow(WindowProbe.CaptureVisibleWindows(), TimeSpan.FromSeconds(3));
            if (process.WaitForExit(500))
            {
                return $"завершился с кодом 0x{process.ExitCode:X8}, окно={appeared}";
            }

            return $"работает (pid {process.Id}), окно={appeared}";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return $"ошибка запуска {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static string ProbeWrite(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return "путь не определён";
        }

        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, $"write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return $"ok ({directory})";
        }
        catch (UnauthorizedAccessException ex)
        {
            return $"запрещено ({ex.Message})";
        }
        catch (IOException ex)
        {
            return $"ошибка ({ex.Message})";
        }
    }

    private static IEnumerable<(string Name, string Path, string? ProfileDirectory)> EnumerateBrowsers()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var candidates = new (string Name, string Path, string? ProfileDirectory)[]
        {
            ("Chrome", Path.Combine(programFiles, @"Google\Chrome\Application\chrome.exe"), Path.Combine(localAppData, @"Google\Chrome\User Data")),
            ("Chrome (x86)", Path.Combine(programFilesX86, @"Google\Chrome\Application\chrome.exe"), Path.Combine(localAppData, @"Google\Chrome\User Data")),
            ("Edge", Path.Combine(programFilesX86, @"Microsoft\Edge\Application\msedge.exe"), Path.Combine(localAppData, @"Microsoft\Edge\User Data")),
            ("Yandex", Path.Combine(localAppData, @"Yandex\YandexBrowser\Application\browser.exe"), Path.Combine(localAppData, @"Yandex\YandexBrowser\User Data")),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate.Path))
            {
                yield return candidate;
            }
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsInJob()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            return IsProcessInJob(process.Handle, IntPtr.Zero, out var inJob) && inJob;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsAppContainer()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            if (!OpenProcessToken(process.Handle, 0x0008 /* TOKEN_QUERY */, out var token))
            {
                return false;
            }

            using (token)
            {
                var size = sizeof(int);
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token.DangerousGetHandle(), 29 /* TokenIsAppContainer */, buffer, size, out _))
                    {
                        return false;
                    }

                    return Marshal.ReadInt32(buffer) != 0;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException)
        {
            return false;
        }
    }

    private static string GetIntegrityLevel()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            if (!OpenProcessToken(process.Handle, 0x0008 /* TOKEN_QUERY */, out var token))
            {
                return "неизвестно (нет доступа к токену)";
            }

            using (token)
            {
                GetTokenInformation(token.DangerousGetHandle(), 25 /* TokenIntegrityLevel */, IntPtr.Zero, 0, out var size);
                if (size <= 0)
                {
                    return "неизвестно";
                }

                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token.DangerousGetHandle(), 25, buffer, size, out _))
                    {
                        return "неизвестно";
                    }

                    var sidPointer = Marshal.ReadIntPtr(buffer);
                    var subAuthorityCount = Marshal.ReadByte(sidPointer, 1);
                    var rid = (uint)Marshal.ReadInt32(sidPointer, 8 + (subAuthorityCount - 1) * 4);

                    return rid switch
                    {
                        0x0000 => "Untrusted",
                        0x1000 => "Low",
                        0x2000 => "Medium",
                        0x2100 => "Medium Plus",
                        0x3000 => "High",
                        0x4000 => "System",
                        _ => $"0x{rid:X4}",
                    };
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException)
        {
            return "неизвестно";
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr processHandle, IntPtr jobHandle, [MarshalAs(UnmanagedType.Bool)] out bool inJob);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr information, int length, out int returnLength);

    private sealed class SafeTokenHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeTokenHandle()
            : base(true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
