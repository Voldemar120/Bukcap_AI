using System.Reflection;

namespace UeBackupAgent.Core.Api;

/// <summary>
/// Serves the UI from embedded resources only. Requests are resolved by exact logical path, so a
/// path-traversal attempt can never produce a file outside the embedded <c>wwwroot</c> tree (S-01).
/// </summary>
public static class EmbeddedWebRoot
{
    private const string ResourcePrefix = "wwwroot";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> ResourceMap = new(BuildMap);

    public static IEnumerable<string> Paths => ResourceMap.Value.Keys;

    public static bool TryGetResourceName(string logicalPath, out string resourceName)
    {
        var normalized = Normalize(logicalPath);
        if (ResourceMap.Value.TryGetValue(normalized, out var found))
        {
            resourceName = found;
            return true;
        }

        resourceName = string.Empty;
        return false;
    }

    public static string? ReadText(string logicalPath)
    {
        if (!TryGetResourceName(logicalPath, out var resourceName))
        {
            return null;
        }

        using var stream = typeof(EmbeddedWebRoot).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string ContentType(string logicalPath)
    {
        var extension = System.IO.Path.GetExtension(Normalize(logicalPath));
        return extension.ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".png" => "image/png",
            _ => "application/octet-stream",
        };
    }

    private static string Normalize(string? logicalPath)
    {
        var value = (logicalPath ?? string.Empty).Replace('\\', '/').Trim();
        if (!value.StartsWith('/'))
        {
            value = "/" + value;
        }

        return value.Length == 0 ? "/index.html" : value;
    }

    private static IReadOnlyDictionary<string, string> BuildMap()
    {
        var assembly = typeof(EmbeddedWebRoot).Assembly;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relative = resource[ResourcePrefix.Length..].Replace('\\', '/').TrimStart('/');
            if (relative.Length == 0)
            {
                continue;
            }

            map["/" + relative] = resource;
        }

        return map;
    }
}
