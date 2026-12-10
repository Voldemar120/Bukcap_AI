using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core;

namespace UeBackupAgent.App;

/// <summary>
/// Loads the embedded application icon (also used as the exe icon) and produces tray variants with
/// a small status badge, so the icon is recognisable in the notification area.
/// </summary>
internal static class AppIcon
{
    private const string ResourceName = "UeBackupAgent.App.app.ico";

    private static readonly Dictionary<AgentState, Icon> Cache = new();
    private static readonly object Gate = new();
    private static Icon? _application;

    public static Icon Application
    {
        get
        {
            lock (Gate)
            {
                return _application ??= LoadApplicationIcon();
            }
        }
    }

    /// <summary>Icon with a status badge: green idle, blue busy, red error.</summary>
    public static Icon ForState(AgentState state)
    {
        lock (Gate)
        {
            if (Cache.TryGetValue(state, out var cached))
            {
                return cached;
            }

            var icon = CreateBadged(state);
            Cache[state] = icon;
            return icon;
        }
    }

    private static Icon LoadApplicationIcon()
    {
        try
        {
            using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is not null)
            {
                return new Icon(stream, new Size(64, 64));
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // Fall through to the exe icon.
        }

        try
        {
            var executable = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(executable))
            {
                var fromExe = Icon.ExtractAssociatedIcon(executable);
                if (fromExe is not null)
                {
                    return fromExe;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // Fall back to the stock icon.
        }

        return SystemIcons.Application;
    }

    private static Icon CreateBadged(AgentState state)
    {
        var size = 32;
        using var bitmap = new Bitmap(size, size);

        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.Clear(Color.Transparent);

            using (var baseIcon = new Icon(Application, size, size))
            {
                graphics.DrawIcon(baseIcon, new Rectangle(0, 0, size, size));
            }

            var badge = state switch
            {
                AgentState.Copying or AgentState.Scanning => Color.FromArgb(10, 132, 255),
                AgentState.Error => Color.FromArgb(255, 69, 58),
                _ => Color.FromArgb(48, 183, 83),
            };

            var center = new Point(size - 7, size - 7);
            using var outer = new SolidBrush(Color.White);
            using var inner = new SolidBrush(badge);
            graphics.FillEllipse(outer, center.X - 6, center.Y - 6, 12, 12);
            graphics.FillEllipse(inner, center.X - 4, center.Y - 4, 8, 8);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }
}

/// <summary>Tray balloon notifications (R24).</summary>
internal sealed class TrayNotifier : INotifier
{
    private readonly NotifyIcon _icon;

    public TrayNotifier(NotifyIcon icon) => _icon = icon;

    public void Notify(string title, string message, NotificationKind kind)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = message;
            _icon.BalloonTipIcon = kind switch
            {
                NotificationKind.Error => ToolTipIcon.Error,
                NotificationKind.Warning => ToolTipIcon.Warning,
                _ => ToolTipIcon.Info,
            };

            _icon.ShowBalloonTip(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            System.Diagnostics.Debug.WriteLine($"notification failed: {ex.Message}");
        }
    }
}
