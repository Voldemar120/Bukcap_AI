using System.Globalization;
using System.Text.Json;
using UeBackupAgent.Core.Agent;
using UeBackupAgent.Core.Bootstrap;
using UeBackupAgent.Core.Engine;
using UeBackupAgent.Core.Session;
using UeBackupAgent.Core.SingleInstance;
using UeBackupAgent.Core.Versions;

namespace UeBackupAgent.Core.Cli;

/// <summary>
/// CLI mode of the agent (R22). When the tray application runs, commands are forwarded to its
/// loopback API; otherwise the same commands run in-process under the single-instance mutex.
/// Exit codes: 0 — success, 1 — error, 2 — operation impossible (editor running, no space, no access).
/// </summary>
public sealed class CliApplication
{
    public const int ExitSuccess = 0;
    public const int ExitError = 1;
    public const int ExitNotPossible = 2;

    private readonly AppPaths _paths;
    private readonly Func<AgentService> _agentFactory;

    public CliApplication(AppPaths paths, Func<AgentService>? agentFactory = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _agentFactory = agentFactory ?? (() => AgentRuntime.Create(paths).Agent);
    }

    public static CliApplication CreateDefault() => new(AppPaths.CreateDefault());

    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        ParsedCommand command;
        try
        {
            command = Parse(args);
        }
        catch (CliUsageException ex)
        {
            error.WriteLine(ex.Message);
            error.WriteLine();
            PrintHelp(error);
            return ExitError;
        }

        if (command.ShowHelp)
        {
            PrintHelp(output);
            return ExitSuccess;
        }

        // R17: prefer the already running instance.
        var session = new SessionFile(_paths.SessionPath).Read();
        if (session is not null)
        {
            using var client = new AgentApiClient(session.Port, session.Token);
            if (await client.HealthAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    return await ExecuteRemoteAsync(client, command, output, error, cancellationToken).ConfigureAwait(false);
                }
                catch (CliApiException ex)
                {
                    error.WriteLine($"Ошибка API: {ex.Message}");
                    return ExitError;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
                {
                    error.WriteLine($"Интерфейс приложения недоступен: {ex.Message}");
                    return ExitError;
                }
            }
        }

        using var guard = SingleInstanceGuard.TryAcquire(out var alreadyRunning);
        if (alreadyRunning)
        {
            error.WriteLine("Приложение уже запущено, но локальный интерфейс не отвечает. Откройте интерфейс из трея.");
            return ExitError;
        }

        await using var agent = _agentFactory();
        try
        {
            return await ExecuteLocalAsync(agent, command, output, error, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            error.WriteLine("Операция отменена.");
            return ExitError;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error.WriteLine($"Ошибка: {ex.Message}");
            return ExitError;
        }
    }

    private static async Task<int> ExecuteRemoteAsync(AgentApiClient client, ParsedCommand command, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        switch (command.Verb)
        {
            case Verb.List:
            {
                var projects = await client.GetJsonAsync<List<ProjectView>>("api/projects", cancellationToken).ConfigureAwait(false);
                PrintProjects(projects ?? new List<ProjectView>(), output);
                return ExitSuccess;
            }

            case Verb.Check:
            {
                var projects = await client.GetJsonAsync<List<ProjectView>>("api/projects", cancellationToken).ConfigureAwait(false);
                return PrintCheck(projects ?? new List<ProjectView>(), output);
            }

            case Verb.Create:
            {
                var result = await client.PostAsync(
                    $"api/projects/{Uri.EscapeDataString(command.Project!)}/backup",
                    new { force = command.Force },
                    cancellationToken).ConfigureAwait(false);
                return PrintApiResult(result, output, error);
            }

            case Verb.Overwrite:
            {
                var result = await client.PostAsync(
                    $"api/projects/{Uri.EscapeDataString(command.Project!)}/versions/{Uri.EscapeDataString(command.Version!)}/overwrite",
                    new { force = command.Force },
                    cancellationToken).ConfigureAwait(false);
                return PrintApiResult(result, output, error);
            }

            case Verb.Verify:
            {
                var raw = await client.GetTextAsync(
                    $"api/projects/{Uri.EscapeDataString(command.Project!)}/versions/{Uri.EscapeDataString(command.Version!)}/verify",
                    cancellationToken).ConfigureAwait(false);
                return PrintVerify(raw, output, error);
            }

            default:
                error.WriteLine("Неизвестная команда.");
                return ExitError;
        }
    }

