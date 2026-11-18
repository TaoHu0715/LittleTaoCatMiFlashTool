// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using System.Text.RegularExpressions;
using RomExtractor.AbDownload.Exceptions;
using RomExtractor.AbDownload.Utils;

namespace RomExtractor.AbDownload.Connection;

/// <summary>Content-Range 解析结果（对齐原版 ContentRangeValue）。</summary>
public sealed class ContentRangeValue
{
    public long? RangeStart { get; }
    public long? RangeEnd { get; }
    public long? FullSize { get; }

    public ContentRangeValue(long? rangeStart, long? rangeEnd, long? fullSize)
    {
        RangeStart = rangeStart;
        RangeEnd = rangeEnd;
        FullSize = fullSize;
    }
}

/// <summary>
/// HTTP 响应信息（忠实移植自原版 connection/response/HttpResponseInfo.kt）。
/// </summary>
public sealed class HttpResponseInfo : IResponseInfo
{
    public int StatusCode { get; }
    public string Message { get; }
    public string RequestUrl { get; }
    public IReadOnlyDictionary<string, string> RequestHeaders { get; }
    public IReadOnlyDictionary<string, string> ResponseHeaders { get; }

    public HttpResponseInfo(int statusCode, string message, string requestUrl,
        IReadOnlyDictionary<string, string>? requestHeaders = null,
        IReadOnlyDictionary<string, string>? responseHeaders = null)
    {
        StatusCode = statusCode;
        Message = message;
        RequestUrl = requestUrl;
        RequestHeaders = requestHeaders ?? new Dictionary<string, string>();
        ResponseHeaders = responseHeaders ?? new Dictionary<string, string>();
    }

    public bool IsSuccessFul => StatusCode is >= 200 and <= 299;

    public long? ContentLength
    {
        get
        {
            if (ResponseHeaders.TryGetValue("content-length", out var v)
                && long.TryParse(v, out var l) && l >= 0) return l;
            return null;
        }
    }

    public ContentRangeValue? ContentRange => GetContentRange();

    /// <summary>整个文件的完整长度（即使这是部分内容）。</summary>
    public long? TotalLength
    {
        get
        {
            var responseLength = ContentLength;
            if (responseLength is null) return null;
            if (IsPartial) return ContentRange?.FullSize ?? responseLength;
            return responseLength;
        }
    }

    public bool RequiresAuth => StatusCode == 401;

    public bool RequireBasicAuth =>
        RequiresAuth && (ResponseHeaders.TryGetValue("www-authenticate", out var v)
                         && v.Contains("basic", StringComparison.OrdinalIgnoreCase));

    public bool IsPartial => StatusCode == 206;

    public bool ResumeSupport => IsPartial && ContentLength != null && ContentRange?.FullSize != null;

    public bool IsWebPage =>
        (ResponseHeaders.TryGetValue("content-type", out var ct) ? ct : "")
        .Contains("text/html", StringComparison.OrdinalIgnoreCase);

    public string? FileName
    {
        get
        {
            string? name = null;
            if (ResponseHeaders.TryGetValue("content-disposition", out var cd))
                name = ExtractFileNameFromContentDisposition(cd);
            name ??= ExtractNameFromLink(RequestUrl);
            name ??= "";
            if (IsWebPage) name = FileNameUtil.ReplaceExtension(name, "html", true);
            return name.Length == 0 ? null : name;
        }
    }

    public string? LastModified => ResponseHeaders.TryGetValue("last-modified", out var v) ? v : null;
    public string? Etag => ResponseHeaders.TryGetValue("etag", out var v) ? v : null;

    public Exception? UnsuccessFullException =>
        IsSuccessFul ? null : new UnSuccessfulResponseException(StatusCode, Message);

    /// <summary>解析 Content-Range 头（对齐原版 getContentRange）。</summary>
    public ContentRangeValue? GetContentRange()
    {
        if (!ResponseHeaders.TryGetValue("content-range", out var value)) return null;
        var actual = value.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase)
            ? value["bytes ".Length..]
            : value;
        if (string.IsNullOrWhiteSpace(actual)) return null;

        var parts = actual.Split('/');
        if (parts.Length < 2) return null;

        long? rangeStart = null, rangeEnd = null;
        if (parts[0] != "*")
        {
            var r = parts[0].Split('-');
            if (r.Length < 2 || !long.TryParse(r[0], out var s) || !long.TryParse(r[1], out var e))
                return null;
            rangeStart = s;
            rangeEnd = e;
        }

        long? size = null;
        if (parts[1] != "*")
        {
            if (!long.TryParse(parts[1], out var sz)) return null;
            size = sz;
        }

        return new ContentRangeValue(rangeStart, rangeEnd, size);
    }

    private static readonly Regex AsciiFileNameRegex = new(
        """filename=(["']?)(?<fileName>.*?[^\\])\1(?:; ?|$)""", RegexOptions.IgnoreCase);

    private static readonly Regex Utf8FileNameRegex = new(
        """filename\*=UTF-8''(?<fileName>[^;\s]+)(?:; ?|$)""", RegexOptions.IgnoreCase);

    /// <summary>解析 Content-Disposition 文件名（对齐原版 fileNameExtractor）。</summary>
    public static string? ExtractFileNameFromContentDisposition(string contentDispositionValue)
    {
        var utf8 = Utf8FileNameRegex.Match(contentDispositionValue);
        if (utf8.Success)
        {
            var decoded = TryDecode(utf8.Groups["fileName"].Value);
            if (decoded is not null) return decoded;
        }

        var ascii = AsciiFileNameRegex.Match(contentDispositionValue);
        if (ascii.Success)
        {
            var name = ascii.Groups["fileName"].Value;
            return TryDecode(name) ?? name;
        }
        return null;
    }

    private static string? TryDecode(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch { return null; }
    }

    /// <summary>从链接提取文件名（对齐原版 HttpUrlUtils.extractNameFromLink）。</summary>
    public static string? ExtractNameFromLink(string url)
    {
        try
        {
            var name = Path.GetFileName(new Uri(url).AbsolutePath);
            if (!string.IsNullOrWhiteSpace(name) && name.Contains('%'))
                name = Uri.UnescapeDataString(name);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch { return null; }
    }
}

public static class HttpResponseInfoExtensions
{
    /// <summary>成功则原样返回，否则抛出（对齐原版 expectSuccess）。</summary>
    public static HttpResponseInfo ExpectSuccess(this HttpResponseInfo info)
    {
        if (info.UnsuccessFullException is { } e) throw e;
        return info;
    }
}
