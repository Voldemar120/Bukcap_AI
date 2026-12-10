using System.Text.Json.Serialization;

namespace UeBackupAgent.Core.Config;

/// <summary>
/// User settings. Contains no secrets: the share password lives only in the DPAPI-protected
/// secrets file, so a config export is always safe to share.
/// </summary>
public sealed class AppConfig
{
    public const int CurrentSchemaVersion = 1;

    public const int MinPort = 1024;
    public const int MaxPort = 65535;
    public const int MaxIntervalHours = 168;
    public const int MaxStaleDays = 365;
    public const int MaxRetentionDays = 3650;
    public const int ScanDepthLimit = 16;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Configured project roots (0..N).</summary>
    [JsonPropertyName("projectRoots")]
    public List<string> ProjectRoots { get; set; } = new();

    /// <summary>Backup destination, e.g. <c>\\server\backup</c> or a local folder.</summary>
    [JsonPropertyName("shareRoot")]
    public string ShareRoot { get; set; } = string.Empty;

    /// <summary>Background scan interval in hours.</summary>
    [JsonPropertyName("intervalHours")]
    public int IntervalHours { get; set; } = 6;

    /// <summary>"Long time without backup" threshold in days (0..365).</summary>
    [JsonPropertyName("staleDays")]
    public int StaleDays { get; set; } = 7;

    /// <summary>Versions older than this are deleted; the latest version is always kept.</summary>
    [JsonPropertyName("retentionDays")]
    public int RetentionDays { get; set; } = 90;

    /// <summary>Recursion limit for project discovery, relative to each root.</summary>
    [JsonPropertyName("maxScanDepth")]
    public int MaxScanDepth { get; set; } = 3;

    /// <summary>Loopback port of the web interface.</summary>
    [JsonPropertyName("port")]
    public int Port { get; set; } = 5089;

    /// <summary>Plugin directory names that are never copied.</summary>
    [JsonPropertyName("excludedPlugins")]
    public List<string> ExcludedPlugins { get; set; } = new();

    /// <summary>Additional folder names excluded from scan/copy, on top of the mandatory set.</summary>
    [JsonPropertyName("excludedFolders")]
    public List<string> ExcludedFolders { get; set; } = new();

    /// <summary>Registers the agent in HKCU Run.</summary>
    [JsonPropertyName("autoStart")]
    public bool AutoStart { get; set; }

    /// <summary>Optional explicit share user name. The password is never stored here.</summary>
    [JsonPropertyName("shareUser")]
    public string ShareUser { get; set; } = string.Empty;

    public static AppConfig CreateDefault() => new();

    public AppConfig Clone()
    {
        var clone = (AppConfig)MemberwiseClone();
        clone.ProjectRoots = new List<string>(ProjectRoots);
        clone.ExcludedPlugins = new List<string>(ExcludedPlugins);
        clone.ExcludedFolders = new List<string>(ExcludedFolders);
        return clone;
    }

    public ConfigValidationResult Validate()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(ShareRoot))
        {
            errors.Add("Не задан каталог бэкапов (shareRoot).");
        }
        else
        {
            if (!Path.IsPathRooted(ShareRoot))
            {
                errors.Add("Каталог бэкапов должен быть абсолютным путём.");
            }

            if (ContainsTraversal(ShareRoot))
            {
                errors.Add("Каталог бэкапов не должен содержать '..'.");
            }
        }

        if (SchemaVersion != CurrentSchemaVersion)
        {
            errors.Add($"Неподдерживаемая версия схемы настроек: {SchemaVersion}.");
        }

        if (IntervalHours < 1 || IntervalHours > MaxIntervalHours)
        {
            errors.Add($"Интервал проверки должен быть от 1 до {MaxIntervalHours} ч.");
        }

        if (StaleDays < 0 || StaleDays > MaxStaleDays)
        {
            errors.Add($"Порог «давно не бэкапили» должен быть от 0 до {MaxStaleDays} дней.");
        }

        if (RetentionDays < 1 || RetentionDays > MaxRetentionDays)
        {
            errors.Add($"Хранение версий должно быть от 1 до {MaxRetentionDays} дней.");
        }

        if (MaxScanDepth < 0 || MaxScanDepth > ScanDepthLimit)
        {
            errors.Add($"Глубина поиска должна быть от 0 до {ScanDepthLimit}.");
        }

        if (Port < MinPort || Port > MaxPort)
        {
            errors.Add($"Порт должен быть от {MinPort} до {MaxPort}.");
        }

        foreach (var root in ProjectRoots.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            if (!Path.IsPathRooted(root))
            {
                errors.Add($"Корень проектов должен быть абсолютным путём: {root}");
            }
            else if (ContainsTraversal(root))
            {
                errors.Add($"Корень проектов не должен содержать '..': {root}");
            }
        }

        foreach (var plugin in ExcludedPlugins.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (plugin.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || plugin.Contains("..", StringComparison.Ordinal))
            {
                errors.Add($"Исключаемый плагин должен быть именем каталога: {plugin}");
            }
        }

        foreach (var folder in ExcludedFolders.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            if (folder.IndexOfAny(new[] { '\\', '/', ':' }) >= 0 || folder.Contains("..", StringComparison.Ordinal))
            {
                errors.Add($"Исключаемая папка должна быть именем каталога: {folder}");
            }
        }

        if (ShareUser.Contains('\n') || ShareUser.Contains('\r'))
        {
            errors.Add("Имя пользователя шары содержит недопустимые символы.");
        }

        return new ConfigValidationResult(errors);
    }

    private static bool ContainsTraversal(string value)
        => value.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part == "..");
}

public sealed class ConfigValidationResult
{
    public ConfigValidationResult(IReadOnlyList<string> errors)
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }

    public bool IsValid => Errors.Count == 0;

    public string Summary => string.Join("; ", Errors);
}

public sealed class ConfigException : Exception
{
    public ConfigException(string message)
        : base(message)
    {
    }

    public ConfigException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
