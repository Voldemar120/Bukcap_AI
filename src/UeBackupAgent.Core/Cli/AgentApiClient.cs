using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace UeBackupAgent.Core.Cli;

/// <summary>
/// Minimal loopback HTTP client used by the CLI when the tray application already runs (R17).
/// Every call carries the per-process token from the protected session file.
/// </summary>
public sealed class AgentApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _token;

    public AgentApiClient(int port, string token)
    {
        _token = token;
        BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectTimeout = TimeSpan.FromSeconds(2),
        })
        {
            BaseAddress = BaseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public Uri BaseAddress { get; }

    public async Task<bool> HealthAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            using var response = await _http.GetAsync("api/health", cts.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TaskCanceledException)
        {
            return false;
        }
    }

    public async Task<T?> GetJsonAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(Common.TokenHeaderName, _token);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new CliApiException(response.StatusCode, ExtractMessage(body));
        }

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> GetTextAsync(string path, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(Common.TokenHeaderName, _token);

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new CliApiException(response.StatusCode, ExtractMessage(body));
        }

        return body;
    }

    public async Task<ApiCommandResult> PostAsync(string path, object? payload, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add(Common.TokenHeaderName, _token);

        if (payload is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, JsonSerializerOptions.Web),
                Encoding.UTF8,
                "application/json");
        }

        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new CliApiException(response.StatusCode, ExtractMessage(body));
        }

        return ApiCommandResult.Parse(body);
    }

    public void Dispose() => _http.Dispose();

    private static string ExtractMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "пустой ответ";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("message", out var message))
            {
                return message.GetString() ?? body;
            }
        }
        catch (JsonException)
        {
            // Not JSON: return the raw body.
        }

        return body;
    }
}

/// <summary>Result of an API command that maps onto a CLI exit code.</summary>
public sealed record ApiCommandResult(string Outcome, string Message, string? VersionName, int ExitCode)
{
    public static ApiCommandResult Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var outcome = root.TryGetProperty("outcome", out var o) ? o.GetString() ?? string.Empty : string.Empty;
            var message = root.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : body;
            var version = root.TryGetProperty("versionName", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var exitCode = root.TryGetProperty("exitCode", out var e) && e.TryGetInt32(out var code) ? code : 1;
            return new ApiCommandResult(outcome, message, version, exitCode);
        }
        catch (JsonException)
        {
            return new ApiCommandResult(string.Empty, body, null, 1);
        }
    }
}

public sealed class CliApiException : Exception
{
    public CliApiException(HttpStatusCode statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

internal static class Common
{
    public const string TokenHeaderName = "X-Agent-Token";
}
