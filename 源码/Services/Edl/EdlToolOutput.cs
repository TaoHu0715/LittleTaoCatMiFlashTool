using System.Text.RegularExpressions;

namespace RomExtractor.Services.Edl;

internal static class EdlToolOutput
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Finished = new(
        @"^[ \t]*(?:\d{1,2}:\d{2}:\d{2}:[ \t]*)?(?:INFO:[ \t]*)?(?:\{All Finished Successfully\}|All Finished Successfully)[ \t]*\r?$",
        Options | RegexOptions.Multiline);

    private static readonly Regex Failure = new(
        """\bvalue\s*=\s*(?:"NAK"|'NAK')|\berror\s*(?::|=\s*["'])|\bwrite\s+failed\b|\bfunction\s+failed\b|\btimed\s+out\b|工具超时|工具退出码=|工具输出未读取完整""",
        Options);

    internal static bool HasCompletionMarker(string output) => Finished.IsMatch(output);

    internal static string? FindFailureLine(string output)
    {
        var match = Failure.Match(output);
        if (!match.Success) return null;

        var start = output.LastIndexOf('\n', match.Index) + 1;
        var end = output.IndexOf('\n', match.Index);
        if (end < 0) end = output.Length;
        var line = output.AsSpan(start, end - start).Trim();
        return line[..Math.Min(line.Length, 200)].ToString();
    }

    // An exit code of zero (or 100% progress) alone does not confirm the transfer finished.
    internal static void RequireWriteCompletion(string what, string output, int exitCode = 0)
    {
        var detail = FindFailureLine(output);
        if (detail is null && exitCode != 0) detail = $"工具退出码 {exitCode}";
        if (detail is null && !HasCompletionMarker(output)) detail = "刷写工具未给出完整的成功回执";
        if (detail is not null)
            throw new IOException($"{what} 未确认完成：{detail}。已停止后续写入。");
    }
}
