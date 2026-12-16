using System.Diagnostics;
using System.Text;

namespace RomExtractor.Services.Edl;

public readonly record struct EdlProcessResult(string Output, int ExitCode);

public static class EdlProcessRunner
{
    public static async Task<EdlProcessResult> RunAsync(ProcessStartInfo startInfo, TimeSpan timeout,
        CancellationToken cancellationToken, Action<string>? onLine = null, Action? poll = null)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start()) throw new IOException($"无法启动工具进程：{startInfo.FileName}");

        var output = new StringBuilder();
        var outputLock = new object();
        using var readerStop = new CancellationTokenSource();
        async Task PumpAsync(StreamReader reader)
        {
            // Keep draining until process exit, even after cancellation requests.
            while (await reader.ReadLineAsync(readerStop.Token).ConfigureAwait(false) is { } line)
            {
                lock (outputLock) output.AppendLine(line);
                try { onLine?.Invoke(line); } catch { }
            }
        }

        var stdout = PumpAsync(process.StandardOutput);
        var stderr = PumpAsync(process.StandardError);
        using var pollStop = new CancellationTokenSource();
        async Task PollAsync()
        {
            while (!pollStop.IsCancellationRequested)
            {
                try { poll?.Invoke(); } catch { }
                try { await Task.Delay(250, pollStop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        var polling = poll is null ? Task.CompletedTask : PollAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await StopAsync(process).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"[EDL] 工具超时（{timeout.TotalSeconds:0} 秒），进程已终止");
            }
        }
        finally
        {
            try
            {
                if (!process.HasExited) await StopAsync(process).ConfigureAwait(false);
            }
            finally
            {
                pollStop.Cancel();
                await polling.ConfigureAwait(false);
                readerStop.CancelAfter(TimeSpan.FromSeconds(6));
                try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
                catch (OperationCanceledException) when (readerStop.IsCancellationRequested)
                {
                    throw new IOException("工具进程输出未能完整排空，未确认操作成功。");
                }
            }
        }
        try { poll?.Invoke(); } catch { }
        lock (outputLock) return new EdlProcessResult(output.ToString().Trim(), process.ExitCode);
    }

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10))
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new IOException("工具进程未能退出，串口释放尚未确认。", ex);
        }
    }
}
