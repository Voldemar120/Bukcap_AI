using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UeBackupAgent.Core.Session;

/// <summary>
/// Information a CLI invocation needs to talk to an already running instance: the loopback port
/// and the per-process API token. The file is DPAPI-protected for the current user, so the token
/// is never readable by another account and never written into logs.
/// </summary>
public sealed record AgentSession(int Port, string Token, int ProcessId, DateTimeOffset StartedUtc);

/// <summary>Reads/writes the DPAPI-protected session file.</summary>
public sealed class SessionFile
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("UeBackupAgent.Session.v1");

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public SessionFile(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
    }

    public string Path { get; }

    public void Write(AgentSession session)
    {
        var json = JsonSerializer.Serialize(session, SerializerOptions);
        var plain = Encoding.UTF8.GetBytes(json);
        var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        Storage.AtomicFile.WriteAllText(Path, Convert.ToBase64String(protectedBytes), new UTF8Encoding(false));
    }

    public AgentSession? Read()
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
            var session = JsonSerializer.Deserialize<AgentSession>(plain, SerializerOptions);
            return session is { Port: > 0 } && !string.IsNullOrWhiteSpace(session.Token) ? session : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Delete()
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
            // Best effort.
        }
    }
}
