using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// Установщик UE Backup Agent.
// Собирается компилятором из Windows (csc.exe, .NET Framework 4.8) вместе с внедрённым архивом
// приложения, поэтому на целевой машине не нужны ни PowerShell, ни .NET SDK.
// Режимы: обычный (окно установки), --uninstall, --silent.
internal static class Program
{
    private const string AppName = "UE Backup Agent";
    private const string AppExe = "UeBackupAgent.exe";
    private const string Payload = "Payload";
    private const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\UEBackupAgent";

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            ReportFatal(ex, args);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        var silent = Has(args, "--silent");
        var uninstall = Has(args, "--uninstall");
        var finalize = Value(args, "--uninstall-final");
        var target = Value(args, "--target");
        var noShortcuts = Has(args, "--no-shortcuts");
        var noLaunch = Has(args, "--no-launch");
        var removeData = Has(args, "--remove-data");

        if (finalize != null)
        {
            UninstallCore(finalize, removeData, silent);
            return 0;
        }

        if (silent)
        {
            var path = target ?? DefaultTarget();
            if (uninstall) UninstallCore(path, removeData, true);
            else InstallCore(path, !noShortcuts, false, null);
            return 0;
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        if (uninstall)
        {
            UninstallInteractive(target ?? DefaultTarget(), removeData);
            return 0;
        }

        using (var form = new SetupForm(target ?? DefaultTarget(), !noShortcuts, !noLaunch))
        {
            Application.Run(form);
            return 0;
        }
    }

