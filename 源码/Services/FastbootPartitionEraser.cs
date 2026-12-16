using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>Erase one explicit fastboot partition; never expands slots, retries, or chooses a default device.</summary>
internal static class FastbootPartitionEraser
{
    internal sealed record Result(bool Success, int ExitCode);
    private static readonly Regex PartitionName = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.Compiled);
    private static readonly Regex Okay = new(@"(?:^|\s)OKAY(?:\s|\[|$)", RegexOptions.Compiled);

    public static string[] ValidateTargets(string serial, IEnumerable<string> partitions)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial.StartsWith('-') ||
            serial.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '*' or '?' or '"'))
            throw new ArgumentException("请明确选择一个有效的设备序列号。", nameof(serial));
        ArgumentNullException.ThrowIfNull(partitions);
        var names = partitions.ToArray();
        if (names.Length == 0) throw new ArgumentException("请先勾选需要擦除的分区。", nameof(partitions));
        if (names.Any(n => n is null || !PartitionName.IsMatch(n)))
            throw new ArgumentException("分区名称无效，已停止擦除。请重新读取分区列表。", nameof(partitions));
        return names.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static async Task<Result> EraseAsync(string executable, string serial, string partition,
        Action<string> log, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        ValidateTargets(serial, new[] { partition });
        ArgumentNullException.ThrowIfNull(log);
        cancellationToken.ThrowIfCancellationRequested();
        var limit = timeout ?? TimeSpan.FromMinutes(5);
        if (limit <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(limit);
        // ArgumentList keeps a serial or partition in one argument without any cmd/shell interpretation.
        var start = ProcessRunner.CreateStartInfo(executable, new[] { "-s", serial, "erase", partition }, encoding: Encoding.UTF8);
        ProcessRunner.ConfigurePlatformToolsEnvironment(start);
        var sawOkay = 0;
        var sawFailure = 0;
        void Receive(string line)
        {
            if (Okay.IsMatch(line)) Interlocked.Exchange(ref sawOkay, 1);
            if (FastbootProgress.IsFailureLine(line)) Interlocked.Exchange(ref sawFailure, 1);
            log(line);
        }
        int exitCode;
        try
        {
            exitCode = await ProcessRunner.RunAsync(start, Receive, Receive, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && stop.IsCancellationRequested)
        {
            throw new TimeoutException($"擦除 {partition} 超时（{limit.TotalSeconds:0} 秒），设备端状态未确认，请检查后再操作。");
        }
        return new Result(exitCode == 0 && sawOkay != 0 && sawFailure == 0, exitCode);
    }
}
