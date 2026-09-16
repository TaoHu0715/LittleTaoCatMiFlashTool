using RomExtractor.AbDownload.Connection;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Utils;
using ProxySettings = RomExtractor.Services.ProxySettings;
using ProxyType = RomExtractor.Services.ProxyType;

namespace RomExtractor.AbDownload;

/// <summary>
/// 下载管理器（对应原版 downloader core 的 DownloadManager）。
/// 提供 HttpClient、设置、EmptyFileCreator，并作为 HttpDownloadJob 的宿主。
/// </summary>
public sealed class AbDownloadManager : IHttpJobHost
{
    public DownloadSettings Settings { get; } = new();
    public EmptyFileCreator EmptyFileCreator { get; } = new();

    /// <summary>全局限速器（所有任务共享）。</summary>
    public SpeedLimiter GlobalSpeedLimiter { get; } = new();

    /// <summary>当前代理设置。</summary>
    public ProxySettings CurrentProxy { get; private set; } = new();

    EmptyFileCreator IHttpJobHost.EmptyFileCreator => EmptyFileCreator;
    SpeedLimiter IHttpJobHost.GlobalSpeedLimiter => GlobalSpeedLimiter;
    bool IHttpJobHost.AppendExtensionToIncompleteDownloads => Settings.AppendExtensionToIncompleteDownloads;
    int IHttpJobHost.DefaultThreadCount => Settings.DefaultThreadCount;
    long IHttpJobHost.MinPartSize => Settings.MinPartSize;
    int IHttpJobHost.MaxDownloadRetryCount => Settings.MaxDownloadRetryCount;
    bool IHttpJobHost.DynamicPartCreationMode => Settings.DynamicPartCreationMode;
    bool IHttpJobHost.UseServerLastModifiedTime => Settings.UseServerLastModifiedTime;
    HttpDownloaderClient IHttpJobHost.Client => _client;

    private HttpClient _http;
    private HttpDownloaderClient _client;

    public AbDownloadManager()
    {
        _http = CreateHttpClient();
        _client = new HttpClientDownloaderClient(_http);
    }

    public HttpDownloaderClient Client => _client;

    /// <summary>
    /// 更新代理设置并重建 HttpClient。
    /// 设置没变时直接返回（DownloadPage 每次导航都会用保存的设置调一次，不能每次都换客户端）。
    /// 旧 HttpClient 不 dispose：正在下载的 job/分段可能还握着它发起的连接，
    /// dispose 会把 ObjectDisposedException 砸进下载循环；交给 GC + PooledConnectionLifetime 自然回收。
    /// </summary>
    public void UpdateProxy(ProxySettings proxy)
    {
        var p = proxy ?? new ProxySettings();
        if (p.Type == CurrentProxy.Type
            && p.Port == CurrentProxy.Port
            && string.Equals(p.Address, CurrentProxy.Address, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Username, CurrentProxy.Username, StringComparison.Ordinal)
            && string.Equals(p.Password, CurrentProxy.Password, StringComparison.Ordinal))
            return;

        CurrentProxy = p;
        _http = CreateHttpClient();
        _client = new HttpClientDownloaderClient(_http);
    }

    private HttpClient CreateHttpClient()
    {
        // 应用内代理开着但代理客户端没启动时，直接连代理会整批下载失败 —— 先探活，探不到就回退直连
        var useProxy = CurrentProxy.IsEnabled && IsProxyReachable(CurrentProxy);
        if (CurrentProxy.IsEnabled && !useProxy)
            AbLog.E("proxy", $"代理 {CurrentProxy.Address}:{CurrentProxy.Port} 无法连接，本次回退直连");

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 256,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            // 应用内未启用代理时直连，避免系统代理失效（代理客户端未开）导致全部请求失败
            UseProxy = useProxy,
        };

        if (useProxy)
        {
            if (CurrentProxy.Type == ProxyType.Http)
                handler.Proxy = new System.Net.WebProxy(CurrentProxy.Address, CurrentProxy.Port);
            else if (CurrentProxy.Type == ProxyType.Socks5)
                handler.Proxy = new System.Net.WebProxy($"socks5://{CurrentProxy.Address}:{CurrentProxy.Port}");

            if (handler.Proxy is not null && !string.IsNullOrEmpty(CurrentProxy.Username))
                handler.Proxy.Credentials = new System.Net.NetworkCredential(CurrentProxy.Username, CurrentProxy.Password);
        }

        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent.Default);
        return c;
    }

    /// <summary>探测代理端口是否真的在监听（代理正常时耗时几毫秒，只有代理挂了才会等到超时）。</summary>
    private static bool IsProxyReachable(ProxySettings p)
    {
        if (string.IsNullOrWhiteSpace(p.Address) || p.Port <= 0) return false;
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            return tcp.ConnectAsync(p.Address, p.Port).Wait(TimeSpan.FromSeconds(1)) && tcp.Connected;
        }
        catch { return false; }
    }

    /// <summary>创建下载任务（对齐原版 HttpDownloader/DownloadManager 的建任务流程）。</summary>
    public HttpDownloadJob CreateJob(HttpDownloadItem item) => new(item, this);
}
