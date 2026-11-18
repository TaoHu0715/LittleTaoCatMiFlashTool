// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload;

/// <summary>下载设置（对应原版 downloader core 的 DownloadSettings）。</summary>
public sealed class DownloadSettings
{
    /// <summary>默认线程数（原版 defaultThreadCount）。</summary>
    public int DefaultThreadCount { get; set; } = 8;

    /// <summary>最小分段大小（原版 minPartSize）。</summary>
    public long MinPartSize { get; set; } = 128 * 1024;

    /// <summary>最大重试次数（原版 maxDownloadRetryCount）。</summary>
    public int MaxDownloadRetryCount { get; set; } = 10;

    /// <summary>动态分段创建（原版 dynamicPartCreationMode）。</summary>
    public bool DynamicPartCreationMode { get; set; } = true;

    /// <summary>是否使用服务器 Last-Modified 时间。</summary>
    public bool UseServerLastModifiedTime { get; set; } = true;

    /// <summary>是否给未完成文件加 .abdm.part 后缀。</summary>
    public bool AppendExtensionToIncompleteDownloads { get; set; } = true;

    /// <summary>同时下载任务数（队列）。</summary>
    public int MaxConcurrentDownloads { get; set; } = 3;

    /// <summary>全局限速（字节/秒，0 = 不限速）。</summary>
    public long GlobalSpeedLimit { get; set; } = 0;
}
