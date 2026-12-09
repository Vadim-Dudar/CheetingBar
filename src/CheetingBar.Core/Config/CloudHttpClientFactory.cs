using System.Net;

namespace CheetingBar.Core.Config;

/// <summary>
/// Creates pooled, HTTP/2-capable HttpClient instances optimized for ultra-low latency
/// streaming and cloud STT, with active HTTP/2 keep-alive pings to avoid TLS cold starts.
/// </summary>
public static class CloudHttpClientFactory
{
    public const string OpenRouterReferer = "https://github.com/Vadim-Dudar/CheetingBar";
    public const string OpenRouterTitle = "CheetingBar";

    public static HttpClient Create(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 8,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            EnableMultipleHttp2Connections = true,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            KeepAlivePingDelay = TimeSpan.FromSeconds(25),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    public static void AddOpenRouterHeaders(HttpRequestMessage request, string? apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        request.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterReferer);
        request.Headers.TryAddWithoutValidation("X-Title", OpenRouterTitle);
    }

    /// <summary>
    /// Fires a lightweight non-blocking pre-connection request so DNS + TCP + TLS 1.3 + HTTP/2
    /// are already warm in the connection pool before the user presses Ask.
    /// </summary>
    public static void WarmUpEndpointAsync(HttpClient client, string url, string? bearerApiKey = null)
    {
        if (client is null || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                if (!string.IsNullOrWhiteSpace(bearerApiKey))
                {
                    req.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerApiKey.Trim());
                }

                using var _ = await client
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort connection warmup only.
            }
        });
    }
}
