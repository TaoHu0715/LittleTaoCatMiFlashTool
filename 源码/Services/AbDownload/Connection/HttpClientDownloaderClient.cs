using System.Net.Http.Headers;
using System.Text;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Exceptions;

namespace RomExtractor.AbDownload.Connection;

/// <summary>
/// 基于 .NET HttpClient 的下载客户端（对应原版 connection/OkHttpHttpDownloaderClient.kt）。
/// </summary>
public sealed class HttpClientDownloaderClient : HttpDownloaderClient
{
    private readonly HttpClient _client;

    public HttpClientDownloaderClient(HttpClient client) => _client = client;

    protected override async Task<HttpResponseInfo> ActualHeadAsync(
        IHttpDownloadCredentials credentials, long? start, long? end, CancellationToken ct)
    {
        using var req = BuildRequest(credentials, start, end, HttpMethod.Head);
        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        return ToResponseInfo(resp);
    }

    protected override async Task<Connection<HttpResponseInfo>> ActualConnectAsync(
        IHttpBasedDownloadCredentials credentials, long? start, long? end, CancellationToken ct)
    {
        var req = BuildRequest(credentials, start, end, HttpMethod.Get);
        HttpResponseMessage resp;
        try
        {
            resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch
        {
            req.Dispose();
            throw;
        }

        var info = ToResponseInfo(resp);
        if (!info.IsSuccessFul)
        {
            resp.Dispose();
            req.Dispose();
            throw new UnSuccessfulResponseException(info.StatusCode, info.Message);
        }

        var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new Connection<HttpResponseInfo>(stream, info.ContentLength ?? -1, info);
    }

    private HttpRequestMessage BuildRequest(
        IHttpBasedDownloadCredentials credentials, long? start, long? end, HttpMethod method)
    {
        var req = new HttpRequestMessage(method, credentials.Link);

        foreach (var (k, v) in DefaultHeadersInFirst())
            req.Headers.TryAddWithoutValidation(k, v);

        if (credentials.Headers is not null)
        {
            foreach (var (k, v) in credentials.Headers)
                req.Headers.TryAddWithoutValidation(k, v);
        }

        var ua = string.IsNullOrEmpty(credentials.UserAgent) ? UserAgent.GetDefault() : credentials.UserAgent!;
        req.Headers.TryAddWithoutValidation("User-Agent", ua);

        if (!string.IsNullOrEmpty(credentials.Username))
        {
            var token = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{credentials.Username}:{credentials.Password}"));
            req.Headers.TryAddWithoutValidation("Authorization", "Basic " + token);
        }

        if (start.HasValue)
            req.Headers.Range = new RangeHeaderValue(start.Value, end);

        foreach (var (k, v) in DefaultHeadersInLast())
            req.Headers.TryAddWithoutValidation(k, v);

        return req;
    }

    private static HttpResponseInfo ToResponseInfo(HttpResponseMessage resp)
    {
        var reqHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (resp.RequestMessage is { } rq)
        {
            foreach (var h in rq.Headers) reqHeaders[h.Key] = string.Join(", ", h.Value);
        }

        var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in resp.Headers) respHeaders[h.Key] = string.Join(", ", h.Value);
        foreach (var h in resp.Content.Headers) respHeaders[h.Key] = string.Join(", ", h.Value);

        var url = resp.RequestMessage?.RequestUri?.ToString() ?? "";
        return new HttpResponseInfo((int)resp.StatusCode, resp.ReasonPhrase ?? "", url, reqHeaders, respHeaders);
    }
}
