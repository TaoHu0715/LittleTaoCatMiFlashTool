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
