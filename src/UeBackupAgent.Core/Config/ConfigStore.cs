using System.Text;
using System.Text.Json;

namespace UeBackupAgent.Core.Config;

/// <summary>
/// Loads, validates and atomically persists <see cref="AppConfig"/>.
/// Writes go to a temporary file in the same directory and then replace the target, so a crash
/// can never leave a half-written config behind.
/// </summary>
public sealed class ConfigStore
{
    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "schemaVersion",
        "projectRoots",
        "shareRoot",
        "intervalHours",
        "staleDays",
        "retentionDays",
        "maxScanDepth",
        "port",
        "excludedPlugins",
        "excludedFolders",
        "autoStart",
        "shareUser",
    };

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public ConfigStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("path is required", nameof(path));
        }

        Path = System.IO.Path.GetFullPath(path);
    }

    public string Path { get; }

    /// <summary>Loads settings, returning defaults when the file does not exist yet.</summary>
    public AppConfig Load()
    {
        if (!File.Exists(Path))
        {
            return AppConfig.CreateDefault();
        }

        var json = File.ReadAllText(Path, Encoding.UTF8);
        AppConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<AppConfig>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new ConfigException("Файл настроек повреждён и не может быть прочитан.", ex);
        }

        if (config is null)
        {
            throw new ConfigException("Файл настроек пуст.");
        }

        config.SchemaVersion = config.SchemaVersion <= 0 ? AppConfig.CurrentSchemaVersion : config.SchemaVersion;
        Normalize(config);

        var validation = config.Validate();
        if (!validation.IsValid)
        {
            throw new ConfigException($"Настройки не прошли проверку: {validation.Summary}");
        }

        return config;
    }

    public bool TryLoad(out AppConfig config, out string? error)
    {
        try
        {
            config = Load();
            error = null;
            return true;
        }
        catch (ConfigException ex)
        {
            config = AppConfig.CreateDefault();
            error = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            config = AppConfig.CreateDefault();
            error = $"Не удалось прочитать настройки: {ex.Message}";
            return false;
        }
    }

    public void Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Normalize(config);

        var validation = config.Validate();
        if (!validation.IsValid)
        {
            throw new ConfigException($"Настройки не прошли проверку: {validation.Summary}");
        }

        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(config, SerializerOptions);
        WriteAtomically(json);
    }

    /// <summary>Serializes settings for export. Secrets are never part of the config model.</summary>
    public static string Export(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return JsonSerializer.Serialize(config, SerializerOptions);
    }

    /// <summary>
    /// Imports settings from JSON. Unknown fields, wrong types and schema violations are rejected
    /// instead of being silently ignored.
    /// </summary>
    public AppConfig Import(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ConfigException("Импортируемый документ пуст.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException ex)
        {
            throw new ConfigException("Импортируемый документ не является корректным JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ConfigException("Корень импортируемого документа должен быть объектом.");
            }

            foreach (var property in root.EnumerateObject())
            {
                if (!AllowedFields.Contains(property.Name))
                {
                    throw new ConfigException($"Неизвестное поле настроек: {property.Name}");
                }

                ValidatePropertyType(property);
            }

            AppConfig? config;
            try
            {
                config = root.Deserialize<AppConfig>(SerializerOptions);
            }
            catch (JsonException ex)
            {
                throw new ConfigException("Импортируемые настройки имеют неверный формат.", ex);
            }

            if (config is null)
            {
                throw new ConfigException("Импортируемые настройки пусты.");
            }

            config.SchemaVersion = config.SchemaVersion <= 0 ? AppConfig.CurrentSchemaVersion : config.SchemaVersion;
            Normalize(config);

            var validation = config.Validate();
            if (!validation.IsValid)
            {
                throw new ConfigException($"Импортируемые настройки не прошли проверку: {validation.Summary}");
            }

            return config;
        }
    }

    public AppConfig ImportFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new ConfigException($"Файл настроек не найден: {path}");
        }

        return Import(File.ReadAllText(path, Encoding.UTF8));
    }

    private static void ValidatePropertyType(JsonProperty property)
    {
        var kind = property.Value.ValueKind;
        bool valid = property.Name switch
        {
            "schemaVersion" or "intervalHours" or "staleDays" or "retentionDays" or "maxScanDepth" or "port" => kind == JsonValueKind.Number,
            "autoStart" => kind is JsonValueKind.True or JsonValueKind.False,
            "shareRoot" or "shareUser" => kind == JsonValueKind.String,
            "projectRoots" or "excludedPlugins" or "excludedFolders" => kind == JsonValueKind.Array
                && property.Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String),
            _ => true,
        };

        if (!valid)
        {
            throw new ConfigException($"Поле настроек '{property.Name}' имеет неверный тип.");
        }
    }

    private static void Normalize(AppConfig config)
    {
        config.ShareRoot = (config.ShareRoot ?? string.Empty).Trim();
        config.ShareUser = (config.ShareUser ?? string.Empty).Trim();
        config.ProjectRoots = NormalizeList(config.ProjectRoots);
        config.ExcludedPlugins = NormalizeList(config.ExcludedPlugins);
        config.ExcludedFolders = NormalizeList(config.ExcludedFolders);
    }

    private static List<string> NormalizeList(List<string>? values)
    {
        if (values is null)
        {
            return new List<string>();
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(values.Count);
        foreach (var value in values)
        {
            var trimmed = value?.Trim() ?? string.Empty;
            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                continue;
            }

            result.Add(trimmed);
        }

        return result;
    }

    private void WriteAtomically(string content)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        Storage.AtomicFile.WriteAllText(Path, content, new UTF8Encoding(false));
    }
}
