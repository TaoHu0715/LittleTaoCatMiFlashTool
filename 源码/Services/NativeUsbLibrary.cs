using System.Reflection;
using System.Runtime.InteropServices;

namespace RomExtractor.Services;

/// <summary>主进程 USB 库与独立的 scrcpy 工具运行库隔离，防止跨架构加载。</summary>
internal static class NativeUsbLibrary
{
    internal const string ImportName = "taocat-libusb";
    private static readonly Lazy<IntPtr> Handle = new(() =>
        NativeLibrary.Load(GetPath(AppContext.BaseDirectory, RuntimeInformation.ProcessArchitecture)));

    internal static string GetPath(string appDirectory, Architecture architecture) => architecture switch
    {
        Architecture.X64 => Path.Combine(appDirectory, "tools", "platform-tools", "libusb-1.0.dll"),
        Architecture.Arm64 => Path.Combine(appDirectory, "tools", "native", "arm64", "libusb-1.0.dll"),
        _ => throw new PlatformNotSupportedException($"不支持的进程架构：{architecture}，请使用 x64 或 ARM64 版本。")
    };

    internal static void Register() =>
        NativeLibrary.SetDllImportResolver(typeof(NativeUsbLibrary).Assembly, Resolve);

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == ImportName ? Handle.Value : IntPtr.Zero;
}
