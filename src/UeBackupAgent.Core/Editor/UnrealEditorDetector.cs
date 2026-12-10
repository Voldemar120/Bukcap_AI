using UeBackupAgent.Core.Logging;

namespace UeBackupAgent.Core.Editor;

/// <summary>
/// Detects a running Unreal Editor that has the project open (R19). A project is considered open
/// when an <c>UnrealEditor.exe</c>/<c>UE4Editor.exe</c> process command line references the project
/// directory or its <c>.uproject</c> file.
/// </summary>
public sealed class UnrealEditorDetector
{
    public static readonly string[] ProcessNames = { "UnrealEditor.exe", "UE4Editor.exe" };

    private readonly IProcessQuery _processQuery;
    private readonly AgentLog? _log;

    public UnrealEditorDetector(IProcessQuery processQuery, AgentLog? log = null)
    {
        _processQuery = processQuery ?? throw new ArgumentNullException(nameof(processQuery));
        _log = log;
    }

    public bool TryFindOpenProject(string projectDirectory, out ProcessSnapshot? process)
    {
        process = null;
        if (string.IsNullOrWhiteSpace(projectDirectory))
        {
            return false;
        }

        IReadOnlyList<ProcessSnapshot> processes;
        try
        {
            processes = _processQuery.FindProcesses(ProcessNames);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            _log?.Warn("editor.detect", "Не удалось проверить процессы редактора.", result: "unknown");
            return false;
        }

        foreach (var candidate in processes)
        {
            if (CommandLineMatches(candidate.CommandLine, projectDirectory))
            {
                process = candidate;
                _log?.Info(
                    "editor.detect",
                    $"Обнаружен запущенный редактор {candidate.Name} (pid {candidate.ProcessId}).",
                    path: projectDirectory,
                    result: "editor-running");
                return true;
            }
        }

        return false;
    }

    public static bool CommandLineMatches(string? commandLine, string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(projectDirectory))
        {
            return false;
        }

        var directory = NormalizePath(projectDirectory);
        if (directory.Length == 0)
        {
            return false;
        }

        var line = commandLine.Replace('/', '\\');

        var index = 0;
        while (index < line.Length)
        {
            var found = line.IndexOf(directory, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var end = found + directory.Length;
            if (end >= line.Length)
            {
                return true;
            }

            var next = line[end];
            if (next == '\\' || next == '"' || char.IsWhiteSpace(next))
            {
                return true;
            }

            index = end;
        }

        return false;
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Replace('/', '\\').Trim();
        normalized = normalized.Trim('"').TrimEnd('\\');

        // Quote-aware: a trailing quote or space is not part of the directory.
        return normalized.TrimEnd('"', ' ');
    }
}
