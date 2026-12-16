using System.Diagnostics;
using System.Reflection;
using RomExtractor.Services.Edl;

if (args is ["--child", var mode, var lockPath, var readyPath])
{
    using var heldFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    if (mode == "tree")
    {
        var descendantReady = Path.ChangeExtension(readyPath, ".descendant.ready");
        var descendant = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            descendant.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        descendant.ArgumentList.Add("--child");
        descendant.ArgumentList.Add("wait");
        descendant.ArgumentList.Add(Path.ChangeExtension(lockPath, ".descendant.lock"));
        descendant.ArgumentList.Add(descendantReady);
        using var spawned = Process.Start(descendant) ?? throw new IOException("Cannot start descendant");
        while (!File.Exists(descendantReady)) await Task.Delay(20);
    }
    File.WriteAllText(readyPath, Environment.ProcessId.ToString());
    for (var i = 0; i < 2000; i++)
    {
        Console.WriteLine($"stdout-line-{i}");
        Console.Error.WriteLine($"stderr-line-{i}");
    }
    if (mode is "wait" or "tree") await Task.Delay(Timeout.Infinite);
    return mode == "fail" ? 7 : 0;
}

var checks = 0;
void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException("FAIL: " + label);
    Console.WriteLine("PASS: " + label);
    checks++;
}

var directory = Path.Combine(Path.GetTempPath(), "taocat-edl-process-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
ProcessStartInfo Child(string mode, string key)
{
    var psi = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        WorkingDirectory = directory
    };
    if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        psi.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    psi.ArgumentList.Add("--child");
    psi.ArgumentList.Add(mode);
    psi.ArgumentList.Add(Path.Combine(directory, key + ".lock"));
    psi.ArgumentList.Add(Path.Combine(directory, key + ".ready"));
    return psi;
}

async Task WaitReadyAsync(string key)
{
    var watch = Stopwatch.StartNew();
    while (!File.Exists(Path.Combine(directory, key + ".ready")))
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Child did not become ready");
        await Task.Delay(20);
    }
}

void CheckReleased(string key)
{
    using (new FileStream(Path.Combine(directory, key + ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        Check(true, key + " releases its exclusive resource before returning");
    var id = int.Parse(File.ReadAllText(Path.Combine(directory, key + ".ready")));
    var exited = false;
    try { using var child = Process.GetProcessById(id); exited = child.HasExited; }
    catch (ArgumentException) { exited = true; }
    Check(exited, key + " child has exited before returning");
}

try
{
    var polled = 0;
    var observed = 0;
    var normal = await EdlProcessRunner.RunAsync(Child("ok", "normal"), TimeSpan.FromSeconds(10),
        CancellationToken.None, _ => Interlocked.Increment(ref observed), () => Interlocked.Increment(ref polled));
    Check(normal.ExitCode == 0, "normal exit code is preserved");
    Check(observed == 4000, "both output streams are drained once without losing lines");
    Check(normal.Output.Split('\n').Length == 4000, "captured output contains every stdout and stderr line");
    Check(polled > 0, "progress observer runs while the process is active");
    CheckReleased("normal");

    var failed = await EdlProcessRunner.RunAsync(Child("fail", "failure"), TimeSpan.FromSeconds(10), CancellationToken.None);
    Check(failed.ExitCode == 7, "nonzero tool exit is not replaced by success");
    CheckReleased("failure");

    using (var cancel = new CancellationTokenSource())
    {
        var running = EdlProcessRunner.RunAsync(Child("wait", "cancel"), TimeSpan.FromSeconds(20), cancel.Token);
        await WaitReadyAsync("cancel");
        cancel.Cancel();
        var cancelled = false;
        try { await running.WaitAsync(TimeSpan.FromSeconds(12)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "caller cancellation is reported after termination");
        CheckReleased("cancel");
    }

    using (var cancelTree = new CancellationTokenSource())
    {
        var running = EdlProcessRunner.RunAsync(Child("tree", "tree"), TimeSpan.FromSeconds(20), cancelTree.Token);
        await WaitReadyAsync("tree");
        cancelTree.Cancel();
        var cancelled = false;
        try { await running.WaitAsync(TimeSpan.FromSeconds(12)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "cancellation terminates a process with a descendant");
        CheckReleased("tree");
        CheckReleased("tree.descendant");
    }

    var timedOut = false;
    try
    {
        await EdlProcessRunner.RunAsync(Child("wait", "timeout"), TimeSpan.FromSeconds(1), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(12));
    }
    catch (TimeoutException) { timedOut = true; }
    Check(timedOut, "deadline failure is reported");
    CheckReleased("timeout");

    using var beforeStart = new CancellationTokenSource();
    beforeStart.Cancel();
    var rejected = false;
    try { await EdlProcessRunner.RunAsync(Child("wait", "not-started"), TimeSpan.FromSeconds(1), beforeStart.Token); }
    catch (OperationCanceledException) { rejected = true; }
    Check(rejected && !File.Exists(Path.Combine(directory, "not-started.ready")), "pre-cancelled operation never starts a child");
}
finally
{
    foreach (var ready in Directory.GetFiles(directory, "*.ready"))
    {
        try
        {
            using var child = Process.GetProcessById(int.Parse(File.ReadAllText(ready)));
            if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(10000); }
        }
        catch (ArgumentException) { }
    }
    Directory.Delete(directory, recursive: true);
}
Console.WriteLine($"ALL {checks} CHECKS PASSED. Fake child processes and local file locks only; no COM or device commands.");
return 0;
