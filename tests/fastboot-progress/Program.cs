using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RomExtractor.Services;

if (args.Length >= 2 && args[0] == "--child")
{
    Console.OutputEncoding = Encoding.UTF8;
    switch (args[1])
    {
        case "contract":
            Console.WriteLine(JsonSerializer.Serialize(new { Directory = Environment.CurrentDirectory, Arguments = args[2..],
                Value = Environment.GetEnvironmentVariable("TAOCAT_CONSOLE_TEST"), Term = Environment.GetEnvironmentVariable("TERM"),
                Redirected = Console.IsOutputRedirected || Console.IsErrorRedirected }));
            return 7;
        case "flood":
            for (var i = 0; i < 2048; i++) Console.Error.WriteLine($"error-{i:D4}");
            for (var i = 0; i < 2048; i++) Console.WriteLine($"output-{i:D4}");
            Console.Write("final-中文");
            return 0;
        case "wait": case "consumer-failure":
            Console.WriteLine($"PID={Environment.ProcessId}");
            if (args[1] == "consumer-failure") Console.WriteLine("THROW");
            await Task.Delay(TimeSpan.FromMinutes(1));
            return 0;
        case "touch": File.WriteAllText(args[2], "started"); return 0;
    }
    return 2;
}
var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + label);
    checks++; Console.WriteLine("PASS: " + label);
}
const long MiB = 1024 * 1024;
string Raw(int pct, string sent, string speed = "16.0 MiB/s") => $"Sending 'boot' (32768 KB) [###>---] {pct}% {sent} MiB/32.0 MiB {speed}";
string Sparse(int i, int pct, string sent) => $"Sending sparse 'super' {i}/3 (8192 KB) [###>---] {pct}% {sent} MiB/8.0 MiB 16.0 MiB/s ETA 0:00";
var raw = new FastbootProgress();
raw.SetKnownTotal(32 * MiB); raw.BeginFile("boot", 32 * MiB);
raw.OnLine(Raw(3, "1.0", ""));
Check(raw.Current.PartPercent == 3 && raw.Current.PartSentBytes == MiB, "initial frame works without speed");
raw.OnLine(Raw(50, "16.0"));
Check(raw.Current.PartPercent == 50 && raw.Current.Percent == 50 && raw.Current.PartSentBytes == 16 * MiB, "real percent and bytes drive local and global progress");
Check(raw.Current.RateBps == 16 * MiB && !raw.Current.IsEstimated && raw.Current.SentBytes == 0, "speed is real; pending bytes are not acknowledged");
for (var i = 0; i < 5; i++) raw.OnLine(Raw(50, "16.0"));
Check(raw.Current.PartSentBytes == 16 * MiB && raw.Current.PartTotalBytes == 32 * MiB, "redraws never double-count segments");
raw.OnLine(Raw(100, "32.0"));
Check(raw.Current.PartPercent == 100 && !raw.Current.Finished && raw.Current.Percent < 100, "100 percent transfer does not mean success");
for (var i = 0; i < 2; i++) raw.OnLine("Sending 'boot' (32768 KB)                OKAY [  2.134s]");
Check(raw.Current.SentBytes == 32 * MiB && raw.Current.PartPercent == 100, "same-line and duplicate OKAY account once");
raw.OnLine("Writing 'boot'                           OKAY [  0.200s]");
raw.OnLine("Finished. Total time: 2.340s");
Check(raw.Current.Phase == "已写入 boot" && !raw.Current.Finished, "write OKAY finishes partition; Finished does not finish BAT");
raw.End(true);
Check(raw.Current.Finished && !raw.Current.Failed && raw.Current.Percent == 100, "successful exit finalizes progress");
var sparse = new FastbootProgress(); sparse.SetKnownTotal(24 * MiB);
for (var i = 1; i <= 3; i++)
{
    sparse.OnLine(Sparse(i, 0, "0.0"));
    Check(sparse.Current.PartPercent == 0 && sparse.Current.PartSentBytes == (i - 1) * 8 * MiB, $"chunk {i} resets bar and retains cumulative bytes");
    sparse.OnLine(Sparse(i, 50, "4.0"));
    Check(sparse.Current.PartSentBytes == ((i - 1) * 8 + 4) * MiB, $"chunk {i} adds actual bytes once");
    sparse.OnLine(Sparse(i, 100, "8.0"));
    sparse.OnLine($"Sending sparse 'super' {i}/3 (8192 KB) OKAY [ 0.534s]");
    sparse.OnLine("Writing 'super' OKAY [ 0.200s]");
    Check(sparse.Current.SentBytes == i * 8 * MiB, $"chunk {i} acknowledged once");
}
Check(sparse.Current.PartTotalBytes == 24 * MiB && sparse.Current.PartSentBytes == 24 * MiB, "final sparse totals are exact");
sparse.BeginFile("vendor_boot", 4 * MiB);
sparse.OnLine("Sending 'vendor_boot' (4096 KB) [>---] 0% 0 B/4.0 MiB");
Check(sparse.Current.PartPercent == 0 && sparse.Current.PartSentBytes == 0, "new partition clears old percentage and supports B units");
var rounded = new FastbootProgress();
rounded.OnLine("Sending sparse 'super' 1/2 (8188 KB) [####] 100% 8.0 MiB/8.0 MiB 20.0 MiB/s");
Check(rounded.Current.PartSentBytes == 8188 * 1024L, "rounded MiB is clamped to announced bytes");
rounded.OnLine("Sending sparse 'super' 1/2 (8188 KB) OKAY [ 0.534s]");
rounded.OnLine("Writing 'super' OKAY [ 0.200s]");
rounded.OnLine("Sending sparse 'super' 2/2 (16 KB) OKAY [ 0.002s]");
Check(rounded.Current.SentBytes == 8204 * 1024L && rounded.Current.PartTotalBytes == 8204 * 1024L, "small final chunk without bar is counted");
var legacy = new FastbootProgress(); legacy.SetKnownTotal(96 * MiB);
legacy.OnLine("Sending 'boot_a' (98304 KB)...");
legacy.OnLine("boot_a: 3.5 MB/96.0 MB (3.6%) [raw] 34.65 MB/s");
Check(legacy.Current.PartPercent == 3.6 && legacy.Current.PartSentBytes == (long)(3.5 * MiB), "old patched progress still works");
legacy.OnLine("OKAY [ 2.000s]"); legacy.OnLine("Writing 'boot_a'..."); legacy.OnLine("OKAY [ 0.200s]");
Check(legacy.Current.PartPercent == 100 && legacy.Current.SentBytes == 96 * MiB, "stock separate phase lines still work");
legacy.OnLine("Erasing 'userdata' OKAY [ 0.100s]");
Check(legacy.Current.PartPercent == -1, "erase does not inherit a transfer percentage");
foreach (var kind in new[] { "send-failure", "write-failure", "cancel" })
{
    var p = new FastbootProgress(); p.OnLine(Raw(50, "16.0"));
    if (kind == "send-failure") p.OnLine("Sending 'boot' (32768 KB) FAILED (remote: 'test')");
    if (kind == "write-failure") { p.OnLine(Raw(100, "32.0")); p.OnLine("Sending 'boot' (32768 KB) OKAY [ 2.000s]"); p.OnLine("Writing 'boot' FAILED (remote: 'test')"); }
    p.End(kind == "send-failure");
    Check(p.Current.Failed && !p.Current.Finished, kind + " cannot become success");
    if (kind != "write-failure") Check(p.Current.PartPercent == 50 && p.Current.PartSentBytes == 16 * MiB && p.Current.SentBytes == 0, kind + " retains true pending bytes");
}
var bad = new FastbootProgress();
foreach (var line in new[] { "echo text", "Sending 'boot' (999999999999999999999999999999 KB)", "Sending sparse 'super' 0/0 (1 KB)", "Sending sparse 'super' 99/1 (1 KB)", "boot: ... MB/1.0 MB (0%) [raw] 1.0 MB/s" }) bad.OnLine(line);
Check(bad.Current.Partition is null && bad.Current.PartPercent < 0, "malformed/overflowing lines are ignored safely");
Check(FastbootProgress.IsFailureLine("\u001b[31mWriting 'boot' FAILED (remote: 'no')\u001b[0m"), "colored same-line failure is detected");
const string vt = "\u001b[?9001h\u001b[2J\u001b[H\u001b]0;fastboot\aSending 'boot' (32768 KB) [#>---] 3% 1.0 MiB/32.0 MiB\u001b[K" +
    "\u001b[HSending 'boot' (32768 KB) [###>-] 50% 16.0 MiB/32.0 MiB 16.0 MiB/s\u001b[K" +
    "\rSending 'boot' (32768 KB) OKAY [ 2.000s]\u001b[K\r\nWriting 'boot'\u001b[27X\u001b[27COKAY [ 0.200s]\r\nfinal-中文";
