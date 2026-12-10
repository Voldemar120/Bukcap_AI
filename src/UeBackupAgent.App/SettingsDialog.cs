using System.Drawing;
using System.Windows.Forms;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Config;
using UeBackupAgent.Core.Windows;

namespace UeBackupAgent.App;

/// <summary>Native settings editor: works without the web interface.</summary>
internal sealed class SettingsDialog : Form
{
    private readonly AgentRuntime _runtime;
    private readonly TextBox _roots;
    private readonly TextBox _share;
    private readonly NumericUpDown _interval;
    private readonly NumericUpDown _stale;
    private readonly NumericUpDown _retention;
    private readonly NumericUpDown _depth;
    private readonly NumericUpDown _port;
    private readonly TextBox _excludedFolders;
    private readonly TextBox _excludedPlugins;
    private readonly CheckBox _autoStart;
    private readonly Label _error;
    private readonly Button _save;

    public SettingsDialog(AgentRuntime runtime)
    {
        _runtime = runtime;
        var config = runtime.Config;

        Text = "Настройки — UE Backup Agent";
        Icon = AppIcon.Application;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(680, 540);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = Color.FromArgb(31, 31, 35);
        ForeColor = Color.FromArgb(242, 242, 247);
        Font = new Font("Segoe UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;

        _roots = AddText(this, "Корневые папки проектов (по одной в строке)", 20, 16, 640, 66, multiline: true, string.Join(Environment.NewLine, config.ProjectRoots));
        _share = AddText(this, "Каталог бэкапов (шара)", 20, 112, 640, 26, multiline: false, config.ShareRoot);

        _interval = AddNumber(this, "Интервал проверки, часы", 20, 168, config.IntervalHours, 1, 168);
        _stale = AddNumber(this, "Порог «давно не бэкапили», дней", 350, 168, config.StaleDays, 0, 365);
        _retention = AddNumber(this, "Хранение версий, дней", 20, 224, config.RetentionDays, 1, 3650);
        _depth = AddNumber(this, "Глубина поиска проектов", 350, 224, config.MaxScanDepth, 0, 16);
        _port = AddNumber(this, "Порт веб-интерфейса (нужен перезапуск)", 20, 280, config.Port, 1024, 65535);

        _excludedFolders = AddText(this, "Исключённые папки (дополнительно)", 20, 336, 310, 48, multiline: true, string.Join(Environment.NewLine, config.ExcludedFolders));
        _excludedPlugins = AddText(this, "Исключённые плагины", 350, 336, 310, 48, multiline: true, string.Join(Environment.NewLine, config.ExcludedPlugins));

        _autoStart = new CheckBox
        {
            Text = "Запускать при входе в Windows",
            Checked = config.AutoStart,
            AutoSize = true,
            ForeColor = Color.FromArgb(242, 242, 247),
            Location = new Point(20, 404),
        };

        _error = new Label
        {
            Text = string.Empty,
            ForeColor = Color.FromArgb(255, 105, 97),
            AutoSize = false,
            Size = new Size(640, 44),
            Location = new Point(20, 430),
        };

        _save = new Button
        {
            Text = "Сохранить",
            Location = new Point(430, 486),
            Size = new Size(110, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(10, 132, 255),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            UseVisualStyleBackColor = false,
        };
        _save.FlatAppearance.BorderColor = Color.FromArgb(10, 132, 255);
        _save.Click += (_, _) => SaveSettings();

        var cancel = new Button
        {
            Text = "Отмена",
            Location = new Point(550, 486),
            Size = new Size(110, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(50, 50, 56),
            ForeColor = Color.FromArgb(242, 242, 247),
            DialogResult = DialogResult.Cancel,
            UseVisualStyleBackColor = false,
        };
        cancel.FlatAppearance.BorderColor = Color.FromArgb(84, 84, 92);

        Controls.AddRange(new Control[] { _autoStart, _error, _save, cancel });
        AcceptButton = _save;
        CancelButton = cancel;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(this);
    }

    private TextBox AddText(Form form, string caption, int x, int y, int width, int height, bool multiline, string value)
    {
        var label = new Label { Text = caption, AutoSize = true, Location = new Point(x, y), ForeColor = Color.FromArgb(176, 176, 182) };
        var box = new TextBox
        {
            Text = value,
            Location = new Point(x, y + 20),
            Size = new Size(width, multiline ? height : 24),
            Multiline = multiline,
            ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None,
            BackColor = Color.FromArgb(42, 42, 46),
            ForeColor = Color.FromArgb(242, 242, 247),
            BorderStyle = BorderStyle.FixedSingle,
        };

        form.Controls.Add(label);
        form.Controls.Add(box);
        return box;
    }

    private NumericUpDown AddNumber(Form form, string caption, int x, int y, int value, int min, int max)
    {
        var label = new Label { Text = caption, AutoSize = true, Location = new Point(x, y), ForeColor = Color.FromArgb(176, 176, 182) };
        var box = new NumericUpDown
        {
            // Minimum/Maximum must be set before Value: the default Maximum is 100, so a port such as
            // 5089 would throw ArgumentOutOfRangeException in the initializer.
            Minimum = min,
            Maximum = max,
            Location = new Point(x, y + 20),
            Size = new Size(180, 24),
            BackColor = Color.FromArgb(42, 42, 46),
            ForeColor = Color.FromArgb(242, 242, 247),
            BorderStyle = BorderStyle.FixedSingle,
        };

        box.Value = Math.Clamp(value, min, max);

        form.Controls.Add(label);
        form.Controls.Add(box);
        return box;
    }

    private async void SaveSettings()
    {
        _save.Enabled = false;
        _error.Text = string.Empty;

        try
        {
            var config = new AppConfig
            {
                SchemaVersion = AppConfig.CurrentSchemaVersion,
                ProjectRoots = SplitLines(_roots.Text),
                ShareRoot = _share.Text.Trim(),
                IntervalHours = (int)_interval.Value,
                StaleDays = (int)_stale.Value,
                RetentionDays = (int)_retention.Value,
                MaxScanDepth = (int)_depth.Value,
                Port = (int)_port.Value,
                ExcludedFolders = SplitLines(_excludedFolders.Text),
                ExcludedPlugins = SplitLines(_excludedPlugins.Text),
                AutoStart = _autoStart.Checked,
                ShareUser = _runtime.Config.ShareUser,
            };

            var validation = config.Validate();
            if (!validation.IsValid)
            {
                _error.Text = validation.Summary;
                return;
            }

            await _runtime.Agent.UpdateConfigAsync(config);

            try
            {
                var manager = new AutostartManager();
                var executable = Environment.ProcessPath ?? Application.ExecutablePath;
                if (manager.IsEnabled() != config.AutoStart)
                {
                    manager.SetEnabled(config.AutoStart, executable);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
            {
                _runtime.Log.Warn("autostart", $"Не удалось изменить автозапуск: {ex.Message}", result: "warning");
            }

            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _error.Text = ex.Message;
        }
        finally
        {
            _save.Enabled = true;
        }
    }

    private static List<string> SplitLines(string text)
        => text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
}
