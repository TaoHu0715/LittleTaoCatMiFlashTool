using System.Diagnostics;
using System.Text;

namespace RomExtractor.Services;

/// <summary>One bundled ADB/Fastboot set, with an independently updated complete scrcpy runtime.</summary>
internal static class AndroidToolchain
{
    public static bool IsSharedFile(string name) => name.Equals("adb.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("fastboot.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("AdbWinApi.dll", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("AdbWinUsbApi.dll", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("meowarch-build.json", StringComparison.OrdinalIgnoreCase);

    public static string? Resolve(string name, string builtinRoot, string overrideRoot)
    {
        var builtin = Path.Combine(builtinRoot, "platform-tools");
        // Legacy scrcpy updates copied ADB into their override directory. Those copies must
        // never shadow the explicitly imported MeowArch connection set in the application.
        if (IsSharedFile(name)) return Existing(Path.Combine(builtin, name));
        if (name.Equals("scrcpy.exe", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("scrcpy-server", StringComparison.OrdinalIgnoreCase))
        {
            var updated = Path.Combine(overrideRoot, "platform-tools");
            if (IsCompleteScrcpyBundle(updated)) return Path.Combine(updated, name);
            return IsCompleteScrcpyBundle(builtin) ? Path.Combine(builtin, name) : null;
        }
        return Existing(Path.Combine(overrideRoot, "platform-tools", name)) ?? Existing(Path.Combine(builtin, name));
    }

    private static string? Existing(string path) => File.Exists(path) ? Path.GetFullPath(path) : null;

    public static bool IsCompleteScrcpyBundle(string directory)
    {
        try { ValidateScrcpyBundle(directory); return true; }
        catch (InvalidDataException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void ValidateScrcpyBundle(string directory)
    {
        var required = new[] { "scrcpy.exe", "scrcpy-server", "libusb-1.0.dll" };
        foreach (var name in required) RequireFile(Path.Combine(directory, name));
        if (!File.Exists(Path.Combine(directory, "SDL2.dll")) && !File.Exists(Path.Combine(directory, "SDL3.dll")))
            throw new InvalidDataException("投屏组件不完整：缺少 SDL2.dll / SDL3.dll，请重新更新组件。");
        foreach (var pattern in new[] { "avcodec-*.dll", "avformat-*.dll", "avutil-*.dll", "swresample-*.dll" })
        {
            if (!Directory.EnumerateFiles(directory, pattern).Any())
                throw new InvalidDataException($"投屏组件不完整：缺少 {pattern}，请重新更新组件。");
        }
        // Validate every native DLL from the selected bundle; do not fill gaps from another version.
        foreach (var path in Directory.EnumerateFiles(directory).Where(p =>
            p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || p.EndsWith("scrcpy.exe", StringComparison.OrdinalIgnoreCase)))
        {
            RequireFile(path);
            using var stream = File.OpenRead(path);
            if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z')
                throw new InvalidDataException($"投屏组件文件无效：{Path.GetFileName(path)}。");
        }
        using var server = File.OpenRead(Path.Combine(directory, "scrcpy-server"));
        if (server.ReadByte() != 'P' || server.ReadByte() != 'K')
            throw new InvalidDataException("scrcpy-server 无效，请更新完整投屏组件。");
    }

    private static void RequireFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < 256)
            throw new InvalidDataException($"投屏组件缺失或不完整：{Path.GetFileName(path)}。");
    }

    public static ProcessStartInfo CreateScrcpyStartInfo(string executable, string arguments, string? adbPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        ValidateScrcpyBundle(directory);
        if (string.IsNullOrWhiteSpace(adbPath) || !File.Exists(adbPath))
            throw new FileNotFoundException("缺少共用的 MeowArch ADB，请修复程序安装后再启动投屏。");
        var adbDirectory = Path.GetDirectoryName(Path.GetFullPath(adbPath))!;
        foreach (var name in new[] { "AdbWinApi.dll", "AdbWinUsbApi.dll" }) RequireFile(Path.Combine(adbDirectory, name));
        var start = ProcessRunner.CreateStartInfo(executable, Array.Empty<string>(), directory, Encoding.UTF8);
        start.Arguments = arguments;
        start.Environment["ADB"] = Path.GetFullPath(adbPath);
        start.Environment["SCRCPY_SERVER_PATH"] = Path.Combine(directory, "scrcpy-server");
        ProcessRunner.ConfigurePlatformToolsEnvironment(start);
        return start;
    }
}
