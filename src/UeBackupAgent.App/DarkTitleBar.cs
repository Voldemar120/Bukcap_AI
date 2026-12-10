using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UeBackupAgent.App;

/// <summary>
/// Enables the dark native title bar. Standard controls follow the application color mode, but the
/// window frame is drawn by DWM and must be asked explicitly, otherwise a dark window gets a light
/// caption with light buttons.
/// </summary>
internal static class DarkTitleBar
{
    private const int UseImmersiveDarkMode = 20;
    private const int UseImmersiveDarkModeLegacy = 19;

    public static void Apply(Form form)
    {
        if (!form.IsHandleCreated)
        {
            return;
        }

        try
        {
            var enabled = 1;
            if (DwmSetWindowAttribute(form.Handle, UseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(form.Handle, UseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older Windows without dark title bars.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
