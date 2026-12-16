using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using RomExtractor.Services;

const string ProbeModeVariable = "ROMEXTRACTOR_PROCESS_RUNNER_TEST_PROBE";
const string ReadyFileVariable = "ROMEXTRACTOR_PROCESS_RUNNER_TEST_READY";
const string ContractVariable = "ROMEXTRACTOR_PROCESS_RUNNER_TEST_VALUE";
const int FloodLines = 4096;

if (args.Length >= 2 && args[0] == "--child")
{
    Console.OutputEncoding = Encoding.UTF8;
    switch (args[1])
    {
        case "flood":
            for (var i = 0; i < FloodLines; i++) Console.Error.WriteLine($"error-{i}:" + new string('e', 256));
            for (var i = 0; i < FloodLines; i++) Console.WriteLine($"output-{i}:" + new string('o', 256));
            Console.WriteLine();
            Console.Write("final-without-newline");
            return 0;
        case "contract":
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Directory = Environment.CurrentDirectory,
                Value = Environment.GetEnvironmentVariable(ContractVariable),
                Arguments = args[2..]
            }));
            return 7;
        case "stdin":
            Console.WriteLine(await Console.In.ReadToEndAsync() == "" ? "EOF" : "INPUT");
            return 0;
        case "touch":
            File.WriteAllText(args[2], "started");
            return 0;
        case "wait":
            Console.WriteLine(Environment.ProcessId);
            await Task.Delay(TimeSpan.FromMinutes(1));
            return 0;
        case "consumer-failure":
            Console.WriteLine(Environment.ProcessId);
            for (var i = 0; i < FloodLines; i++) Console.WriteLine(new string('x', 256));
            await Task.Delay(TimeSpan.FromMinutes(1));
            return 0;
        default:
            return 2;
    }
}

// The probe fixture invokes a copy of this test executable, never a real bundled tool.
if (args.SequenceEqual(new[] { "unpack", "boot.img" }) &&
    Environment.GetEnvironmentVariable(ProbeModeVariable) is { } probeMode)
{
    if (probeMode == "wait")
    {
        File.WriteAllLines(Environment.GetEnvironmentVariable(ReadyFileVariable)!,
            new[] { Environment.ProcessId.ToString(), Environment.CurrentDirectory });
        await Task.Delay(TimeSpan.FromMinutes(1));
    }
    else
    {
        for (var i = 0; i < FloodLines; i++) Console.Error.WriteLine(new string('e', 256));
        for (var i = 0; i < FloodLines; i++) Console.WriteLine(new string('o', 256));
        File.WriteAllBytes("kernel", Encoding.ASCII.GetBytes(
            "Linux version 6.6.30-android15-test\0vermagic=6.6.30 SMP preempt mod_unload aarch64\0"));
    }
    return 0;
}

var checks = 0;
var scratch = Path.Combine(Path.GetTempPath(), "process_runner_test_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
var toolsDirectory = Path.Combine(AppContext.BaseDirectory, "tools");
var fakeToolDirectory = Path.Combine(toolsDirectory, "magiskboot");
var toolsDirectoryExisted = Directory.Exists(toolsDirectory);
var fakeToolCreated = false;
var oldProbeMode = Environment.GetEnvironmentVariable(ProbeModeVariable);
var oldReadyFile = Environment.GetEnvironmentVariable(ReadyFileVariable);

void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + description);
    checks++;
    Console.WriteLine("PASS: " + description);
}

ProcessStartInfo Self(IReadOnlyList<string> arguments, string? workingDirectory = null)
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path.");
    var commandArguments = new List<string>();
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        commandArguments.Add(Assembly.GetExecutingAssembly().Location);
    commandArguments.Add("--child");
    commandArguments.AddRange(arguments);
    return ProcessRunner.CreateStartInfo(executable, commandArguments, workingDirectory, Encoding.UTF8);
}

