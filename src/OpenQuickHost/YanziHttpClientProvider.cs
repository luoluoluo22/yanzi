using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using OpenQuickHost.Sync;

namespace OpenQuickHost;

public static class YanziHttpClientProvider
{
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        UseProxy = true,
        Proxy = ResolveDefaultProxy()
    };

    public static HttpClient Shared { get; } = new(SharedHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    public static IWebProxy? ResolveDefaultProxy()
    {
        using var sys = YanziProxyFileDownloader.CreateSystemProxyHandler();
        return sys.Proxy ?? WebRequest.DefaultWebProxy;
    }

    public static Uri? TryDetectLocalClashProxy()
    {
        try
        {
            using var tcp = new TcpClient();
            if (tcp.ConnectAsync(IPAddress.Loopback, 7890).Wait(120) && tcp.Connected)
                return new Uri("http://127.0.0.1:7890");
        }
        catch { }
        return null;
    }

    public static HttpRequestMessage CreateGitHubRequest(HttpMethod method, string url, string? bearerToken = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(bearerToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Yanzi", "0.1"));
        return req;
    }
}