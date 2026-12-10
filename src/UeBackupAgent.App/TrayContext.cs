using System.Diagnostics;
using System.Windows.Forms;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Api;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Session;

namespace UeBackupAgent.App;

/// <summary>
/// Tray presence (R21): state icon (idle / copying / error), menu with open / backup all / exit,
/// and balloon notifications. The web interface is the primary UI; the tray is the entry point.
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly AgentRuntime _runtime;
    private readonly AgentApiServer _server;
    private readonly AppPaths _paths;
    private readonly StatusWindow _window;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly ContextMenuStrip _menu;
    private readonly Icon _idleIcon;
    private readonly Icon _busyIcon;
    private readonly Icon _errorIcon;
    private bool _shuttingDown;

    public TrayContext(
        NotifyIcon icon,
        AgentRuntime runtime,
        AgentApiServer server,
        AppPaths paths,
        StatusWindow window)
    {
        _icon = icon;
        _runtime = runtime;
        _server = server;
        _paths = paths;
        _window = window;

        _idleIcon = AppIcon.ForState(AgentState.Idle);
        _busyIcon = AppIcon.ForState(AgentState.Copying);
        _errorIcon = AppIcon.ForState(AgentState.Error);

        _menu = new ContextMenuStrip();
        var openItem = new ToolStripMenuItem("Открыть интерфейс");
        openItem.Click += (_, _) => OpenInterface();

        var showItem = new ToolStripMenuItem("Показать окно");
        showItem.Click += (_, _) => ShowWindow();

        var projectsItem = new ToolStripMenuItem("Проекты");
        projectsItem.Click += (_, _) => _window.ShowProjects();

        var backupAllItem = new ToolStripMenuItem("Создать бэкап всех");
        backupAllItem.Click += (_, _) => _ = Task.Run(() => _runtime.Agent.BackupAllAsync(false));

        var exitItem = new ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) => ExitThread();

        _menu.Items.Add(openItem);
        _menu.Items.Add(projectsItem);
        _menu.Items.Add(showItem);
        _menu.Items.Add(backupAllItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _icon.ContextMenuStrip = _menu;
        _icon.Text = "UE Backup Agent";
        _icon.Icon = _idleIcon;
        _icon.Visible = true;
        _icon.DoubleClick += (_, _) => ShowWindow();

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => UpdateState();
        _timer.Start();
        UpdateState();

        // Windows 11 keeps new tray icons in the overflow area; a balloon makes the app discoverable.
        try
        {
            _icon.BalloonTipTitle = "UE Backup Agent";
            _icon.BalloonTipText = $"Интерфейс: {_server.Url}{Environment.NewLine}Иконка UE в трее — открыть настройки.";
            _icon.BalloonTipIcon = ToolTipIcon.Info;
            _icon.ShowBalloonTip(8000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            _runtime.Log.Warn("tray.balloon", $"Не удалось показать уведомление: {ex.Message}", result: "warning");
        }
    }

    private void ShowWindow()
    {
        if (_shuttingDown)
        {
            return;
        }

        if (!_window.Visible)
        {
            _window.Show();
        }

        if (_window.WindowState == FormWindowState.Minimized)
        {
            _window.WindowState = FormWindowState.Normal;
        }

        _window.Activate();
        _window.BringToFront();
    }

    private void OpenInterface()
    {
        if (_shuttingDown)
        {
            return;
        }

        // A cache-busting nonce prevents an old tab (with a token from a previous process) from
        // being restored instead of a fresh page.
        var url = $"{_server.Url}/?v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        Task.Run(() =>
        {
            var result = ShellLauncher.OpenUrl(url, _runtime.Log);
            if (result.Success)
            {
                return;
            }

            _window.RequestShow();
            try
            {
                Clipboard.SetText(_server.Url);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
            {
                // Clipboard may be busy.
            }

            MessageBox.Show(
                $"Не удалось открыть браузер автоматически.\r\n\r\n{_server.Url}\r\n\r\n"
                + "Адрес скопирован в буфер обмена — вставьте его в адресную строку (Ctrl+V)."
                + (string.IsNullOrWhiteSpace(result.Error) ? string.Empty : $"\r\n\r\nПричина: {result.Error}"),
                "UE Backup Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        });
    }

    private void UpdateState()
    {
        if (_shuttingDown)
        {
            return;
        }

        var status = _runtime.Agent.GetStatus();
        var text = status.State switch
        {
            AgentState.Copying when status.Paused => "UE Backup Agent — пауза",
            AgentState.Copying => "UE Backup Agent — копирование",
            AgentState.Scanning => "UE Backup Agent — сканирование",
            AgentState.Error => "UE Backup Agent — ошибка",
            _ => "UE Backup Agent — простой",
        };

        _icon.Icon = status.State switch
        {
            AgentState.Copying or AgentState.Scanning => _busyIcon,
            AgentState.Error => _errorIcon,
            _ => _idleIcon,
        };

        if (_icon.Text != text)
        {
            _icon.Text = text.Length <= 63 ? text : text[..63];
        }
    }

    protected override void ExitThreadCore()
    {
        Shutdown();
        base.ExitThreadCore();
    }

    private void Shutdown()
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;

        // Fast, purely visual cleanup on the UI thread.
        TryRun("shutdown.timer", () =>
        {
            _timer.Stop();
            _timer.Dispose();
        });

        TryRun("shutdown.menu", () =>
        {
            _icon.Visible = false;
            _icon.ContextMenuStrip = null;
            _menu.Dispose();
        });

        TryRun("shutdown.window", () =>
        {
            _window.CloseForExit();
            _window.Dispose();
        });

        // Heavy cleanup (scheduler, Kestrel, runtime) is bounded: a stuck operation must never leave
        // the process alive holding the single-instance mutex and port 5089.
        var cleanup = Task.Run(() =>
        {
            TryRun("shutdown.scheduler", () => _runtime.Agent.StopSchedulerAsync().GetAwaiter().GetResult());
            TryRun("shutdown.server", () => _server.DisposeAsync().AsTask().GetAwaiter().GetResult());
            TryRun("shutdown.session", () => new SessionFile(_paths.SessionPath).Delete());
            TryRun("shutdown.runtime", () => _runtime.DisposeAsync().AsTask().GetAwaiter().GetResult());
        });

        if (!cleanup.Wait(TimeSpan.FromSeconds(15)))
        {
            TryRun("shutdown.timeout", () => _runtime.Log.Warn(
                "app.shutdown",
                "Очистка при выходе не завершилась за 15 с — принудительный выход, чтобы освободить порт и блокировку.",
                result: "timeout"));
        }

        TryRun("shutdown.icon", () => _icon.Dispose());

        // Guarantee the process is gone: a hung finalizer or a modal dialog must not keep the mutex.
        Environment.Exit(0);
    }

    private void TryRun(string operation, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                _runtime.Log.Warn(operation, $"Ошибка при завершении: {ex.GetType().Name}: {ex.Message}", result: "warning");
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Logging during shutdown is best effort.
            }
        }
    }
}