    private static void ReportFatal(Exception exception, string[] args)
    {
        var silent = Has(args, "--silent");
        var text = "UE Backup Agent — ошибка установщика" + Environment.NewLine +
                   DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine +
                   exception.GetType().FullName + ": " + exception.Message + Environment.NewLine +
                   exception.StackTrace;

        var logPath = Path.Combine(Path.GetTempPath(), "ueba-setup-error.txt");
        try { File.WriteAllText(logPath, text, Encoding.UTF8); }
        catch (Exception) { }

        if (!silent)
        {
            MessageBox.Show(
                "Установка не завершена." + Environment.NewLine + Environment.NewLine +
                exception.Message + Environment.NewLine + Environment.NewLine +
                "Подробности: " + logPath,
                "UE Backup Agent", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        else
        {
            try { Console.Error.WriteLine(text); } catch (Exception) { }
        }
    }

    // ------------------------------------------------------------------ установка --

    private static void InstallCore(string targetRoot, bool shortcuts, bool launch, Action<int, string> report)
    {
        Notify(report, 5, "Распаковка файлов…");

        var temp = Path.Combine(Path.GetTempPath(), "ueba-setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Payload))
            {
                if (stream == null) throw new InvalidOperationException("В установщике нет данных приложения.");
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    archive.ExtractToDirectory(temp);
                }
            }

            var source = Path.Combine(temp, "app");
            if (!File.Exists(Path.Combine(source, AppExe))) source = temp;

            Notify(report, 35, "Установка в " + targetRoot);
            Directory.CreateDirectory(targetRoot);
            CopyDirectory(source, targetRoot);

            Notify(report, 65, "Подготовка папок данных…");
            var dataRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UEBackupAgent");
            Directory.CreateDirectory(Path.Combine(dataRoot, "data"));
            Directory.CreateDirectory(Path.Combine(dataRoot, "logs"));
            TrySetUserEnvironment("UEBA_DATA_ROOT", Path.Combine(dataRoot, "data"));
            TrySetUserEnvironment("UEBA_LOG_ROOT", Path.Combine(dataRoot, "logs"));

            var exePath = Path.Combine(targetRoot, AppExe);

            if (shortcuts)
            {
                Notify(report, 80, "Создание ярлыков…");
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"), exePath, targetRoot);
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", AppName + ".lnk"), exePath, targetRoot);
            }

            Notify(report, 90, "Регистрация в списке программ…");
            RegisterUninstall(targetRoot, exePath);

            Notify(report, 100, "Готово");
            if (launch)
            {
                try { Process.Start(new ProcessStartInfo(exePath) { WorkingDirectory = targetRoot, UseShellExecute = true }); }
                catch (Exception) { /* запуск не критичен */ }
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception) { }
        }
    }

    private static void TrySetUserEnvironment(string name, string value)
    {
        try
        {
            Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
        }
        catch (Exception)
        {
            // Пользовательские переменные среды недоступны (ограниченная политика) — не критично.
        }
    }

    private static void RegisterUninstall(string targetRoot, string exePath)
    {
        // Копия установщика рядом с приложением используется как деинсталлятор.
        var uninstaller = Path.Combine(targetRoot, "Uninstall.exe");
        try
        {
            var self = Process.GetCurrentProcess().MainModule.FileName;
            if (!string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase))
                File.Copy(self, uninstaller, true);
        }
        catch (Exception) { }

        // Запись в реестр может быть запрещена политикой: установка от этого не страдает.
        try
        {
            var version = "1.0.0";
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrEmpty(info.ProductVersion)) version = info.ProductVersion;
            }
            catch (Exception) { }

            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
            {
                if (key == null) return;
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", version);
                key.SetValue("Publisher", "UE Backup Agent");
                key.SetValue("InstallLocation", targetRoot);
                key.SetValue("DisplayIcon", exePath);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("UninstallString", "\"" + uninstaller + "\"");
            }
        }
        catch (Exception) { }
    }
    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }

    // ----------------------------------------------------------------- удаление --

    private static void UninstallInteractive(string targetRoot, bool removeData)
    {
        var answer = MessageBox.Show(
            "Удалить " + AppName + "?\r\n\r\nКаталог: " + targetRoot + "\r\nДанные и логи сохранятся.",
            AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        var self = Process.GetCurrentProcess().MainModule.FileName;
        if (self.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
        {
            // Из работающего файла нельзя удалить его же каталог: запускаем копию из TEMP.
            var temp = Path.Combine(Path.GetTempPath(), "UEBA-uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(self, temp, true);
            var args = "--uninstall-final \"" + targetRoot + "\"" + (removeData ? " --remove-data" : string.Empty);
            Process.Start(new ProcessStartInfo(temp, args) { UseShellExecute = false });
            return;
        }

        UninstallCore(targetRoot, removeData, false);
    }

    private static void UninstallCore(string targetRoot, bool removeData, bool silent)
    {
        try
        {
            DeleteShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"));
            DeleteShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", AppName + ".lnk"));

            TrySetUserEnvironment("UEBA_DATA_ROOT", null);
            TrySetUserEnvironment("UEBA_LOG_ROOT", null);

            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); }
            catch (Exception) { }

            if (Directory.Exists(targetRoot))
            {
                // Ждём завершения процесса установщика, чтобы файлы освободились.
                Thread.Sleep(500);
                Directory.Delete(targetRoot, true);
            }

            if (removeData)
            {
                var dataRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UEBackupAgent");
                if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, true);
            }

            if (!silent)
                MessageBox.Show(AppName + " удалён.\r\nДанные и логи сохранены.", AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            if (!silent)
                MessageBox.Show("Не удалось удалить полностью: " + ex.Message, AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---------------------------------------------------------------- ярлыки --

    private static void CreateShortcut(string path, string targetExe, string workingDirectory)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            var shortcut = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
            var shortcutType = shortcut.GetType();
            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe + ",0" });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { AppName });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);

            Marshal.FinalReleaseComObject(shortcut);
            Marshal.FinalReleaseComObject(shell);

            SetRunAsAdministrator(path);
        }
        catch (Exception)
        {
            // Ярлык не критичен для установки.
        }
    }

    /// <summary>Бит 0x20 в байте 0x15 файла .lnk включает «Запуск от имени администратора».</summary>
    private static void SetRunAsAdministrator(string shortcutPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(shortcutPath);
            if (bytes.Length < 0x16) return;
            bytes[0x15] = (byte)(bytes[0x15] | 0x20);
            File.WriteAllBytes(shortcutPath, bytes);
        }
        catch (Exception) { }
    }

    private static void DeleteShortcut(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception) { }
    }

    // --------------------------------------------------------------- служебное --

    private static string DefaultTarget()
    {
        var elevated = IsElevated();
        var root = elevated
            ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        return Path.Combine(root, "UEBackupAgent");
    }

    private static bool IsElevated()
    {
        try
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool RuntimeAvailable(out string details)
    {
        details = string.Empty;
        try
        {
            var startInfo = new ProcessStartInfo("dotnet", "--list-runtimes")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using (var process = Process.Start(startInfo))
            {
                if (process == null)
                {
                    details = "не удалось запустить dotnet";
                    return false;
                }

                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit(10000);

                var hasDesktop = output.IndexOf("Microsoft.WindowsDesktop.App 10.", StringComparison.OrdinalIgnoreCase) >= 0;
                var hasAspNet = output.IndexOf("Microsoft.AspNetCore.App 10.", StringComparison.OrdinalIgnoreCase) >= 0;
                if (hasDesktop && hasAspNet) return true;

                details = !hasDesktop && !hasAspNet
                    ? ".NET Desktop Runtime 10 и ASP.NET Core Runtime 10 не найдены"
                    : !hasDesktop ? "не найден .NET Desktop Runtime 10" : "не найден ASP.NET Core Runtime 10";
                return false;
            }
        }
        catch (Exception ex)
        {
            details = ex.Message;
            return false;
        }
    }

    private static void Notify(Action<int, string> report, int percent, string message)
    {
        if (report != null) report(percent, message);
    }

    private static bool Has(string[] args, string name)
    {
        foreach (var arg in args)
            if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string Value(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }
}

/// <summary>Окно установки: путь, кнопка «Установить», прогресс, результат.</summary>
internal sealed class SetupForm : Form
{
    private readonly string _target;
    private readonly bool _shortcuts;
    private readonly bool _launch;
    private readonly Label _status;
    private readonly ProgressBar _progress;
    private readonly Button _action;
    private bool _done;

    public SetupForm(string target, bool shortcuts, bool launch)
    {
        _target = target;
        _shortcuts = shortcuts;
        _launch = launch;

        Text = "Установка " + "UE Backup Agent";
        ClientSize = new Size(560, 300);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(24, 24, 27);
        ForeColor = Color.FromArgb(244, 244, 245);
        Font = new Font("Segoe UI", 9F);

        var title = new Label
        {
            Text = "UE Backup Agent",
            Font = new Font("Segoe UI", 18F, FontStyle.Bold),
            ForeColor = Color.FromArgb(244, 244, 245),
            AutoSize = true,
            Location = new Point(24, 20),
        };

        var subtitle = new Label
        {
            Text = "Агент резервного копирования проектов Unreal Engine",
            ForeColor = Color.FromArgb(161, 161, 170),
            AutoSize = true,
            Location = new Point(26, 58),
        };

        var pathCaption = new Label
        {
            Text = "Каталог установки",
            ForeColor = Color.FromArgb(124, 124, 134),
            AutoSize = true,
            Location = new Point(26, 96),
        };

        var pathValue = new Label
        {
            Text = target,
            ForeColor = Color.FromArgb(244, 244, 245),
            AutoEllipsis = true,
            Size = new Size(500, 20),
            Location = new Point(26, 116),
        };

        _status = new Label
        {
            Text = "Нажмите «Установить», чтобы продолжить.",
            ForeColor = Color.FromArgb(161, 161, 170),
            AutoEllipsis = true,
            Size = new Size(500, 20),
            Location = new Point(26, 152),
        };

        _progress = new ProgressBar
        {
            Location = new Point(26, 178),
            Size = new Size(508, 10),
            Style = ProgressBarStyle.Continuous,
        };

        _action = new Button
        {
            Text = "Установить",
            Location = new Point(334, 214),
            Size = new Size(200, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(10, 132, 255),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            UseVisualStyleBackColor = false,
        };
        _action.FlatAppearance.BorderSize = 0;
        _action.Click += OnAction;

        var cancel = new Button
        {
            Text = "Отмена",
            Location = new Point(234, 214),
            Size = new Size(90, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(50, 50, 56),
            ForeColor = Color.FromArgb(244, 244, 245),
            UseVisualStyleBackColor = false,
            DialogResult = DialogResult.Cancel,
        };
        cancel.FlatAppearance.BorderColor = Color.FromArgb(84, 84, 92);
        CancelButton = cancel;

        var hint = new Label
        {
            Text = "Данные и логи: %LOCALAPPDATA%\\UEBackupAgent",
            ForeColor = Color.FromArgb(124, 124, 134),
            AutoSize = true,
            Location = new Point(26, 268),
        };

        Controls.AddRange(new Control[] { title, subtitle, pathCaption, pathValue, _status, _progress, _action, cancel, hint });
    }

    private void OnAction(object sender, EventArgs e)
    {
        if (_done)
        {
            Close();
            return;
        }

        string details;
        if (!Program.RuntimeAvailable(out details))
        {
            var proceed = MessageBox.Show(
                "На этом компьютере " + details + ".\r\n\r\nПриложение не запустится, пока не будут установлены:\r\n" +
                "• .NET Desktop Runtime 10\r\n• ASP.NET Core Runtime 10\r\n\r\nУстановить файлы всё равно?",
                "UE Backup Agent", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (proceed != DialogResult.Yes) return;
        }

        _action.Enabled = false;
        _progress.Value = 0;

        var thread = new Thread(() =>
        {
            try
            {
                ProgramAccess.Install(_target, _shortcuts, _launch, (percent, message) => BeginInvoke(new Action(() =>
                {
                    _progress.Value = Math.Max(0, Math.Min(100, percent));
                    _status.Text = message;
                })));
                BeginInvoke(new Action(() =>
                {
                    _done = true;
                    _status.Text = "Готово. Ярлык «UE Backup Agent» на рабочем столе.";
                    _action.Text = "Закрыть";
                    _action.Enabled = true;
                    _progress.Value = 100;
                }));
            }
            catch (Exception ex)
            {
                BeginInvoke(new Action(() =>
                {
                    _status.Text = "Ошибка установки";
                    _action.Enabled = true;
                    MessageBox.Show("Установка не завершена: " + ex.Message, "UE Backup Agent",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }));
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
    }
}

/// <summary>Доступ к закрытому методу установки из формы.</summary>
internal static class ProgramAccess
{
    public static void Install(string target, bool shortcuts, bool launch, Action<int, string> report)
    {
        var method = typeof(Program).GetMethod("InstallCore", BindingFlags.NonPublic | BindingFlags.Static);
        method.Invoke(null, new object[] { target, shortcuts, launch, report });
    }
}
