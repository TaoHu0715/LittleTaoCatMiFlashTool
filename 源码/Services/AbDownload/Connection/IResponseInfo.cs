namespace RomExtractor.AbDownload.Connection;

/// <summary>响应信息接口（忠实移植自原版 connection/IResponseInfo.kt）。</summary>
public interface IResponseInfo
{
    bool IsSuccessFul { get; }
    bool RequiresAuth { get; }
    bool RequireBasicAuth { get; }
    bool ResumeSupport { get; }
    bool IsWebPage { get; }
    Exception? UnsuccessFullException { get; }
}
