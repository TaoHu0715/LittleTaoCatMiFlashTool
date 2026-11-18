// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using System.Net.Http;
using System.Net.Sockets;
using RomExtractor.AbDownload.Exceptions;

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 异常分类工具（忠实移植自原版 utils/ExceptionUtils.kt）。
/// </summary>
public static class ExceptionUtils
{
    /// <summary>HttpClient 超时抛的 TaskCanceledException（内部是 TimeoutException）不是用户取消，
    /// 不能当"已暂停"处理 —— 会被静默当成正常停止、永远显示暂停却没人在暂停。</summary>
    public static bool IsTimeout(Exception e) =>
        e is TimeoutException
        || (e is TaskCanceledException tce && tce.InnerException is TimeoutException)
        || e.InnerException is TimeoutException;

    public static bool IsNormalCancellation(Exception e) =>
        e is OperationCanceledException && !IsTimeout(e);

    public static bool IsIOInterrupted(Exception e) =>
        e is TaskCanceledException;

    public static bool IsNetworkError(Exception e) =>
        e is SocketException
        || e is HttpRequestException
        || e is TimeoutException
        || e.InnerException is SocketException
        || IsTimeout(e);

    public static bool IsResponseError(Exception e) =>
        e is UnSuccessfulResponseException;

    /// <summary>对齐原版 throwIfCancelled：若为正常取消则重新抛出。</summary>
    public static void ThrowIfCancelled(Exception e)
    {
        if (IsNormalCancellation(e)) throw e;
    }
}
