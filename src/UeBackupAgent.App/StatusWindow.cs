using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using UeBackupAgent.Core;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Bootstrap;

namespace UeBackupAgent.App;

/// <summary>
/// Status window in an Apple-like "liquid glass" style: rounded borderless window, soft cards,
/// pill buttons and traffic lights. All text is measured inside its card, so nothing is clipped even
/// with long paths or at high DPI. The window is the visible entry point of the agent.
/// </summary>
internal sealed class StatusWindow : Form
{
    private const int BaseWidth = 660;
    private const int BaseHeight = 386;

    private static readonly Color BackgroundTop = Color.FromArgb(31, 31, 35);
    private static readonly Color BackgroundBottom = Color.FromArgb(21, 21, 23);
    private static readonly Color CardFill = Color.FromArgb(42, 42, 46);
    private static readonly Color CardBorder = Color.FromArgb(58, 58, 62);
    private static readonly Color TextPrimary = Color.FromArgb(242, 242, 247);
    private static readonly Color TextSecondary = Color.FromArgb(176, 176, 182);
    private static readonly Color TextTertiary = Color.FromArgb(142, 142, 147);
    private static readonly Color Accent = Color.FromArgb(10, 132, 255);
    private static readonly Color Success = Color.FromArgb(48, 209, 88);
    private static readonly Color Warning = Color.FromArgb(255, 159, 10);
    private static readonly Color Danger = Color.FromArgb(255, 69, 58);

    private readonly AgentRuntime _runtime;
    private readonly string _interfaceUrl;
    /// <summary>
    /// Browser-facing URL: <c>localhost</c> instead of <c>127.0.0.1</c>, because corporate proxy bypass
    /// lists often include localhost but not the raw loopback IP, which leaves the tab blank.
    /// </summary>
    private readonly string _browserUrl;
    private readonly string _dataRoot;

    private readonly System.Windows.Forms.Timer _timer;
    private readonly SynchronizationContext? _uiContext;
    private readonly PillButton _openButton;
    private readonly PillButton _folderButton;
    private readonly PillButton _collapseButton;
    private readonly PillButton _exitButton;

    private Font _statusFont = null!;
    private Font _metaFont = null!;
    private Font _captionFont = null!;
    private Font _urlFont = null!;
    private Font _footnoteFont = null!;

    private float _scale = 1f;
    private RectangleF _urlRect;
    private RectangleF _copyRect;
    private bool _hoverUrl;
    private bool _hoverCopy;
    private DateTimeOffset _copyHintUntil = DateTimeOffset.MinValue;
    private string? _actionHint;
    private string? _contextWarning;
    private ProjectsForm? _projectsForm;

    private string _statusText = "Простой";
    private string _statusMeta = string.Empty;
    private string _statusNext = string.Empty;
    private string _progressCaption = string.Empty;
    private Color _statusColor = Success;
    private double _progress = -1d;
    private bool _allowClose;
    private int _opening;

    public StatusWindow(AgentRuntime runtime, string interfaceUrl, AppPaths paths)
    {
        _runtime = runtime;
        _interfaceUrl = interfaceUrl;
        _browserUrl = interfaceUrl.Replace("127.0.0.1", "localhost", StringComparison.OrdinalIgnoreCase);
        _dataRoot = paths.DataRoot;
        _uiContext = SynchronizationContext.Current;

        Text = "UE Backup Agent";
        Icon = AppIcon.Application;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = true;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = BackgroundTop;
        ForeColor = TextPrimary;

        _openButton = new PillButton("Открыть интерфейс", PillButtonKind.Primary);
        _openButton.Click += (_, _) => OpenBrowser();
        _folderButton = new PillButton("Настройки", PillButtonKind.Primary);
        _folderButton.Click += (_, _) => ShowProjects();
        _collapseButton = new PillButton("Свернуть", PillButtonKind.Primary);
        _collapseButton.Click += (_, _) => WindowState = FormWindowState.Minimized;
        _exitButton = new PillButton("Выход", PillButtonKind.Primary);
        _exitButton.Click += (_, _) => Application.Exit();

        Controls.AddRange(new Control[] { _openButton, _folderButton, _collapseButton, _exitButton });

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => RefreshStatus();
        _timer.Start();
        RefreshStatus();
    }