    private static async Task<int> ExecuteLocalAsync(AgentService agent, ParsedCommand command, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var projects = await agent.RefreshAsync(cancellationToken).ConfigureAwait(false);

        switch (command.Verb)
        {
            case Verb.List:
            {
                PrintProjects(projects, output);
                return ExitSuccess;
            }

            case Verb.Check:
            {
                return PrintCheck(projects, output);
            }

            case Verb.Create:
            {
                var result = await agent.BackupAsync(command.Project!, command.Force, null, cancellationToken).ConfigureAwait(false);
                return PrintBackupResult(result, output, error);
            }

            case Verb.Overwrite:
            {
                var result = await agent.BackupAsync(command.Project!, command.Force, command.Version, cancellationToken).ConfigureAwait(false);
                return PrintBackupResult(result, output, error);
            }

            case Verb.Verify:
            {
                var result = await agent.VerifyAsync(command.Project!, command.Version!, cancellationToken).ConfigureAwait(false);
                return PrintVerifyResult(result, output, error);
            }

            default:
                error.WriteLine("Неизвестная команда.");
                return ExitError;
        }
    }

    private static int PrintBackupResult(BackupResult result, TextWriter output, TextWriter error)
    {
        if (result.Outcome == BackupOutcome.Succeeded)
        {
            output.WriteLine($"OK: {result.Message}");
            if (result.VersionPath is not null)
            {
                output.WriteLine($"Версия: {result.VersionName}");
                output.WriteLine($"Путь: {result.VersionPath}");
            }

            return ExitSuccess;
        }

        if (result.Outcome == BackupOutcome.SkippedEditorRunning)
        {
            error.WriteLine($"Отложено: {result.Message}");
            error.WriteLine("Обход: повторите с --force, версия будет помечена как неконсистентная.");
            return ExitNotPossible;
        }

        if (result.Outcome == BackupOutcome.Cancelled)
        {
            error.WriteLine(result.Message);
            return ExitError;
        }

        if (result.Outcome == BackupOutcome.NotPossible)
        {
            error.WriteLine($"Невозможно выполнить: {result.Message}");
            return ExitNotPossible;
        }

        if (result.Outcome == BackupOutcome.Unchanged)
        {
            output.WriteLine($"Пропущено: {result.Message}");
            return ExitSuccess;
        }

        error.WriteLine($"Ошибка: {result.Message}");
        return ExitError;
    }

    private static int PrintApiResult(ApiCommandResult result, TextWriter output, TextWriter error)
    {
        if (result.ExitCode == ExitSuccess)
        {
            output.WriteLine($"OK: {result.Message}");
            return ExitSuccess;
        }

        if (result.ExitCode == ExitNotPossible)
        {
            error.WriteLine($"Невозможно выполнить: {result.Message}");
            return ExitNotPossible;
        }

        error.WriteLine($"Ошибка: {result.Message}");
        return ExitError;
    }

    private static int PrintVerifyResult(VerifyResult result, TextWriter output, TextWriter error)
    {
        if (result.Warning is not null)
        {
            output.WriteLine($"Предупреждение: {result.Warning}");
        }

        if (result.IsValid)
        {
            output.WriteLine("OK: контрольные суммы совпадают.");
            return ExitSuccess;
        }

        error.WriteLine("Проверка не пройдена:");
        foreach (var mismatch in result.Mismatches)
        {
            error.WriteLine($"  - {mismatch}");
        }

        return result.Mismatches.Any(m => m.StartsWith("Версия не найдена", StringComparison.OrdinalIgnoreCase)) ||
               result.Mismatches.Any(m => m.StartsWith("Манифест", StringComparison.OrdinalIgnoreCase))
            ? ExitNotPossible
            : ExitError;
    }

    private static int PrintVerify(string json, TextWriter output, TextWriter error)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var isValid = root.TryGetProperty("isValid", out var valid) && valid.ValueKind == JsonValueKind.True;
            var warning = root.TryGetProperty("warning", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            var mismatches = new List<string>();
            if (root.TryGetProperty("mismatches", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.GetString() is { Length: > 0 } text)
                    {
                        mismatches.Add(text);
                    }
                }
            }

