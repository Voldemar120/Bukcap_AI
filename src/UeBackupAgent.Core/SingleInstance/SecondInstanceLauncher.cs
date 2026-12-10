using System.Net.Http;
using UeBackupAgent.Core.Session;

namespace UeBackupAgent.Core.SingleInstance;

/// <summary>
/// Second-instance behaviour (R17/A6): find the running instance through its protected session
/// file, confirm its loopback API answers, then ask the host to open that URL. The second process
/// writes nothing and exits.
/// </summary>
public static class SecondInstanceLauncher
{
    public static bool TryOpenExistingInterface(AppPaths paths, Func<string, bool> opener, TimeSpan? wait = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(opener);

        var sessionFile = new SessionFile(paths.SessionPath);
        var deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(5));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        while (DateTime.UtcNow < deadline)
        {
            var session = sessionFile.Read();
            if (session is not null)
            {
                var url = $"http://127.0.0.1:{session.Port}/";
                try
                {
                    using var response = http.GetAsync(url + "api/health").GetAwaiter().GetResult();
                    if (response.IsSuccessStatusCode)
                    {
                        // Ask the running instance to show its window, then open the interface.
                        TryShowWindow(http, url, session.Token);
                        return opener(url);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
                {
                    // The first instance may still be starting; retry until the deadline.
                }
            }

            Thread.Sleep(250);
        }

        return false;
    }

    /// <summary>Best effort: the first instance brings its status window back to the foreground.</summary>
    private static void TryShowWindow(HttpClient http, string baseUrl, string token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "api/ui/show");
            request.Headers.Add("X-Agent-Token", token);
            using var response = http.SendAsync(request).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException)
        {
            // Showing the window is a convenience; opening the page is enough.
        }
    }
}
