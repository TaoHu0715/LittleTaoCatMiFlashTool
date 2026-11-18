// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Part;

/// <summary>
/// 分段集合基接口（对齐原版 part/Parts.kt），用于持久化断点状态。
/// </summary>
public interface IParts
{
    IParts Clone();
}

/// <summary>HTTP 分段下载的断点集合（对齐原版 RangedParts）。</summary>
public sealed class RangedParts : IParts
{
    public List<RangedPart> List { get; }

    public RangedParts(List<RangedPart> list) => List = list;

    public IParts Clone() => new RangedParts(List.Select(p => p.Clone()).ToList());
}
