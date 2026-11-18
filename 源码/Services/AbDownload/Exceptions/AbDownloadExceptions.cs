// ------------------------------------------------------------------
// Ported from AB Download Manager (https://github.com/amir1376/ab-download-manager)
// Copyright (c) amir1376. Licensed under the Apache License, Version 2.0.
// Modified: ported from Kotlin to C# and adapted for RomExtractor.
// See THIRD-PARTY-NOTICES.md and Services/AbDownload/NOTICE.md.
// ------------------------------------------------------------------

using System.IO;
using RomExtractor.AbDownload.Part;

namespace RomExtractor.AbDownload.Exceptions;

/// <summary>响应状态码非成功（对齐原版 UnSuccessfulResponseException）。</summary>
public sealed class UnSuccessfulResponseException : IOException
{
    public int Code { get; }
    public string Msg { get; }
    public UnSuccessfulResponseException(int code, string msg) : base($"{code} | {msg}")
    {
        Code = code;
        Msg = msg;
    }
}

/// <summary>下载校验异常基类（对齐原版 DownloadValidationException）。</summary>
public abstract class DownloadValidationException : Exception
{
    protected DownloadValidationException(string msg, Exception? cause = null) : base(msg, cause) { }
    public abstract bool IsCritical();
}

/// <summary>
/// 服务端文件发生变化（对齐原版 FileChangedException，关键错误，必须立即停止）。
/// </summary>
public class FileChangedException : DownloadValidationException
{
    protected FileChangedException(string msg) : base(msg) { }
    public override bool IsCritical() => true;

    public sealed class LengthChangedException : FileChangedException
    {
        public long LastContentLength { get; }
        public long NewContentLength { get; }
        public LengthChangedException(long lastContentLength, long newContentLength)
            : base($"File size changed since last download! last time was {lastContentLength} now it's {newContentLength}")
        {
            LastContentLength = lastContentLength;
            NewContentLength = newContentLength;
        }
    }

    public sealed class ETagChangedException : FileChangedException
    {
        public string OldETag { get; }
        public string NewETag { get; }
        public ETagChangedException(string oldETag, string newETag)
            : base($"File content changed since last download! last time was {oldETag} now it's {newETag}")
        {
            OldETag = oldETag;
            NewETag = newETag;
        }
    }

    public sealed class GotAWebPage : FileChangedException
    {
        public GotAWebPage() : base("link is a webpage") { }
    }
}

/// <summary>
/// 服务器续传支持发生变化（对齐原版 ServerResumeSupportChangeException，非关键）。
/// </summary>
public sealed class ServerResumeSupportChangeException : DownloadValidationException
{
    public ServerResumeSupportChangeException()
        : base("Server resume support changed, please restart the download manually") { }
    public override bool IsCritical() => false;
}

/// <summary>所有分段重试次数用尽（对齐原版 TooManyErrorException）。</summary>
public sealed class TooManyErrorException : Exception
{
    public Exception Cause { get; }
    public TooManyErrorException(Exception cause)
        : base("Download is stopped because all parts exceeds max retries", cause)
    {
        Cause = cause;
    }

    public Exception FindActualDownloadErrorCause() =>
        Cause is PartTooManyErrorException p ? p.Cause : Cause;
}

/// <summary>单个分段错误过多（对齐原版 PartTooManyErrorException）。</summary>
public sealed class PartTooManyErrorException : Exception
{
    public IDownloadPart Part { get; }
    public Exception Cause { get; }
    public PartTooManyErrorException(IDownloadPart part, Exception cause)
        : base($"this part {part} have too many errors", cause)
    {
        Part = part;
        Cause = cause;
    }
}

/// <summary>磁盘空间不足（对齐原版 NoSpaceInStorageException，关键错误）。</summary>
public sealed class NoSpaceInStorageException : DownloadValidationException
{
    public long Available { get; }
    public long Required { get; }
    public NoSpaceInStorageException(long available, long required)
        : base($"No space available required={required} , available={available}")
    {
        Available = available;
        Required = required;
    }
    public override bool IsCritical() => true;
}

/// <summary>准备输出文件失败（对齐原版 PrepareDestinationFailedException，关键错误）。</summary>
public sealed class PrepareDestinationFailedException : DownloadValidationException
{
    public PrepareDestinationFailedException(Exception e)
        : base($"Problem in preparing output: {e.Message}", e) { }
    public override bool IsCritical() => true;
}

/// <summary>
/// 服务器返回的分段长度与请求不符（对齐原版 ServerPartIsNotTheSameAsWeExpectException，非关键）。
/// </summary>
public sealed class ServerPartIsNotTheSameAsWeExpectException : DownloadValidationException
{
    public ServerPartIsNotTheSameAsWeExpectException(long start, long? end, long? expectedLength, long? actualLength)
        : base($"Response Length not match.expecting '{expectedLength}',but we got '{actualLength}',requested range is {start}-{end}") { }
    public override bool IsCritical() => false;
}
