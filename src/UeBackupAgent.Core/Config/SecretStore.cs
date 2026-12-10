using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UeBackupAgent.Core.Config;

/// <summary>
/// Stores the share password with Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>).
/// The protected blob is only usable by the same Windows user on the same machine, it never
/// appears in the config file, in exports, in logs or in API responses.
/// </summary>
public sealed class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("UeBackupAgent.Secrets.v1");

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public SecretStore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("path is required", nameof(path));
        }

        Path = System.IO.Path.GetFullPath(path);
    }

    public string Path { get; }

    public bool HasSharePassword()
    {
        if (!File.Exists(Path))
        {
            return false;
        }

        return GetSharePassword() is { Length: > 0 };
    }

    public void SetSharePassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            Clear();
            return;
        }

        var payload = JsonSerializer.Serialize(new SecretPayload { SharePassword = password }, SerializerOptions);
        var plain = Encoding.UTF8.GetBytes(payload);
        var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        Storage.AtomicFile.WriteAllText(Path, Convert.ToBase64String(protectedBytes), new UTF8Encoding(false));
    }

    /// <summary>Returns the stored password, or <c>null</c> when absent or undecryptable.</summary>
    public string? GetSharePassword()
    {
        if (!File.Exists(Path))
        {
            return null;
        }

        try
        {
            var encoded = File.ReadAllText(Path, Encoding.UTF8).Trim();
            if (encoded.Length == 0)
            {
                return null;
            }

            var protectedBytes = Convert.FromBase64String(encoded);
            var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            var payload = JsonSerializer.Deserialize<SecretPayload>(plain, SerializerOptions);
            return payload?.SharePassword;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            // Wrong user/machine, corrupted blob: behave as "no stored secret".
            return null;
        }
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deleting a secret is best effort; a later attempt retries.
        }
    }

    private sealed class SecretPayload
    {
        public string SharePassword { get; set; } = string.Empty;
    }
}