bool HasExited(int id)
{
    if (id <= 0) return false;
    try { using var process = Process.GetProcessById(id); return process.HasExited; }
    catch (ArgumentException) { return true; }
}

async Task ExpectCancellationAsync(Task task, CancellationToken token, string description)
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(10)); }
    catch (OperationCanceledException ex)
    {
        Check(ex.CancellationToken == token || token.IsCancellationRequested, description);
        return;
    }
    throw new InvalidOperationException("FAIL: " + description);
}

async Task WaitForFileAsync(string path)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (!File.Exists(path)) await Task.Delay(20, timeout.Token);
}

try
{
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        var output = new List<string>();
        var errors = new List<string>();
        var exitCode = await ProcessRunner.RunAsync(Self(new[] { "flood" }), output.Add, errors.Add, timeout.Token);
        Check(exitCode == 0, "zero exit code is preserved");
        Check(output.Count == FloodLines + 2 && errors.Count == FloodLines, "both large output streams are fully drained");
        Check(output[^2] == "" && output[^1] == "final-without-newline", "empty and final unterminated lines are retained");
        Check(output[0].StartsWith("output-0:", StringComparison.Ordinal) &&
            errors[^1].StartsWith($"error-{FloodLines - 1}:", StringComparison.Ordinal), "stream order is preserved independently");
    }

    var expectedArguments = new[] { "with spaces", "a\"quote", "C:\\trailing\\", "Unicode-中文" };
    var contractInfo = Self(new[] { "contract" }.Concat(expectedArguments).ToArray(), scratch);
    contractInfo.Environment[ContractVariable] = "custom-中文";
    string? contractJson = null;
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        var exitCode = await ProcessRunner.RunAsync(contractInfo, line => contractJson = line, cancellationToken: timeout.Token);
        Check(exitCode == 7, "nonzero exit code is preserved");
    }
    using (var contract = JsonDocument.Parse(contractJson!))
    {
        Check(contract.RootElement.GetProperty("Directory").GetString() == scratch, "working directory is preserved");
        Check(contract.RootElement.GetProperty("Value").GetString() == "custom-中文", "environment override and UTF-8 output are preserved");
        Check(contract.RootElement.GetProperty("Arguments").EnumerateArray().Select(value => value.GetString())
            .SequenceEqual(expectedArguments), "arguments retain spaces, quotes, trailing slashes and Unicode");
    }

    var stdinInfo = Self(new[] { "stdin" });
    stdinInfo.RedirectStandardInput = true;
    string? stdinResult = null;
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        await ProcessRunner.RunAsync(stdinInfo, line => stdinResult = line, cancellationToken: timeout.Token);
        Check(stdinResult == "EOF", "redirected standard input is closed");
    }

    using (var canceled = new CancellationTokenSource())
    {
        canceled.Cancel();
        var marker = Path.Combine(scratch, "must-not-start");
        await ExpectCancellationAsync(ProcessRunner.RunAsync(Self(new[] { "touch", marker }),
            cancellationToken: canceled.Token), canceled.Token, "already canceled requests propagate cancellation");
        Check(!File.Exists(marker), "already canceled requests do not launch a child");
    }

    using (var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = ProcessRunner.RunAsync(Self(new[] { "wait" }),
            line => started.TrySetResult(int.Parse(line)), cancellationToken: cancellation.Token);
        try
        {
            var processId = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await ExpectCancellationAsync(run, cancellation.Token, "running requests propagate cancellation");
            Check(HasExited(processId), "canceled child has exited before the runner returns");
        }
        finally
        {
            cancellation.Cancel();
            try { await run; } catch { }
        }
    }

    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        var failure = new InvalidOperationException("test output consumer failure");
        var processId = 0;
        try
        {
            await ProcessRunner.RunAsync(Self(new[] { "consumer-failure" }), line =>
            {
                if (processId == 0) processId = int.Parse(line);
                else throw failure;
            }, cancellationToken: timeout.Token);
            throw new InvalidOperationException("FAIL: output consumer failure must propagate");
        }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure))
        {
            Check(true, "output consumer exception is preserved");
        }
        Check(HasExited(processId), "output consumer failure cannot orphan a blocked child");
    }

    var missingInfo = ProcessRunner.CreateStartInfo(Path.Combine(scratch, "missing-executable.exe"), Array.Empty<string>());
    try
    {
        await ProcessRunner.RunAsync(missingInfo);
        throw new InvalidOperationException("FAIL: startup failure must propagate");
    }
    catch (System.ComponentModel.Win32Exception) { Check(true, "startup failure propagates without a running child"); }

    if (Directory.Exists(fakeToolDirectory))
        throw new InvalidOperationException("Refusing to overwrite an existing tool directory in the test output.");
    Directory.CreateDirectory(fakeToolDirectory);
    fakeToolCreated = true;
    var assemblyPath = Assembly.GetExecutingAssembly().Location;
    var assemblyName = Path.GetFileNameWithoutExtension(assemblyPath);
    var appHostPath = Path.Combine(AppContext.BaseDirectory, assemblyName + (OperatingSystem.IsWindows() ? ".exe" : ""));
    File.Copy(appHostPath, Path.Combine(fakeToolDirectory, "magiskboot.exe"));
    foreach (var extension in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        File.Copy(Path.Combine(AppContext.BaseDirectory, assemblyName + extension),
            Path.Combine(fakeToolDirectory, assemblyName + extension));

    var image = Path.Combine(scratch, "fixture.img");
    File.WriteAllBytes(image, new byte[] { 1, 2, 3 });
    Environment.SetEnvironmentVariable(ProbeModeVariable, "flood");
    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
    {
        Check(await BootImageProbe.DetectKmiFromBootAsync(image, ct: timeout.Token) == "android15-6.6",
            "KMI probing drains stderr and stdout concurrently");
        Check(await BootImageProbe.DetectKernelVermagicAsync(image, ct: timeout.Token) == "6.6.30 SMP preempt mod_unload aarch64",
            "vermagic probing drains stderr and stdout concurrently");
    }

    Environment.SetEnvironmentVariable(ProbeModeVariable, "wait");
    foreach (var kind in new[] { "kmi", "vermagic" })
    {
        var readyFile = Path.Combine(scratch, kind + "-ready");
        Environment.SetEnvironmentVariable(ReadyFileVariable, readyFile);
        using var cancellation = new CancellationTokenSource();
        var run = kind == "kmi"
            ? BootImageProbe.DetectKmiFromBootAsync(image, ct: cancellation.Token)
            : BootImageProbe.DetectKernelVermagicAsync(image, ct: cancellation.Token);
        try
        {
            await WaitForFileAsync(readyFile);
            cancellation.Cancel();
            await ExpectCancellationAsync(run, cancellation.Token, kind + " probing propagates user cancellation");
            var child = File.ReadAllLines(readyFile);
            Check(HasExited(int.Parse(child[0])), kind + " probe child exits before return");
            Check(!Directory.Exists(child[1]), kind + " probe cleans its temporary directory after child exit");
        }
        finally
        {
            cancellation.Cancel();
            try { await run; } catch { }
        }
    }

    Console.WriteLine($"ALL {checks} CHECKS PASSED. Offline only; child processes are copies of this test harness.");
    return 0;
}
finally
{
    Environment.SetEnvironmentVariable(ProbeModeVariable, oldProbeMode);
    Environment.SetEnvironmentVariable(ReadyFileVariable, oldReadyFile);
    if (fakeToolCreated) Directory.Delete(fakeToolDirectory, recursive: true);
    if (!toolsDirectoryExisted && Directory.Exists(toolsDirectory)) Directory.Delete(toolsDirectory);
    Directory.Delete(scratch, recursive: true);
}
