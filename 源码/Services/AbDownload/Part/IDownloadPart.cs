// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Part;

/// <summary>
/// 分段的通用接口（忠实移植自原版 part/DownloadPart.kt）。
/// </summary>
public interface IDownloadPart
{
    /// <summary>下一个待写字节位置。</summary>
    long Current { get; set; }

    /// <summary>当前状态。</summary>
    PartDownloadStatus Status { get; }

    /// <summary>状态变化事件（对应原版 statusFlow）。</summary>
    event Action<PartDownloadStatus>? StatusChanged;

    /// <summary>设置状态（内部用，对应原版 statusFlow.value = x）。</summary>
    void SetStatus(PartDownloadStatus status);

    bool IsCompleted { get; }

    /// <summary>进度百分比（0-100），未知返回 null。</summary>
    int? Percent { get; }

    long HowMuchProceed();

    void ResetCurrent();

    /// <summary>分段 ID（可排序），对齐原版 getID()。</summary>
    long GetID();
}
