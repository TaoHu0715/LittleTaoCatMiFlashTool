using System.Net.Http;
using System.Net.Sockets;
using RomExtractor.AbDownload.Exceptions;

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 异常分类工具（忠实移植自原版 utils/ExceptionUtils.kt）。
/// </summary>
public static class ExceptionUtils
{
    public static bool IsNormalCancellation(Exception e) =>
        e is OperationCanceledException;

    public static bool IsIOInterrupted(Exception e) =>
        e is TaskCanceledException;

    public static bool IsNetworkError(Exception e) =>
        e is SocketException
        || e is HttpRequestException
        || e is TimeoutException
        || e.InnerException is SocketException;

    public static bool IsResponseError(Exception e) =>
        e is UnSuccessfulResponseException;

    /// <summary>对齐原版 throwIfCancelled：若为正常取消则重新抛出。</summary>
    public static void ThrowIfCancelled(Exception e)
    {
        if (IsNormalCancellation(e)) throw e;
    }
}
