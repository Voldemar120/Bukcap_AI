using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Engine;

namespace UeBackupAgent.App;

/// <summary>
/// Native project panel: the agent is fully usable without a browser or a file manager, which matters
/// on machines where starting child GUI processes is blocked.
/// </summary>
internal sealed class ProjectsForm : Form
{
    private static readonly Color Accent = Color.FromArgb(10, 132, 255);
    private static readonly Color PageBack = Color.FromArgb(31, 31, 35);
    private static readonly Color TextPrimary = Color.FromArgb(242, 242, 247);
    private static readonly Color TextSecondary = Color.FromArgb(176, 176, 182);
    private static readonly Color Surface = Color.FromArgb(42, 42, 46);
    private static readonly Color BorderColor = Color.FromArgb(84, 84, 92);

    private readonly AgentRuntime _runtime;
    private readonly ListView _list;
    private readonly Label _status;
    private readonly Label _details;
    private readonly ProgressBar _progress;
    private readonly Button _backupButton;
    private readonly Button _refreshButton;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly SynchronizationContext? _uiContext;
    private bool _busy;
    private int _ticks;

    public ProjectsForm(AgentRuntime runtime)
    {
        _runtime = runtime;
        _uiContext = SynchronizationContext.Current;

        Text = "Проекты — UE Backup Agent";
        Icon = AppIcon.Application;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(980, 520);
        MinimumSize = new Size(820, 420);
        BackColor = PageBack;
        Font = new Font("Segoe UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;

        var title = new Label
        {
            Text = "Проекты",
            Font = new Font("Segoe UI", 15F, FontStyle.Bold),
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(20, 16),
        };

        var hint = new Label
        {
            Text = "Выберите проект и создайте бэкап. Двойной клик по строке запускает бэкап.",
            ForeColor = TextSecondary,
            AutoSize = true,
            Location = new Point(20, 60),
        };

        _list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.None,
            BackColor = Surface,
            ForeColor = TextPrimary,
            Location = new Point(20, 104),
            Size = new Size(940, 262),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom,
        };

        _list.Columns.Add("Проект", 220);
        _list.Columns.Add("Последний бэкап", 260);
        _list.Columns.Add("Изменён", 165);
        _list.Columns.Add("Статус", 190);
        _list.DoubleClick += (_, _) => _ = RunBackupAsync(false);

        _status = new Label
        {
            Text = "Готов",
            ForeColor = TextPrimary,
            AutoSize = true,
            Location = new Point(20, 388),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
        };

        _details = new Label
        {
            Text = string.Empty,
            ForeColor = TextSecondary,
            AutoSize = true,
            Location = new Point(20, 408),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
        };

        _progress = new ProgressBar
        {
            Location = new Point(20, 430),
            Size = new Size(940, 8),
            Style = ProgressBarStyle.Continuous,
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom,
            Visible = false,
        };

        _backupButton = CreateButton("Создать бэкап", 20, 452, 160, primary: true);
        _backupButton.Click += (_, _) => _ = RunBackupAsync(false);

        _refreshButton = CreateButton("Обновить", 190, 452, 110);
        _refreshButton.Click += (_, _) => _ = RefreshAsync();

        var settings = CreateButton("Настройки", 310, 452, 120);
        settings.Click += (_, _) => OpenSettings();

        var log = CreateButton("Лог", 440, 452, 80);
        log.Click += (_, _) =>
        {
            try
            {
                using var dialog = new LogDialog(_runtime);
                dialog.ShowDialog(this);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                MessageBox.Show(this, $"Не удалось открыть лог: {ex.Message}", "UE Backup Agent", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };

        var projectFolder = CreateButton("Папка проекта", 530, 452, 170);
        projectFolder.Click += (_, _) => OpenSelectedProjectFolder();

        Controls.AddRange(new Control[]
        {
            title, hint, _list, _status, _details, _progress, _backupButton, _refreshButton, settings, log, projectFolder,
        });

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();

        Shown += (_, _) => _ = RefreshAsync();
        FormClosing += (_, _) => _timer.Stop();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(this);
    }

    private Button CreateButton(string text, int x, int y, int width, bool primary = false)
    {
        var button = new Button
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, 34),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Surface,
            ForeColor = primary ? Color.White : TextPrimary,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false,
        };

        button.FlatAppearance.BorderColor = primary ? Accent : BorderColor;
        button.FlatAppearance.BorderSize = 1;
        return button;
    }

    private string? SelectedProject => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as string : null;

