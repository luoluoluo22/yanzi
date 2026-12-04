using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace OpenQuickHost;

/// <summary>
/// 统一的 HttpClient 出口：通过 SocketsHttpHandler 连接池复用连接并定期刷新 DNS，
/// 避免各处频繁 new HttpClient() 导致 Socket 耗尽。
/// </summary>
public static class YanziHttpClientProvider
{
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    public static HttpClient Shared { get; } = new(SharedHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    public static HttpRequestMessage CreateGitHubRequest(HttpMethod method, string url, string? bearerToken = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Yanzi", "0.1"));
        return request;
    }
}