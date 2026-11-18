// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Exceptions;
using RomExtractor.AbDownload.Utils;

namespace RomExtractor.AbDownload.Connection;

/// <summary>
/// HTTP 客户端抽象（忠实移植自原版 connection/HttpDownloaderClient.kt）。
/// </summary>
public abstract class HttpDownloaderClient
{
    /// <summary>最先放置，可被其他头覆盖。</summary>
    public Dictionary<string, string> DefaultHeadersInFirst() => new();

    /// <summary>最后放置，覆盖已存在的头。</summary>
    public Dictionary<string, string> DefaultHeadersInLast() => new()
    {
        ["accept-encoding"] = "identity",
    };

    protected abstract Task<HttpResponseInfo> ActualHeadAsync(
        IHttpDownloadCredentials credentials, long? start, long? end, CancellationToken ct);

    protected abstract Task<Connection<HttpResponseInfo>> ActualConnectAsync(
        IHttpBasedDownloadCredentials credentials, long? start, long? end, CancellationToken ct);

    public Task<HttpResponseInfo> HeadAsync(
        IHttpDownloadCredentials credentials, long? start, long? end, CancellationToken ct)
        => ActualHeadAsync(credentials, start, end, ct);

    public Task<Connection<HttpResponseInfo>> ConnectAsync(
        IHttpBasedDownloadCredentials credentials, long? start, long? end, CancellationToken ct)
        => ActualConnectAsync(credentials, start, end, ct);

    /// <summary>
    /// 探测服务器是否支持续传（对齐原版 test）。请求 bytes=0-255，若成功且总长 != 256 则支持。
    /// 部分 CDN/签名链接会对 HEAD 直接返回 403/405，此时改用真实 Range GET 兜底探测。
    /// </summary>
    public async Task<HttpResponseInfo> TestAsync(IHttpDownloadCredentials credentials, CancellationToken ct)
    {
        const long rangeStart = 0, rangeEnd = 255, rangeLength = 256;

        // 1) 带 Range 的 HEAD：同时探测「续传支持」与总长
        HttpResponseInfo? last = null;
        try
        {
            var response = await HeadAsync(credentials, rangeStart, rangeEnd, ct).ConfigureAwait(false);
            // 416（Range 不可满足）+ 总长 0/未报 → 资源是 0 字节空文件：
            // bytes=0-255 对空文件永远不可满足，原样返回会让空文件被当成探测失败永远下不下来
            if (response.StatusCode == 416 && response.ContentRange?.FullSize is null or 0)
                return EmptyResourceInfo(credentials.Link);
            // 确认返回 206 Partial Content 且总长 != 256 才算真正支持 Range
            if (response.IsSuccessFul && response.IsPartial && response.TotalLength != rangeLength)
                return response;
            last = response;
        }
        catch (Exception e)
        {
            if (ExceptionUtils.IsNormalCancellation(e)) throw;
            // 有些服务器收到 bytes=0-255 会重置连接，视为不支持续传
        }

        // 2) 无 Range 的 HEAD
        try
        {
            var response = await HeadAsync(credentials, null, null, ct).ConfigureAwait(false);
            if (response.IsSuccessFul && response.IsPartial)
                return response;
            // 回 200 时 Range 支持未知，不能就此判定不支持——落到第 3 步真实 Range GET 兜底
            //（GitHub Actions 产物签名 URL 即此类：HEAD 忽略 Range 一律 200，GET 正常 206）
            last = response;
        }
        catch (Exception e)
        {
            if (ExceptionUtils.IsNormalCancellation(e)) throw;
        }

        // 3) HEAD 被拒（403/405 等）或 HEAD 返回 200（重定向丢失 Range 等）时，改用真实 Range GET 兜底
        if (last is null || last.StatusCode is 400 or 403 or 405 or 501
            || (last.IsSuccessFul && !last.IsPartial))
        {
            try
            {
                using var conn = await ConnectAsync(credentials, rangeStart, rangeEnd, ct).ConfigureAwait(false);
                return conn.ResponseInfo;
            }
            catch (Exception e)
            {
                if (ExceptionUtils.IsNormalCancellation(e)) throw;
                if (e is UnSuccessfulResponseException u)
                {
                    // GET bytes=0-255 收到 416：同上，视为 0 字节空文件而非失败
                    if (u.Code == 416) return EmptyResourceInfo(credentials.Link);
                    return new HttpResponseInfo(u.Code, u.Msg, credentials.Link);
                }
                if (last is not null) return last;
                throw;
            }
        }

        return last;
    }

    public static (string Name, string Value) CreateRangeHeader(long start, long? end)
        => ("Range", $"bytes={start}-{(end.HasValue ? end.Value.ToString() : "")}");

    public static string GetDefaultUserAgent() => UserAgent.GetDefault();

    /// <summary>416 = 空资源：合成一个成功响应，声明「支持续传、总长 0」，
    /// 让任务走正常建段→空文件→完成流程，而不是探测失败。</summary>
    private static HttpResponseInfo EmptyResourceInfo(string url) => new(
        206, "Partial Content", url,
        responseHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["content-length"] = "0",
            ["content-range"] = "bytes */0",
        });
}
