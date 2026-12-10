using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace UeBackupAgent.Core.Versions;

/// <summary>
/// Version directory naming (R14): <c>&lt;ProjectName&gt;_v&lt;N&gt;_&lt;dd-MM-yyyy&gt;</c>.
/// Windows-invalid characters are replaced and the whole name is limited to 100 characters;
/// the local operation date is used so an operator sees the date of the backup run.
/// </summary>
public static class VersionName
{
    public const int MaxLength = 100;

    private static readonly char[] InvalidChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    private static readonly Regex VersionPattern = new(
        @"_v(?<number>\d{1,9})_",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string Create(string projectName, int version, DateOnly localDate)
    {
        if (version < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(version), "Version must be >= 1.");
        }

        var suffix = $"_v{version.ToString(CultureInfo.InvariantCulture)}_" +
                     localDate.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);

        var sanitized = Sanitize(projectName);
        var budget = MaxLength - suffix.Length;
        if (budget < 1)
        {
            // Only possible with absurdly large version numbers; keep the suffix valid.
            return suffix.Length <= MaxLength ? suffix.TrimStart('_') : suffix[..MaxLength];
        }

        if (sanitized.Length > budget)
        {
            sanitized = sanitized[..budget].TrimEnd('.', ' ');
        }

        if (sanitized.Length == 0)
        {
            sanitized = "project";
        }

        return sanitized + suffix;
    }

    public static string Sanitize(string? projectName)
    {
        var source = (projectName ?? string.Empty).Trim();
        var builder = new StringBuilder(source.Length);

        foreach (var ch in source)
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidChars, ch) >= 0)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(ch);
            }
        }

        var result = builder.ToString().TrimEnd('.', ' ');
        return result.Length == 0 ? "project" : result;
    }

    /// <summary>Extracts <c>N</c> from a name like <c>MyGame_v12_09-12-2026</c>. Null when absent.</summary>
    public static int? TryParseVersionNumber(string? directoryName)
    {
        if (string.IsNullOrEmpty(directoryName))
        {
            return null;
        }

        var match = VersionPattern.Match(directoryName);
        if (!match.Success)
        {
            return null;
        }

        return int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : null;
    }
}
