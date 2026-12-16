using System.Diagnostics;
using System.Text.Json;
using RomExtractor.Services;

const string ChildVariable = "TAOCAT_PARTITION_ERASE_OFFLINE_CHILD";
if (args.Length == 4 && args[0] == "-s" && args[2] == "erase" && Environment.GetEnvironmentVariable(ChildVariable) == "1")
{
    // A child copy of this test app records its argv; it has no device/tool implementation.
    Console.WriteLine(JsonSerializer.Serialize(new { Arguments = args, Lang = Environment.GetEnvironmentVariable("LANG") }));
    switch (args[3])
    {
        case "test_exit_failure": Console.Error.WriteLine("Erasing 'test' OKAY [ 0.001s]"); return 7;
        case "test_remote_failure": Console.Error.WriteLine("Erasing 'test' FAILED (remote: 'test only')"); return 0;
        case "test_mixed": Console.WriteLine("OKAY [ 0.001s]"); Console.Error.WriteLine("fastboot: error: test only"); return 0;
        case "test_no_ack": Console.WriteLine("Finished. Total time: 0.001s"); return 0;
        case "test_hang": Console.WriteLine($"PID={Environment.ProcessId}"); await Task.Delay(TimeSpan.FromMinutes(1)); return 0;
        default: Console.Error.WriteLine($"Erasing '{args[3]}'    OKAY [ 0.001s]"); return 0;
    }
}

var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + label);
    checks++; Console.WriteLine("PASS: " + label);
}
void Reject(Action action, string label)
{
    try { action(); throw new InvalidOperationException("Invalid target was accepted: " + label); }
    catch (ArgumentException) { Check(true, label); }
}
Check(FastbootPartitionEraser.ValidateTargets("SERIAL", new[] { "boot_a", "boot_b", "boot_a" })
    .SequenceEqual(new[] { "boot_a", "boot_b" }), "exact partition names are copied and duplicate erases are removed");
foreach (var serial in new[] { "", " ", "-s", "*", "SER?AL", "device other", "device\r\n" })
    Reject(() => FastbootPartitionEraser.ValidateTargets(serial, new[] { "boot_a" }), "invalid/ambiguous serial is rejected: " + JsonSerializer.Serialize(serial));
foreach (var partition in new[] { "", "--slot=all", "boot*", "boot_a boot_b", "boot_a&erase", "boot_a\n", "../boot", new string('a', 129) })
    Reject(() => FastbootPartitionEraser.ValidateTargets("SERIAL", new[] { "userdata", partition }), "entire target list validates before any command: " + JsonSerializer.Serialize(partition));
Reject(() => FastbootPartitionEraser.ValidateTargets("SERIAL", Array.Empty<string>()), "empty selection cannot run an erase");

var oldChild = Environment.GetEnvironmentVariable(ChildVariable);
Environment.SetEnvironmentVariable(ChildVariable, "1");
try
{
    const string serial = "offline-serial&literal";
    foreach (var (partition, success, exit) in new[] { ("boot_b", true, 0), ("test_exit_failure", false, 7),
        ("test_remote_failure", false, 0), ("test_mixed", false, 0), ("test_no_ack", false, 0) })
    {
        var output = new List<string>();
        var result = await FastbootPartitionEraser.EraseAsync(Environment.ProcessPath!, serial, partition,
            line => { lock (output) output.Add(line); }, timeout: TimeSpan.FromSeconds(10));
        Check(result.Success == success && result.ExitCode == exit, "erase requires exit zero, OKAY and no error: " + partition);
        using var json = JsonDocument.Parse(output.Single(l => l.StartsWith('{')));
        Check(json.RootElement.GetProperty("Arguments").EnumerateArray().Select(x => x.GetString())
            .SequenceEqual(new[] { "-s", serial, "erase", partition }), "argv keeps the confirmed serial/partition literal with no slot expansion or shell: " + partition);
        Check(json.RootElement.GetProperty("Lang").GetString() == "C", "erase output locale is stable");
    }
    foreach (var cancel in new[] { false, true })
    {
        var pid = 0;
        using var stop = new CancellationTokenSource();
        try
        {
            await FastbootPartitionEraser.EraseAsync(Environment.ProcessPath!, serial, "test_hang", line =>
            {
                if (!line.StartsWith("PID=")) return;
                pid = int.Parse(line[4..]);
                if (cancel) stop.Cancel();
            }, stop.Token, TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("Erase did not stop.");
        }
        catch (TimeoutException) when (!cancel) { Check(true, "erase timeout reports an unconfirmed device state"); }
        catch (OperationCanceledException) when (cancel) { Check(true, "user cancellation is not mislabeled a timeout"); }
        var exited = false;
        try { using var child = Process.GetProcessById(pid); exited = child.HasExited; }
        catch (ArgumentException) { exited = pid > 0; }
        Check(exited, "erase timeout/cancellation cleans up its own child before returning");
    }
    using var alreadyCanceled = new CancellationTokenSource(); alreadyCanceled.Cancel();
    try
    {
        await FastbootPartitionEraser.EraseAsync("must-not-be-started.exe", serial, "boot_a", _ => { }, alreadyCanceled.Token);
        throw new InvalidOperationException("Canceled erase was started.");
    }
    catch (OperationCanceledException) { Check(true, "pre-canceled erase never starts a process"); }
    checks += await UiChecks.RunAsync();
    Console.WriteLine($"ALL {checks} CHECKS PASSED. Only test-app children and managed UI stubs; no ADB/fastboot/device operations.");
    return 0;
}
finally { Environment.SetEnvironmentVariable(ChildVariable, oldChild); }
