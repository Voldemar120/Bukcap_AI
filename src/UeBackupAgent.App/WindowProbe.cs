using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace UeBackupAgent.App;

/// <summary>
/// Verifies that a browser window really appeared. Starting a browser process is not proof: a
/// background browser can swallow a handed-off URL, our own window can be mistaken for a browser
/// window, and explorer.exe can show an error dialog (0xc0000142) that also looks like a new window.
/// A window is accepted only when it belongs to a browser process or shows our page.
/// </summary>
internal static class WindowProbe
{
    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome",
        "msedge",
        "firefox",
        "browser",
        "brave",
        "vivaldi",
        "opera",
        "yandex",
    };

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public static HashSet<IntPtr> CaptureVisibleWindows()
    {
        var handles = new HashSet<IntPtr>();
        try
        {
            EnumWindows((handle, _) =>
            {
                if (IsVisibleTopLevel(handle))
                {
                    handles.Add(handle);
                }

                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Probing is optional; callers treat an empty baseline as "cannot verify".
        }

        return handles;
    }

    /// <summary>
    /// Waits until a new visible window that belongs to a browser (or shows our page) exists.
    /// Returns <c>true</c> only for a real browser window, never for our own window or an error dialog.
    /// </summary>
    public static bool WaitForBrowserWindow(HashSet<IntPtr> before, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            foreach (var handle in CaptureVisibleWindows())
            {
                if (!before.Contains(handle) && IsBrowserWindow(handle))
                {
                    return true;
                }
            }

            Thread.Sleep(200);
        }

        return false;
    }

    /// <summary>
    /// Waits until any visible window (except our own process) shows the given title marker. This also
    /// detects our page when the browser opened it as a tab in an already running window.
    /// </summary>
    public static bool WaitForPageWindow(string titleMarker, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            foreach (var handle in CaptureVisibleWindows())
            {
                try
                {
                    GetWindowThreadProcessId(handle, out var processId);
                    if (processId == 0 || processId == (uint)Environment.ProcessId)
                    {
                        continue;
                    }

                    if (GetTitle(handle).Contains(titleMarker, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    return false;
                }
            }

            Thread.Sleep(200);
        }

        return false;
    }

    /// <summary>
    /// Waits until a new visible browser window shows our page (its title contains the marker). A window
    /// that opened but stayed blank or on an error page does not count.
    /// </summary>
    public static bool WaitForPageWindow(HashSet<IntPtr> before, string titleMarker, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            foreach (var handle in CaptureVisibleWindows())
            {
                if (!before.Contains(handle) && IsBrowserWindow(handle) && GetTitle(handle).Contains(titleMarker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            Thread.Sleep(200);
        }

        return false;
    }

    /// <summary>True when any new browser window exists, loaded or not.</summary>
    public static bool HasNewBrowserWindow(HashSet<IntPtr> before)
    {
        foreach (var handle in CaptureVisibleWindows())
        {
            if (!before.Contains(handle) && IsBrowserWindow(handle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Titles of the browser windows that appeared after the baseline; used in diagnostics.</summary>
    public static IReadOnlyList<string> NewBrowserWindowTitles(HashSet<IntPtr> before)
    {
        var titles = new List<string>();
        foreach (var handle in CaptureVisibleWindows())
        {
            if (!before.Contains(handle) && IsBrowserWindow(handle))
            {
                titles.Add(GetTitle(handle));
            }
        }

        return titles;
    }

    private static bool IsBrowserWindow(IntPtr handle)
    {
        try
        {
            GetWindowThreadProcessId(handle, out var processId);
            if (processId == 0 || processId == (uint)Environment.ProcessId)
            {
                return false;
            }

            var title = GetTitle(handle);

            // Our own page, whatever process hosts it.
            if (title.Contains("127.0.0.1:5089", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("UE Backup Agent", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Windows error dialogs are visible top-level windows too; never accept them.
            if (title.Contains("Ошибка", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("не отвечает", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var processName = GetProcessName(processId);
            if (BrowserProcessNames.Contains(processName))
            {
                return true;
            }

            // The process name can be unreadable for some sandboxed browsers. Accept such a window
            // only when it is not an error dialog and not our own window (already excluded by PID).
            return processName.Length == 0 && title.Length > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static string GetProcessName(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return string.Empty;
        }
    }

    private static string GetTitle(IntPtr handle)
    {
        var length = GetWindowTextLength(handle);
        if (length <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(length + 1);
        GetWindowText(handle, builder, builder.Capacity);
        return builder.ToString();
    }

    private static bool IsVisibleTopLevel(IntPtr handle)
    {
        try
        {
            if (!IsWindowVisible(handle))
            {
                return false;
            }

            // Owned windows are dialogs/tool windows; browsers create unowned main windows.
            if (GetWindow(handle, 4 /* GW_OWNER */) != IntPtr.Zero)
            {
                return false;
            }

            return GetWindowTextLength(handle) > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
}
