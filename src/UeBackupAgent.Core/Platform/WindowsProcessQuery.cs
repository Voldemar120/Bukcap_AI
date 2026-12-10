using System.Diagnostics;
using System.Management;

namespace UeBackupAgent.Core.Platform;

/// <summary>
/// Reads process command lines through WMI. If WMI is unavailable (locked-down host, service
/// account, sandbox) it degrades to plain process enumeration, which still reports the process
/// name and its executable path.
/// </summary>
public sealed class WindowsProcessQuery : IProcessQuery
{
    public IReadOnlyList<ProcessSnapshot> FindProcesses(IReadOnlyCollection<string> processNames)
    {
        if (processNames.Count == 0)
        {
            return Array.Empty<ProcessSnapshot>();
        }

        var names = processNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .ToArray();

        var viaWmi = TryWmi(names);
        return viaWmi ?? Fallback(names);
    }

    private static IReadOnlyList<ProcessSnapshot>? TryWmi(string[] names)
    {
        try
        {
            var filter = string.Join(" OR ", names.Select(n => $"Name = '{Escape(n)}'"));
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE {filter}");
            using var results = searcher.Get();

            var list = new List<ProcessSnapshot>();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var pid = Convert.ToInt32(item["ProcessId"] ?? 0, System.Globalization.CultureInfo.InvariantCulture);
                    var name = item["Name"] as string ?? string.Empty;
                    var commandLine = item["CommandLine"] as string;
                    list.Add(new ProcessSnapshot(pid, name, commandLine));
                }
            }

            return list;
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or PlatformNotSupportedException)
        {
            Debug.WriteLine($"WMI process query unavailable: {ex.Message}");
            return null;
        }
    }

    private static IReadOnlyList<ProcessSnapshot> Fallback(string[] names)
    {
        var list = new List<ProcessSnapshot>();
        foreach (var name in names)
        {
            var bare = Path.GetFileNameWithoutExtension(name);
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(bare);
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
            {
                continue;
            }

            foreach (var process in processes)
            {
                using (process)
                {
                    string? path = null;
                    try
                    {
                        path = process.MainModule?.FileName;
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        // Command line/path unavailable for this process; name only.
                    }

                    list.Add(new ProcessSnapshot(process.Id, name, path));
                }
            }
        }

        return list;
    }

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);
}
