using System.Drawing;
using System.Windows.Forms;
using UeBackupAgent.Core.Bootstrap;

namespace UeBackupAgent.App;

/// <summary>Shows the log tail without the web interface.</summary>
internal sealed class LogDialog : Form
{
    private readonly AgentRuntime _runtime;
    private readonly TextBox _text;

    public LogDialog(AgentRuntime runtime)
    {
        _runtime = runtime;

        Text = "Лог — UE Backup Agent";
        Icon = AppIcon.Application;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(900, 520);
        MinimumSize = new Size(600, 320);
        BackColor = Color.FromArgb(31, 31, 35);
        ForeColor = Color.FromArgb(242, 242, 247);
        Font = new Font("Segoe UI", 9F);

        _text = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = new Font("Consolas", 9F),
            Location = new Point(16, 16),
            Size = new Size(868, 440),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom,
            BackColor = Color.FromArgb(42, 42, 46),
            ForeColor = Color.FromArgb(230, 230, 235),
            BorderStyle = BorderStyle.FixedSingle,
        };

        var refresh = new Button
        {
            Text = "Обновить",
            Location = new Point(16, 466),
            Size = new Size(120, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(50, 50, 56),
            ForeColor = Color.FromArgb(242, 242, 247),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
            UseVisualStyleBackColor = false,
        };
        refresh.FlatAppearance.BorderColor = Color.FromArgb(84, 84, 92);
        refresh.Click += (_, _) => LoadLog();

        var folder = new Button
        {
            Text = "Папка логов",
            Location = new Point(146, 466),
            Size = new Size(140, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(50, 50, 56),
            ForeColor = Color.FromArgb(242, 242, 247),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
            UseVisualStyleBackColor = false,
        };
        folder.FlatAppearance.BorderColor = Color.FromArgb(84, 84, 92);
        folder.Click += (_, _) =>
        {
            var result = ShellLauncher.OpenFolder(_runtime.Paths.LogRoot, _runtime.Log);
            if (result.Success)
            {
                return;
            }

            try
            {
                Clipboard.SetText(_runtime.Paths.LogRoot);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
            {
                // Clipboard may be busy.
            }

            MessageBox.Show(
                this,
                $"Не удалось открыть папку.\r\n\r\n{_runtime.Paths.LogRoot}\r\n\r\nПуть скопирован в буфер обмена.",
                "UE Backup Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        };

        Controls.AddRange(new Control[] { _text, refresh, folder });
        LoadLog();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(this);
    }

    private void LoadLog()
    {
        var lines = _runtime.Log.ReadTail(500);
        _text.Text = lines.Count == 0 ? "(лог пуст)" : string.Join(Environment.NewLine, lines);
        _text.SelectionStart = _text.TextLength;
        _text.ScrollToCaret();
    }
}
