// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using RomExtractor.AbDownload.Connection;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Utils;
using RomExtractor.Models;
using ProxySettings = RomExtractor.Services.ProxySettings;
using ProxyType = RomExtractor.Services.ProxyType;

namespace RomExtractor.AbDownload;

/// <summary>
/// 下载管理器（对应原版 downloader core 的 DownloadManager）。
/// 提供 HttpClient、设置、EmptyFileCreator，并作为 HttpDownloadJob 的宿主。
/// </summary>
public sealed class AbDownloadManager : IHttpJobHost
{
    public const int MaxConnectionsPerServer = DownloadTask.MaxWorkers;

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

    /// <summary>输出文件名去重回调（上层 DownloadManager 注入，引擎不感知任务列表；未注入时原名返回）。</summary>
    public Func<string, string, long, string>? DedupName { get; set; }

    string IHttpJobHost.DedupOutputName(string folder, string name, long selfId)
        => DedupName?.Invoke(folder, name, selfId) ?? name;

    private HttpClient _http;
    private HttpDownloaderClient _client;

    public AbDownloadManager()
    {
        // 构造时先给直连客户端；代理设置由 UpdateProxyAsync 异步探活后再重建
        //（探活是异步等待，不能放进构造函数）
        _http = CreateDirectHttpClient();
        _client = new HttpClientDownloaderClient(_http);
    }

    public HttpDownloaderClient Client => _client;

    /// <summary>
    /// 更新代理设置并重建 HttpClient。
    /// 设置没变时直接返回（DownloadPage 每次导航都会用保存的设置调一次，不能每次都换客户端）。
    /// 旧 HttpClient 不 dispose：正在下载的 job/分段可能还握着它发起的连接，
    /// dispose 会把 ObjectDisposedException 砸进下载循环；交给 GC + PooledConnectionLifetime 自然回收。
    /// </summary>
    public async Task UpdateProxyAsync(ProxySettings proxy)
    {
        var p = proxy ?? new ProxySettings();
        if (p.Type == CurrentProxy.Type
            && p.Port == CurrentProxy.Port
            && string.Equals(p.Address, CurrentProxy.Address, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Username, CurrentProxy.Username, StringComparison.Ordinal)
            && string.Equals(p.Password, CurrentProxy.Password, StringComparison.Ordinal))
            return;

        CurrentProxy = p;
        _http = await CreateHttpClientAsync();
        _client = new HttpClientDownloaderClient(_http);
    }

    private async Task<HttpClient> CreateHttpClientAsync()
    {
        // 应用内代理开着但代理客户端没启动时，直接连代理会整批下载失败 —— 先探活，探不到就回退直连
        var useProxy = CurrentProxy.IsEnabled && await IsProxyReachableAsync(CurrentProxy);
        if (CurrentProxy.IsEnabled && !useProxy)
            AbLog.E("proxy", $"代理 {CurrentProxy.Address}:{CurrentProxy.Port} 无法连接，本次回退直连");

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = MaxConnectionsPerServer,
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

    /// <summary>构造期用的直连客户端（探活无法在构造函数里异步等待）。</summary>
    private static HttpClient CreateDirectHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = MaxConnectionsPerServer,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            UseProxy = false,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent.Default);
        return c;
    }

    /// <summary>探测代理端口是否真的在监听（代理正常时耗时几毫秒，只有代理挂了才会等到超时）。
    /// 异步等待：之前用 .Wait(1s) 同步阻塞，代理挂掉时会把调用线程（UI）卡满 1 秒。</summary>
    private static async Task<bool> IsProxyReachableAsync(ProxySettings p)
    {
        if (string.IsNullOrWhiteSpace(p.Address) || p.Port <= 0) return false;
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await tcp.ConnectAsync(p.Address, p.Port, timeout.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    /// <summary>创建下载任务（对齐原版 HttpDownloader/DownloadManager 的建任务流程）。</summary>
    public HttpDownloadJob CreateJob(HttpDownloadItem item) => new(item, this);
}