            return PrintVerifyResult(new VerifyResult(isValid, mismatches, warning), output, error);
        }
        catch (JsonException)
        {
            error.WriteLine("Не удалось разобрать ответ проверки.");
            return ExitError;
        }
    }

    private static void PrintProjects(IReadOnlyList<ProjectView> projects, TextWriter output)
    {
        if (projects.Count == 0)
        {
            output.WriteLine("Проекты не найдены. Проверьте корневые папки в настройках.");
            return;
        }

        foreach (var project in projects)
        {
            output.WriteLine(project.Name);
            output.WriteLine($"  путь: {project.Path}");
            output.WriteLine($"  последнее изменение: {FormatDate(project.LastModifiedUtc)}");
            output.WriteLine($"  последний бэкап: {project.LastBackupVersion ?? "нет"} ({FormatDate(project.LastBackupUtc)})");
            output.WriteLine($"  версий: {project.VersionCount}");
            output.WriteLine($"  статус: {project.Status}{(project.HasNameCollision ? " [дубль имени]" : string.Empty)}");
        }
    }

    private static int PrintCheck(IReadOnlyList<ProjectView> projects, TextWriter output)
    {
        var needBackup = projects.Where(p => p.NeedsBackup).ToList();
        if (needBackup.Count == 0)
        {
            output.WriteLine("Бэкап не требуется: все проекты имеют свежие версии.");
            return ExitSuccess;
        }

        output.WriteLine("Требуется бэкап:");
        foreach (var project in needBackup)
        {
            output.WriteLine($"  {project.Name}: {project.Status} (последний бэкап: {project.LastBackupVersion ?? "нет"})");
        }

        return ExitSuccess;
    }

    private static string FormatDate(DateTimeOffset? value)
        => value is null ? "—" : value.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static ParsedCommand Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return ParsedCommand.Help();
        }

        var first = args[0];
        if (first is "-h" or "--help" or "help" or "/?")
        {
            return ParsedCommand.Help();
        }

        if (!string.Equals(first, "backup", StringComparison.OrdinalIgnoreCase))
        {
            throw new CliUsageException($"Неизвестная команда: {first}");
        }

        if (args.Length < 2)
        {
            throw new CliUsageException("Не указана подкоманда backup.");
        }

        var verb = args[1].ToLowerInvariant();
        var rest = args.Skip(2).ToArray();
        var force = rest.Any(a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));
        var positional = rest.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToArray();

        return verb switch
        {
            "list" when positional.Length == 0 => new ParsedCommand(Verb.List, null, null, force, false),
            "list" => throw new CliUsageException("backup list не принимает аргументов."),
            "check" when positional.Length == 0 => new ParsedCommand(Verb.Check, null, null, force, false),
            "check" => throw new CliUsageException("backup check не принимает аргументов."),
            "create" when positional.Length == 1 => new ParsedCommand(Verb.Create, positional[0], null, force, false),
            "create" => throw new CliUsageException("Использование: backup create <проект> [--force]"),
            "overwrite" when positional.Length == 2 => new ParsedCommand(Verb.Overwrite, positional[0], positional[1], force, false),
            "overwrite" => throw new CliUsageException("Использование: backup overwrite <проект> <версия> [--force]"),
            "verify" when positional.Length == 2 => new ParsedCommand(Verb.Verify, positional[0], positional[1], force, false),
            "verify" => throw new CliUsageException("Использование: backup verify <проект> <версия>"),
            _ => throw new CliUsageException($"Неизвестная подкоманда: {verb}"),
        };
    }

    public static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("UE Backup Agent — CLI");
        writer.WriteLine();
        writer.WriteLine("Использование: UeBackupAgent backup <команда> [аргументы]");
        writer.WriteLine();
        writer.WriteLine("  backup list                          показать проекты и их бэкапы");
        writer.WriteLine("  backup create <проект> [--force]     создать бэкап проекта");
        writer.WriteLine("  backup overwrite <проект> <версия>   перезаписать версию (атомарно)");
        writer.WriteLine("  backup check                         показать проекты, которым нужен бэкап");
        writer.WriteLine("  backup verify <проект> <версия>      проверить контрольные суммы версии");
        writer.WriteLine();
        writer.WriteLine("  --force   разрешить бэкап при запущенном Unreal Editor");
        writer.WriteLine("            (версия помечается как неконсистентная)");
        writer.WriteLine();
        writer.WriteLine("Коды выхода: 0 — успех, 1 — ошибка, 2 — операция невозможна.");
        writer.WriteLine("При запущенном приложении команды выполняются через его локальный API.");
    }

    private enum Verb
    {
        List,
        Create,
        Overwrite,
        Check,
        Verify,
    }

    private sealed record ParsedCommand(Verb Verb, string? Project, string? Version, bool Force, bool ShowHelp)
    {
        public static ParsedCommand Help() => new(Verb.List, null, null, false, true);
    }

    private sealed class CliUsageException : Exception
    {
        public CliUsageException(string message)
            : base(message)
        {
        }
    }
}
