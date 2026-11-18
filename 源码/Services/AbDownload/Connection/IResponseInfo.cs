// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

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