    /// <summary>Brings the window back; safe to call from the HTTP thread.</summary>
    public void RequestShow()
    {
        if (IsDisposed)
        {
            return;
        }

        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => ShowCore(), null);
            return;
        }

        ShowCore();
    }

    private void ShowCore()
    {
        if (IsDisposed)
        {
            return;
        }

        if (!Visible)
        {
            Show();
        }

        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        Activate();
        BringToFront();
    }

    public void OpenBrowser(bool silent = false)
    {
        if (Interlocked.Exchange(ref _opening, 1) == 1)
        {
            return;
        }

        var url = $"{_browserUrl}?v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        SetActionHint("Открываю браузер…");

        // Launching a browser can take several seconds (the window is awaited); never block the UI.
        Task.Run(async () =>
        {
            string? note = null;
            try
            {
                // Check the page from inside the agent first: a blank browser tab is almost always an
                // unusable local page, and this tells the operator exactly what the server returned.
                var probe = await ProbeInterfaceAsync().ConfigureAwait(false);
                _runtime.Log.Info("shell.url", $"Самопроверка интерфейса: {probe.Details}", path: _interfaceUrl, result: probe.Ok ? "success" : "failed");

                if (!probe.Ok)
                {
                    if (!silent)
                    {
                        ReportOpenFailure("открыть интерфейс", _browserUrl, $"локальная страница недоступна ({probe.Details})");
                    }

                    note = "Локальная страница не отдаётся — смотрите подробности в логе.";
                    return;
                }

                var result = ShellLauncher.OpenUrl(url, _runtime.Log);
                if (!result.Success && !silent)
                {
                    ReportOpenFailure("открыть браузер", _browserUrl, result.Error);
                }
                else if (!result.Success)
                {
                    note = "Браузер не открылся — все действия есть в окне «Проекты».";
                }
                else
                {
                    note = result.Note;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _runtime.Log.Error("shell.url", $"Непредвиденная ошибка при открытии браузера: {ex}", path: url, result: "error");
                if (!silent)
                {
                    ReportOpenFailure("открыть браузер", _browserUrl, ex.Message);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _opening, 0);
                SetActionHint(silent ? null : note);
            }
        });
    }

    /// <summary>Fetches the local page and reports status, size and whether the page title is present.</summary>
    private async Task<(bool Ok, string Details)> ProbeInterfaceAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await client.GetAsync(_interfaceUrl).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var hasTitle = body.Contains("UE Backup Agent", StringComparison.OrdinalIgnoreCase);
            var hasStyles = body.Contains("styles.css", StringComparison.OrdinalIgnoreCase);

            var details = $"HTTP {(int)response.StatusCode} {response.StatusCode}, {body.Length} символов, "
                          + $"заголовок: {(hasTitle ? "есть" : "нет")}, css: {(hasStyles ? "есть" : "нет")}";

            return (response.IsSuccessStatusCode && hasTitle, details);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or NotSupportedException)
        {
            return (false, $"запрос не выполнен: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Opens the native project panel — the app works without a browser.</summary>
    public void ShowProjects()
    {
        if (IsDisposed)
        {
            return;
        }

        if (_projectsForm is { IsDisposed: false })
        {
            if (_projectsForm.WindowState == FormWindowState.Minimized)
            {
                _projectsForm.WindowState = FormWindowState.Normal;
            }

            _projectsForm.Activate();
            return;
        }

        _projectsForm = new ProjectsForm(_runtime);
        _projectsForm.FormClosed += (_, _) => _projectsForm = null;
        _projectsForm.Show(this);
    }

    /// <summary>Shows a short "работаю" note in the interface card; safe from any thread.</summary>
    private void SetActionHint(string? hint)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke((Action)(() => SetActionHint(hint)));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The window is gone.
            }

            return;
        }

        _actionHint = hint;
        Invalidate();
    }

    private void CopyInterfaceUrl()
    {
        try
        {
            Clipboard.SetText(_browserUrl);
            _copyHintUntil = DateTimeOffset.UtcNow.AddSeconds(4);
            Invalidate();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
        {
            MessageBox.Show(
                this,
                $"Не удалось скопировать автоматически. Адрес: {_browserUrl}",
                "UE Backup Agent",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
    }

    /// <summary>Persistent note about a restricted launch context (Low integrity), drawn in the card.</summary>
    public void ShowContextWarning(string text)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke((Action)(() => ShowContextWarning(text)));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The window is gone.
            }

            return;
        }

        _contextWarning = text;
        Invalidate();
    }

    /// <summary>Shows the failure dialog on the UI thread, whatever thread asked for it.</summary>
    private void ReportOpenFailure(string action, string target, string? details)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke((Action)(() => ReportOpenFailure(action, target, details)));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // The window is gone; nothing to show.
            }

            return;
        }

        try
        {
            Clipboard.SetText(target);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException)
        {
            // Clipboard can be busy; the dialog still shows the value.
        }

        // A shortcut on the desktop is opened by Explorer, i.e. by the shell, exactly like a link in
        // Word. That path works even when this process is not allowed to start a browser itself.
        var shortcut = TryCreateDesktopShortcut(target);

        MessageBox.Show(
            this,
            $"Не удалось {action} автоматически.\r\n\r\n{target}\r\n\r\n"
            + "Адрес скопирован в буфер обмена — вставьте его в адресную строку (Ctrl+V)."
            + (shortcut is null
                ? string.Empty
                : $"\r\n\r\nЯрлык «{Path.GetFileNameWithoutExtension(shortcut)}» сохранён: {shortcut}\r\n"
                  + "Двойной клик по нему открывает интерфейс в браузере через Проводник.")
            + (string.IsNullOrWhiteSpace(details) ? string.Empty : $"\r\n\r\nПричина: {details}"),
            "UE Backup Agent",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    /// <summary>
    /// Writes an Internet Shortcut (desktop first, then the agent data folder) and returns its path.
    /// Opening it from Explorer goes through the shell, exactly like a link clicked in Word.
    /// </summary>
    private string? TryCreateDesktopShortcut(string url)
    {
        var content =
            "[InternetShortcut]" + Environment.NewLine
            + $"URL={url}" + Environment.NewLine
            + $"IconFile={Environment.ProcessPath}" + Environment.NewLine
            + "IconIndex=0" + Environment.NewLine;

        foreach (var directory in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                     _dataRoot,
                 })
        {
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "UE Backup Agent.url");
                File.WriteAllText(path, content, System.Text.Encoding.Default);
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _runtime.Log.Warn("shell.url", $"Ярлык не создан в {directory}: {ex.Message}", result: "warning");
            }
        }

        return null;
    }

    /// <summary>Requests a graceful exit; safe to call from the HTTP thread.</summary>
    public void RequestExit()
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => Application.Exit(), null);
            return;
        }

        Application.Exit();
    }

    public void CloseForExit()
    {
        _allowClose = true;
        try
        {
            _timer.Stop();
            _timer.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar.Apply(this);
        ApplyScale();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyScale();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            // Closing keeps the agent running and leaves a taskbar button, so the window is lost only
            // if the user explicitly minimises it.
            e.Cancel = true;
            WindowState = FormWindowState.Minimized;
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            WindowState = FormWindowState.Minimized;
            e.Handled = true;
            return;
        }

        if (e.KeyCode == Keys.Enter)
        {
            OpenBrowser();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var bounds = new RectangleF(0, 0, ClientSize.Width, ClientSize.Height);
        using (var background = new LinearGradientBrush(bounds, BackgroundTop, BackgroundBottom, LinearGradientMode.Vertical))
        {
            graphics.FillRectangle(background, bounds);
        }

        DrawStatusCard(graphics);
        DrawInterfaceCard(graphics);
        DrawFooter(graphics);
    }

    private void DrawHeader(Graphics graphics)
    {
        // The window now uses the native Windows title bar, so no custom header is drawn.
        _ = graphics;
    }

    private void DrawStatusCard(Graphics graphics)
    {
        var card = CardRect(16, 110);
        DrawCard(graphics, card);

        var dot = new RectangleF(card.X + S(20), card.Y + S(24), S(11), S(11));
        using (var dotBrush = new SolidBrush(_statusColor))
        {
            graphics.FillEllipse(dotBrush, dot);
        }

        TextRenderer.DrawText(
            graphics,
            _statusText,
            _statusFont,
            new Rectangle((int)card.X + S(40), (int)card.Y + S(14), (int)card.Width - S(60), S(26)),
            TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        if (_statusMeta.Length > 0)
        {
            TextRenderer.DrawText(
                graphics,
                _statusMeta,
                _metaFont,
                new Rectangle((int)card.X + S(20), (int)card.Y + S(44), (int)card.Width - S(40), S(18)),
                TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        if (_statusNext.Length > 0)
        {
            TextRenderer.DrawText(
                graphics,
                _statusNext,
                _metaFont,
                new Rectangle((int)card.X + S(20), (int)card.Y + S(64), (int)card.Width - S(40), S(18)),
                TextTertiary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        if (_progress >= 0d)
        {
            var bar = new RectangleF(card.X + S(20), card.Y + S(87), card.Width - S(40), S(6));
            using (var track = new SolidBrush(Color.FromArgb(236, 236, 241)))
            {
                using var trackPath = Rounded(bar, bar.Height / 2f);
                graphics.FillPath(track, trackPath);
            }

            var fillWidth = (float)Math.Max(0d, Math.Min(1d, _progress)) * bar.Width;
            if (fillWidth > 0.5f)
            {
                var fill = new RectangleF(bar.X, bar.Y, fillWidth, bar.Height);
                using var fillBrush = new SolidBrush(Accent);
                using var fillPath = Rounded(fill, fill.Height / 2f);
                graphics.FillPath(fillBrush, fillPath);
            }

            if (_progressCaption.Length > 0)
            {
                TextRenderer.DrawText(
                    graphics,
                    _progressCaption,
                    _footnoteFont,
                    new Rectangle((int)card.X + S(20), (int)card.Y + S(95), (int)card.Width - S(40), S(14)),
                    TextSecondary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }
    }

    private void DrawInterfaceCard(Graphics graphics)
    {
        var card = CardRect(138, 96);
        DrawCard(graphics, card);

        TextRenderer.DrawText(
            graphics,
            "ИНТЕРФЕЙС",
            _captionFont,
            new Rectangle((int)card.X + S(20), (int)card.Y + S(14), (int)card.Width - S(40), S(14)),
            TextTertiary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        _urlRect = new RectangleF(card.X + S(20), card.Y + S(34), card.Width - S(130), S(24));
        TextRenderer.DrawText(
            graphics,
            _browserUrl,
            _urlFont,
            Rectangle.Round(_urlRect),
            _hoverUrl ? Accent : TextPrimary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        if (_hoverUrl)
        {
            var size = TextRenderer.MeasureText(graphics, _browserUrl, _urlFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
            var underlineY = _urlRect.Y + _urlRect.Height - S(2);
            using var pen = new Pen(Accent, S(1f));
            graphics.DrawLine(pen, _urlRect.X, underlineY, _urlRect.X + Math.Min(size.Width, _urlRect.Width), underlineY);
        }

        const string copyText = "скопировать";
        var copySize = TextRenderer.MeasureText(graphics, copyText, _footnoteFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
        _copyRect = new RectangleF(card.Right - S(20) - copySize.Width, card.Y + S(38), copySize.Width, S(16));
        TextRenderer.DrawText(
            graphics,
            copyText,
            _footnoteFont,
            Rectangle.Round(_copyRect),
            _hoverCopy ? Accent : TextTertiary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        var copying = DateTimeOffset.UtcNow < _copyHintUntil;
        var hint = _actionHint
            ?? _contextWarning
            ?? (copying
                ? "Адрес скопирован — вставьте его в адресную строку браузера."
                : "Всё есть в окне «Проекты»; браузер необязателен.");

        TextRenderer.DrawText(
            graphics,
            hint,
            _footnoteFont,
            new Rectangle((int)card.X + S(20), (int)card.Y + S(62), (int)card.Width - S(40), S(16)),
            _actionHint is not null || copying ? Success : TextTertiary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }

    private void DrawFooter(Graphics graphics)
    {
        var caption = $"Данные и логи: {_dataRoot}";
        TextRenderer.DrawText(
            graphics,
            caption,
            _footnoteFont,
            new Rectangle(S(20), S(300), S(620), S(18)),
            TextSecondary,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        TextRenderer.DrawText(
            graphics,
            "Свёрнутое окно остаётся на панели задач. Если окно потерялось — запустите exe ещё раз.\r\n"
            + "Иконка UE — в области уведомлений (возможно, в «^»). Остановить агент — кнопка «Выход».",
            _footnoteFont,
            new Rectangle(S(20), S(326), S(620), S(48)),
            TextTertiary,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
    }

    private void DrawCard(Graphics graphics, RectangleF card)
    {
        using var path = Rounded(card, S(12));

        using (var fill = new SolidBrush(CardFill))
        {
            graphics.FillPath(fill, path);
        }

        using var border = new Pen(CardBorder, S(1f));
        graphics.DrawPath(border, path);
    }

    private RectangleF CardRect(int top, int height)
        => new(S(20), S(top), S(BaseWidth - 40), S(height));

    private void ApplyScale()
    {
        _scale = DeviceDpi / 96f;
        ClientSize = new Size(S(BaseWidth), S(BaseHeight));

        DisposeFonts();
        _statusFont = CreateFont(S(18), FontStyle.Bold);
        _metaFont = CreateFont(S(11.5f), FontStyle.Regular);
        _captionFont = CreateFont(S(9.5f), FontStyle.Bold);
        _urlFont = CreateFont(S(14), FontStyle.Bold);
        _footnoteFont = CreateFont(S(10.5f), FontStyle.Regular);

        var buttonTop = S(246);
        var buttonHeight = S(40);
        _openButton.SetBounds(S(20), buttonTop, S(190), buttonHeight);
        _folderButton.SetBounds(S(220), buttonTop, S(152), buttonHeight);
        _collapseButton.SetBounds(S(382), buttonTop, S(118), buttonHeight);
        _exitButton.SetBounds(S(510), buttonTop, S(100), buttonHeight);

        _openButton.ApplyScale(S(12.5f), buttonHeight);
        _folderButton.ApplyScale(S(12.5f), buttonHeight);
        _collapseButton.ApplyScale(S(12.5f), buttonHeight);
        _exitButton.ApplyScale(S(12.5f), buttonHeight);

        Invalidate();
    }

    private void DisposeFonts()
    {
        _statusFont?.Dispose();
        _metaFont?.Dispose();
        _captionFont?.Dispose();
        _urlFont?.Dispose();
        _footnoteFont?.Dispose();
    }

    private Font CreateFont(float size, FontStyle style)
        => new(FontFamily, size, style, GraphicsUnit.Pixel);

    private static FontFamily FontFamily { get; } = ResolveFontFamily();

    private static FontFamily ResolveFontFamily()
    {
        foreach (var name in new[] { "Segoe UI Variable Display", "Segoe UI Variable Text", "Segoe UI", "Tahoma" })
        {
            try
            {
                var family = new FontFamily(name);
                return family;
            }
            catch (ArgumentException)
            {
                // Try the next candidate.
            }
        }

        return SystemFonts.DefaultFont.FontFamily;
    }

    private int S(int value) => (int)Math.Round(value * _scale);
    private int S(float value) => (int)Math.Round(value * _scale);

    private static GraphicsPath Rounded(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));

        if (diameter <= 1f)
        {
            path.AddRectangle(rect);
            return path;
        }

        var arc = new RectangleF(rect.X, rect.Y, diameter, diameter);
        path.AddArc(arc, 180, 90);
        arc.X = rect.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = rect.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = rect.X;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void RefreshStatus()
    {
        var status = _runtime.Agent.GetStatus();

        _statusColor = status.State switch
        {
            AgentState.Error => Danger,
            AgentState.Copying when status.Paused => Warning,
            AgentState.Copying or AgentState.Scanning => Accent,
            _ => Success,
        };

        _statusText = status.State switch
        {
            AgentState.Copying when status.Paused => "Пауза",
            AgentState.Copying => "Копирование",
            AgentState.Scanning => "Поиск проектов",
            AgentState.Error => "Ошибка",
            _ => "Простой",
        };

        _statusMeta = status.State == AgentState.Error && status.LastError is { Length: > 0 } error
            ? error
            : status.CurrentProject is { Length: > 0 } project
                ? $"Проект: {project}"
                : "Агент готов к работе";

        _statusNext = status.NextCycleUtc is { } next
            ? $"Следующая проверка: {next.ToLocalTime():dd.MM.yyyy HH:mm}"
            : "Следующая проверка: после сохранения настроек";

        var progress = status.Progress;
        if (status.State == AgentState.Copying && progress is not null)
        {
            _progress = Math.Clamp(progress.Percent / 100d, 0d, 1d);
            _progressCaption = $"{progress.BytesCopied:N0} из {progress.TotalBytes:N0} байт · {progress.CurrentFile ?? "—"}";
        }
        else
        {
            _progress = -1d;
            _progressCaption = string.Empty;
        }

        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var point = e.Location;
        var url = _urlRect.Contains(point);
        var copy = _copyRect.Contains(point);

        if (url != _hoverUrl || copy != _hoverCopy)
        {
            _hoverUrl = url;
            _hoverCopy = copy;
            Cursor = url || copy ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hoverUrl = _hoverCopy = false;
        Cursor = Cursors.Default;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            if (_urlRect.Contains(e.Location))
            {
                OpenBrowser();
                return;
            }

            if (_copyRect.Contains(e.Location))
            {
                CopyInterfaceUrl();
                return;
            }
        }

        base.OnMouseUp(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            DisposeFonts();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Rounded pill button with the Apple-like palette.</summary>
internal sealed class PillButton : Control
{
    private readonly PillButtonKind _kind;
    private bool _hover;
    private bool _pressed;
    private float _radius;
    private Font _font;

    public PillButton(string text, PillButtonKind kind)
    {
        Text = text;
        _kind = kind;
        _font = new Font("Segoe UI", 9f, FontStyle.Bold);
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw | ControlStyles.Selectable,
            true);
        BackColor = Color.Transparent;
        TabStop = true;
        Cursor = Cursors.Hand;
    }

    public void ApplyScale(float fontSize, int height)
    {
        _radius = height / 2f;
        var old = _font;
        _font = new Font(FontFamily, fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        old.Dispose();
        Invalidate();
    }

    private static FontFamily FontFamily { get; } = (SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily;

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _pressed = true;
            Focus();
            Invalidate();
        }

        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            OnClick(EventArgs.Empty);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        var bounds = new RectangleF(0, 0, Width - 1, Height - 1);
        var fill = _kind switch
        {
            PillButtonKind.Primary => _pressed ? Color.FromArgb(0, 111, 220) : _hover ? Color.FromArgb(20, 140, 255) : Color.FromArgb(10, 132, 255),
            PillButtonKind.Danger => _pressed ? Color.FromArgb(90, 30, 27) : _hover ? Color.FromArgb(72, 26, 24) : Color.FromArgb(58, 23, 21),
            _ => _pressed ? Color.FromArgb(70, 70, 76) : _hover ? Color.FromArgb(62, 62, 68) : Color.FromArgb(50, 50, 56),
        };

        var textColor = _kind switch
        {
            PillButtonKind.Primary => Color.White,
            PillButtonKind.Danger => Color.FromArgb(255, 105, 97),
            _ => Color.FromArgb(242, 242, 247),
        };

        using var path = PillPath(bounds, _radius);
        using (var brush = new SolidBrush(fill))
        {
            graphics.FillPath(brush, path);
        }

        if (_kind != PillButtonKind.Primary)
        {
            using var border = new Pen(Color.FromArgb(84, 84, 92), 1f);
            graphics.DrawPath(border, path);
        }

        TextRenderer.DrawText(
            graphics,
            Text,
            _font,
            new Rectangle(0, 0, Width, Height),
            textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);

        if (Focused)
        {
            using var focus = new Pen(Color.FromArgb(90, 10, 132, 255), 1.5f);
            graphics.DrawPath(focus, path);
        }
    }

    private static GraphicsPath PillPath(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var diameter = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        if (diameter <= 1f)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var arc = new RectangleF(bounds.X, bounds.Y, diameter, diameter);
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.X;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _font.Dispose();
        }

        base.Dispose(disposing);
    }
}

internal enum PillButtonKind
{
    Primary,
    Secondary,
    Danger,
}