    private async Task RefreshAsync()
    {
        try
        {
            await _runtime.Agent.RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _details.Text = $"Не удалось обновить список: {ex.Message}";
        }

        var projects = _runtime.Agent.Projects;
        var selected = SelectedProject;

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var project in projects)
        {
            var item = new ListViewItem(project.Name) { Tag = project.Name };
            item.SubItems.Add(project.LastBackupVersion ?? "нет");
            item.SubItems.Add(project.LastModifiedUtc is { } modified ? modified.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "—");
            item.SubItems.Add(project.Status);
            if (string.Equals(project.Name, selected, StringComparison.OrdinalIgnoreCase))
            {
                item.Selected = true;
            }

            _list.Items.Add(item);
        }

        _list.EndUpdate();

        if (_list.Items.Count > 0 && _list.SelectedItems.Count == 0)
        {
            _list.Items[0].Selected = true;
        }
    }

    private async Task RunBackupAsync(bool force)
    {
        var name = SelectedProject;
        if (name is null || _busy)
        {
            return;
        }

        if (force && MessageBox.Show(
                this,
                $"Unreal Editor может быть запущен для «{name}».\r\nБэкап будет помечен как неконсистентный. Продолжить?",
                "UE Backup Agent",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        _backupButton.Enabled = false;
        _refreshButton.Enabled = false;
        _status.Text = $"Бэкап «{name}»…";

        try
        {
            var result = await _runtime.Agent.BackupAsync(name, force);
            _status.Text = result.Message;
            _status.ForeColor = result.IsSuccess ? Color.FromArgb(48, 183, 83) : Color.FromArgb(200, 60, 50);
            _details.Text = result.VersionName is null ? string.Empty : $"Версия: {result.VersionName}";

            if (result.Outcome == BackupOutcome.SkippedEditorRunning && !force &&
                MessageBox.Show(
                    this,
                    "Обнаружен запущенный Unreal Editor.\r\nСоздать бэкап всё равно (версия будет помечена как неконсистентная)?",
                    "UE Backup Agent",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                _busy = false;
                _backupButton.Enabled = true;
                _refreshButton.Enabled = true;
                await RunBackupAsync(true);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _status.Text = $"Ошибка: {ex.Message}";
            _status.ForeColor = Color.FromArgb(200, 60, 50);
        }
        finally
        {
            _busy = false;
            _backupButton.Enabled = true;
            _refreshButton.Enabled = true;
            await RefreshAsync();
        }
    }

    private void OpenSettings()
    {
        try
        {
            using var dialog = new SettingsDialog(_runtime);
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _ = RefreshAsync();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _runtime.Log.Error("app.settings", $"Не удалось открыть настройки: {ex}", result: "error");
            MessageBox.Show(
                this,
                $"Не удалось открыть настройки: {ex.Message}",
                "UE Backup Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void OpenSelectedProjectFolder()
    {
        var name = SelectedProject;
        if (name is null)
        {
            MessageBox.Show(
                this,
                "Сначала выберите проект в списке.",
                "UE Backup Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        var directory = _runtime.Agent.Projects
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Path;

        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            var result = ShellLauncher.OpenFolder(directory, _runtime.Log);
            if (result.Success)
            {
                return;
            }

            CopyAndReport(directory, "открыть папку проекта", result.Error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopyAndReport(directory, "открыть папку проекта", ex.Message);
        }
    }

    private void CopyAndReport(string target, string action, string? details)
    {
        try
        {
            Clipboard.SetText(target);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
        {
            // Clipboard may be busy.
        }

        MessageBox.Show(
            this,
            $"Не удалось {action} автоматически.\r\n\r\n{target}\r\n\r\n"
            + "Путь скопирован в буфер обмена — вставьте его в адресную строку проводника или Total Commander."
            + (string.IsNullOrWhiteSpace(details) ? string.Empty : $"\r\n\r\nПричина: {details}"),
            "UE Backup Agent",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void OnTick()
    {
        _ticks++;
        var status = _runtime.Agent.GetStatus();

        var progress = status.Progress;
        if (status.State == AgentState.Copying && progress is not null)
        {
            _progress.Visible = true;
            _progress.Maximum = 100;
            _progress.Value = Math.Clamp((int)progress.Percent, 0, 100);
            _details.Text = $"{progress.FilesCompleted}/{progress.FilesTotal} файлов · {progress.CurrentFile}";
            if (!_busy)
            {
                _status.Text = status.Paused ? "Пауза" : "Копирование…";
                _status.ForeColor = TextPrimary;
            }
        }
        else
        {
            _progress.Visible = false;
        }

        if (_ticks % 30 == 0 && !_busy)
        {
            _ = RefreshAsync();
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _uiContext?.Post(_ => _ = RefreshAsync(), null);
    }
}
