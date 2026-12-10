using Microsoft.Win32;

namespace UeBackupAgent.Core.Windows;

/// <summary>
/// Windows autostart through <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c> (R21).
/// Only the current user's hive is touched, no service or machine-wide entry.
/// </summary>
public sealed class AutostartManager
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "UeBackupAgent";

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    public void SetEnabled(bool enabled, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("executablePath is required", nameof(executablePath));
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                // "--minimized" keeps automatic logon silent: no window, no browser.
                key.SetValue(ValueName, $"\"{Path.GetFullPath(executablePath)}\" --minimized", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            throw new InvalidOperationException($"Не удалось изменить автозапуск: {ex.Message}", ex);
        }
    }
}
