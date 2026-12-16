using System.Runtime.InteropServices;
using RomExtractor.Services;

var checks = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    checks++;
    Console.WriteLine("PASS: " + message);
}
var root = Path.Combine(Path.GetTempPath(), "architecture path with spaces");
Check(NativeUsbLibrary.GetPath(root, Architecture.X64) == Path.Combine(root, "tools", "platform-tools", "libusb-1.0.dll"),
    "x64 uses the original bundled USB runtime");
Check(NativeUsbLibrary.GetPath(root, Architecture.Arm64) == Path.Combine(root, "tools", "native", "arm64", "libusb-1.0.dll"),
    "ARM64 uses the isolated native library, without changing scrcpy DLLs");
foreach (var architecture in new[] { Architecture.X86, Architecture.Arm })
{
    try
    {
        NativeUsbLibrary.GetPath(root, architecture);
        throw new InvalidOperationException("Unsupported architecture was accepted.");
    }
    catch (PlatformNotSupportedException) { Check(true, "unsupported process architecture is rejected: " + architecture); }
}
if (OperatingSystem.IsWindows())
{
    // Version lookup does not initialize USB or enumerate/open any device.
    // A bogus same-name DLL in the working directory must not shadow the pinned DLL.
    var originalDirectory = Environment.CurrentDirectory;
    var scratch = Path.Combine(Path.GetTempPath(), "taocat-native-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(scratch);
    try
    {
        File.WriteAllText(Path.Combine(scratch, "libusb-1.0.dll"), "not a native library");
        Environment.CurrentDirectory = scratch;
        NativeUsbLibrary.Register();
        var version = NativeMethods.GetVersion();
        Check(version != IntPtr.Zero && Marshal.ReadInt16(version) == 1, "the real process-compatible libusb loads by absolute path");
        Check(NativeMethods.GetCurrentProcessId() == (uint)Environment.ProcessId, "system DLL imports remain unaffected by the USB resolver");
    }
    finally
    {
        Environment.CurrentDirectory = originalDirectory;
        Directory.Delete(scratch, true);
    }
}
Console.WriteLine($"{checks} architecture checks passed.");

internal static class NativeMethods
{
    [DllImport(NativeUsbLibrary.ImportName, EntryPoint = "libusb_get_version", CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr GetVersion();

    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentProcessId();
}
