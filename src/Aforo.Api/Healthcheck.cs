namespace Aforo.Api;

/// <summary>
/// <c>aforo healthcheck [url]</c>: 0 when /readyz answers 200, 1 otherwise. The compose healthcheck
/// runs it inside the chiseled image, which has no shell or curl (docker phase D2).
/// </summary>
public static class Healthcheck
{
    public static Uri Target(string? url, Func<string, string?>? getenv = null)
    {
        var env = getenv ?? Environment.GetEnvironmentVariable;
        var port = env("AFORO_PORT") is { Length: > 0 } p ? p : "8080";
        return new Uri((url ?? $"http://127.0.0.1:{port}").TrimEnd('/') + "/readyz");
    }

    public static async Task<int> RunAsync(string? url, HttpMessageHandler? handler = null)
    {
        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(3);
        try
        {
            using var res = await client.GetAsync(Target(url)).ConfigureAwait(false);
            return res.IsSuccessStatusCode ? 0 : 1;
        }
        catch (HttpRequestException)
        {
            return 1;
        }
        catch (TaskCanceledException)
        {
            return 1;
        }
    }
}