for (var size = 1; size <= 17; size += 4)
{
    var lines = new List<string>(); var decoder = new ProcessRunner.ConsoleOutputDecoder(lines.Add);
    for (var i = 0; i < vt.Length; i += size) decoder.Feed(vt.AsSpan(i, Math.Min(size, vt.Length - i)));
    decoder.Flush();
    Check(lines.Any(l => l.Contains("50% 16.0")) && lines[^1] == "final-中文" && lines.All(l => !l.Contains('\u001b') && !l.Contains("0;fastboot")), $"terminal sequences survive {size}-character splits");
    var p = new FastbootProgress(); foreach (var line in lines) p.OnLine(line);
    Check(p.Current.SentBytes == 32 * MiB && p.Current.Phase == "已写入 boot", $"redraw phase/results parse with buffer size {size}");
}
var deltaLines = new List<string>(); var delta = new ProcessRunner.ConsoleOutputDecoder(deltaLines.Add);
delta.Feed("value=10%\u001b[K\u001b[7G50%\u001b[K\r\n");
Check(deltaLines.SequenceEqual(new[] { "value=10%", "value=50%" }), "partial cursor redraw retains unchanged prefix");
if (!OperatingSystem.IsWindows()) { Console.WriteLine($"ALL {checks} CHECKS PASSED; Windows console checks skipped."); return 0; }
var scratchRoot = Path.Combine(Path.GetTempPath(), "fastboot_progress_" + Guid.NewGuid().ToString("N"));
var scratch = Path.Combine(scratchRoot, "工具 (offline) & space"); Directory.CreateDirectory(scratch);
ProcessStartInfo Self(params string[] childArgs) => ProcessRunner.CreateStartInfo(Environment.ProcessPath!, new[] { "--child" }.Concat(childArgs).ToArray(), scratch, Encoding.UTF8);
bool Exited(int id) { if (id <= 0) return false; try { using var p = Process.GetProcessById(id); return p.HasExited; } catch (ArgumentException) { return true; } }
var fakeDir = Path.Combine(AppContext.BaseDirectory, "tools", "platform-tools"); var created = false;
try
{
    var expected = new[] { "with spaces", "a\"quote", "C:\\trailing\\", "Unicode-中文", "" };
    var info = Self(new[] { "contract" }.Concat(expected).ToArray());
    info.Environment["TERM"] = "dumb"; info.Environment["TAOCAT_CONSOLE_TEST"] = "custom-中文";
    var output = new List<string>();
    using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        Check(await ProcessRunner.RunWithConsoleAsync(info, output.Add, stop.Token) == 7, "console preserves nonzero exit code");
    using (var json = JsonDocument.Parse(output.Single(l => l.StartsWith('{'))))
    {
        var root = json.RootElement;
        Check(root.GetProperty("Directory").GetString() == scratch && root.GetProperty("Value").GetString() == "custom-中文", "console preserves working directory/environment with Unicode and shell metacharacters");
        Check(root.GetProperty("Arguments").EnumerateArray().Select(x => x.GetString()).SequenceEqual(expected), "console preserves quoting, empty arguments and Unicode");
        Check(!root.GetProperty("Redirected").GetBoolean() && root.GetProperty("Term").GetString() == "xterm-256color", "real console handles and terminal environment enable progress");
    }
    output.Clear();
    using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        Check(await ProcessRunner.RunWithConsoleAsync(Self("flood"), output.Add, stop.Token) == 0, "console drains both flooded streams without deadlock");
    Check(output.Count(l => l.StartsWith("error-")) == 2048 && output.Count(l => l.StartsWith("output-")) == 2048 && output[^1] == "final-中文", "console flood and unterminated output are complete");
    foreach (var mode in new[] { "wait", "consumer-failure" })
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously); var id = 0;
        var failure = new InvalidOperationException("test consumer failure");
        var run = ProcessRunner.RunWithConsoleAsync(Self(mode), line => { if (line.StartsWith("PID=")) { id = int.Parse(line[4..]); started.TrySetResult(id); } if (line == "THROW") throw failure; }, stop.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10)); if (mode == "wait") stop.Cancel();
            try { await run.WaitAsync(TimeSpan.FromSeconds(10)); throw new Exception("Expected failure/cancel."); }
            catch (OperationCanceledException) when (mode == "wait") { Check(true, "console cancellation propagates"); }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { Check(true, "consumer exception is preserved"); }
            Check(Exited(id), mode + " leaves no running child");
        }
        finally { stop.Cancel(); try { await run; } catch { } }
    }
    using (var stop = new CancellationTokenSource())
    {
        stop.Cancel(); var marker = Path.Combine(scratch, "must-not-start");
        try { await ProcessRunner.RunWithConsoleAsync(Self("touch", marker), _ => { }, stop.Token); throw new Exception("Pre-cancel ignored."); }
        catch (OperationCanceledException) { Check(!File.Exists(marker), "pre-canceled console never starts a child"); }
    }
    try { await ProcessRunner.RunWithConsoleAsync(ProcessRunner.CreateStartInfo(Path.Combine(scratch, "missing.exe"), Array.Empty<string>()), _ => { }); throw new Exception("Missing executable accepted."); }
    catch (System.ComponentModel.Win32Exception) { Check(true, "console startup failure is reported without retry"); }
    if (Directory.Exists(fakeDir)) throw new Exception("Refusing to overwrite existing tools.");
    Directory.CreateDirectory(fakeDir); created = true;
    // Existence gate only. BAT fixtures contain echo/pause/exit; no tool is executed.
    File.WriteAllBytes(Path.Combine(fakeDir, "fastboot.exe"), Array.Empty<byte>());
    var script = Path.Combine(scratch, "flash_offline.bat");
    foreach (var fail in new[] { false, true })
    {
        File.WriteAllText(script, "@echo off\r\necho Sending 'boot' (32768 KB) [###] 50%% 16.0 MiB/32.0 MiB 16.0 MiB/s\r\n" +
            (fail ? "echo Writing 'boot' FAILED (remote: 'test only')\r\n" : "echo Sending 'boot' (32768 KB) OKAY [ 2.000s]\r\necho Writing 'boot' OKAY [ 0.200s]\r\n") + "pause\r\nexit /b 0\r\n", Encoding.ASCII);
        var p = new FastbootProgress(); using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ok = await FastbootFlasher.FlashAsync(scratch, Path.GetFileName(script), _ => { }, stop.Token, p);
        Check(ok == !fail && p.Current.Failed == fail && p.Current.Finished == !fail, fail ? "BAT FAILED survives exit zero" : "BAT path quoting and pause EOF work in console");
    }
    Console.WriteLine($"ALL {checks} CHECKS PASSED. No ADB, fastboot or devices invoked."); return 0;
}
finally { if (created) Directory.Delete(fakeDir, true); Directory.Delete(scratchRoot, true); }
