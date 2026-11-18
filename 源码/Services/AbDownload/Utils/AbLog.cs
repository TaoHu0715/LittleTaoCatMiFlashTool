// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

namespace RomExtractor.AbDownload.Utils;

/// <summary>
/// 下载引擎日志钩子。UI 层把 Sink 注入到 EncryptedLogger，
/// 这样引擎的暂停/继续/分段/异常等过程都会写入 session 日志，便于排查。
/// </summary>
public static class AbLog
{
    /// <summary>(level, step, detail)</summary>
    public static Action<string, string, string>? Sink;

    public static void I(string step, string detail = "") => Sink?.Invoke("INFO", step, detail);
    public static void W(string step, string detail = "") => Sink?.Invoke("WARN", step, detail);
    public static void E(string step, string detail = "") => Sink?.Invoke("ERROR", step, detail);
}
