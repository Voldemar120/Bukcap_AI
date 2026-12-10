namespace UeBackupAgent.Core.Api;

/// <summary>
/// Host-provided callbacks the local API may trigger in the desktop shell. Keeping them here lets
/// the core server ask the WinForms host to show its window without referencing WinForms.
/// </summary>
public sealed class UiBridge
{
    /// <summary>Brings the status window back to the foreground. Assigned by the host.</summary>
    public Action? ShowWindow { get; set; }

    /// <summary>Requests a graceful application exit (used by automation and the tray).</summary>
    public Action? ExitApplication { get; set; }
}
