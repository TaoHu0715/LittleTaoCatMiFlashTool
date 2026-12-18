namespace RomExtractor.Services;

/// <summary>
/// 把常见异常翻译成用户能看懂的中文短句。
/// 界面只显示结论，原始异常（英文堆栈/消息）留在日志里供排障——
/// 直接把 "The request was canceled due to the configured HttpClient.Timeout..." 抛给用户等于没说。
/// </summary>
public static class ErrorText
{
    public static string Describe(Exception? ex)
    {
        if (ex is null) return "未知错误";
        if (ex is OperationCanceledException) return "操作已取消";

        // 聚合整条 InnerException 链的文本做特征匹配（HttpClient 的真实原因常在 Inner 里）
        var all = new System.Text.StringBuilder();
        for (var e = (Exception?)ex; e is not null; e = e.InnerException)
            all.AppendLine(e.Message);
        var s = all.ToString();

        if (Contains(s, "timed out", "超时", "The request was canceled due to the configured"))
            return "连接/响应超时（网络不稳定或服务器无响应，可稍后重试）";
        if (Contains(s, "No such host", "getaddrinfo", "No such device or address", "没有这样的主机"))
            return "域名解析失败（检查网络连接或 DNS）";
        if (Contains(s, "actively refused", "Connection refused", "由于目标计算机积极拒绝"))
            return "连接被拒绝（服务未启动或地址/端口不对）";
        if (Contains(s, "network is unreachable", "unreachable", "Network is down"))
            return "网络不可达（检查网络/代理是否在线）";
        if (Contains(s, "404"))
            return "链接失效（HTTP 404）";
        if (Contains(s, "401", "403"))
            return "无权访问（HTTP 401/403，可能需要登录、Referer 或已过期）";
        if (Contains(s, "429"))
            return "请求过于频繁（HTTP 429），请稍后再试";
        if (Contains(s, "5xx", "500 ", "502", "503", "Internal Server Error", "Bad Gateway", "Service Unavailable"))
            return "服务器错误（HTTP 5xx），稍后再试";
        if (Contains(s, "SSL", "TLS", "certificate", "证书"))
            return "证书校验失败（代理/抓包环境可在 ABK 页设置中开启「忽略证书」）";
        if (Contains(s, "proxy", "代理"))
            return "代理连接失败（检查代理客户端是否在运行、端口是否正确）";
        if (Contains(s, "There is not enough space", "disk full", "磁盘空间不足", "No space left"))
            return "磁盘空间不足";
        if (Contains(s, "being used by another process", "正由另一进程使用"))
            return "文件被其他程序占用（关闭占用它的程序后重试）";
        if (Contains(s, "UnauthorizedAccess", "Access to the path", "拒绝访问"))
            return "没有文件/目录访问权限（可能需要管理员权限）";

        if (ex is HttpRequestException) return $"网络请求失败：{FirstLine(ex.Message)}";
        if (ex is IOException) return $"文件读写失败：{FirstLine(ex.Message)}";
        if (ex is System.Net.Sockets.SocketException) return $"网络连接失败：{FirstLine(ex.Message)}";
        return FirstLine(ex.Message);
    }

    private static bool Contains(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static string FirstLine(string msg)
    {
        var line = (msg ?? "").Split('\n')[0].Trim();
        if (line.Length == 0) return "未提供错误详情";
        return line.Length > 120 ? line[..120] + "…" : line;
    }
}
