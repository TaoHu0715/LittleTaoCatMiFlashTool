using System.Diagnostics;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// Magisk boot 补丁器：直接调用官方 boot_patch.sh（不重写补丁逻辑）。
/// 工作目录内放好 magiskboot.exe + magiskinit/magisk/init-ld/stub.apk + 脚本，
/// 用自带的 busybox sh.exe 运行脚本，产物为 new-boot.img。
/// 可选：用 magiskboot 额外注入 /force_debuggable + /adb_debug.prop
/// （AOSP first-stage init 机制，Magisk 会 exec 原版 init，故同样生效）。
/// </summary>
public static class MagiskBootPatcher
{
    public sealed record Result(bool Ok, string? OutputPath, string Message);

    /// <summary>必须随脚本放在同一目录的文件（各分支二进制命名不同）。</summary>
    private static string[] ScriptFilesFor(string provider) => provider switch
    {
        // Delta/Kitsune 用 magisk32/magisk64，无 init-ld
        "magisk-delta" => new[] { "boot_patch.sh", "util_functions.sh", "magiskinit", "magisk64", "magisk32", "stub.apk" },
        // 官方 / Alpha 用单个 magisk + init-ld
        _ => new[] { "boot_patch.sh", "util_functions.sh", "magiskinit", "magisk", "init-ld", "stub.apk" }
    };

    public static async Task<Result> PatchAsync(
        string image,
        string outDir,
        string provider,
        bool keepVerity,
        bool keepForceEncrypt,
        bool forceAdbRoot,
        bool forceAdbDebug,
        Action<string> log,
        CancellationToken ct = default)
    {
        // 各方案各自的二进制目录：magisk / magisk-alpha / magisk-delta
        var subDir = provider switch
        {
            "magisk-alpha" => "magisk-alpha",
            "magisk-delta" => "magisk-delta",
            _ => "magisk"
        };
        var scriptFiles = ScriptFilesFor(provider);
        var magiskDir = Path.Combine(AppContext.BaseDirectory, "tools", subDir);
        var magiskboot = Path.Combine(AppContext.BaseDirectory, "tools", "magiskboot", "magiskboot.exe");
        var sh = Path.Combine(magiskDir, "sh.exe");

        if (!File.Exists(magiskboot))
            return new Result(false, null, "未找到 tools\\magiskboot\\magiskboot.exe");
        if (!File.Exists(sh))
            return new Result(false, null, $"未找到 tools\\{subDir}\\sh.exe（busybox）");
        foreach (var f in scriptFiles)
        {
            if (!File.Exists(Path.Combine(magiskDir, f)))
                return new Result(false, null, $"未找到 tools\\{subDir}\\{f}（{provider} 官方文件）");
        }

        // 输出目录：未指定则用镜像同目录的 patched\
        var imageDir = Path.GetDirectoryName(image);
        if (string.IsNullOrEmpty(imageDir)) imageDir = AppContext.BaseDirectory;
        var targetDir = string.IsNullOrWhiteSpace(outDir) ? Path.Combine(imageDir, "patched") : outDir;
        Directory.CreateDirectory(targetDir);

        var work = Path.Combine(Path.GetTempPath(), "magisk_patch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            // 官方文件 + magiskboot + 待修补镜像，全部放进工作目录（脚本以自身目录为 cwd）
            foreach (var f in scriptFiles)
                File.Copy(Path.Combine(magiskDir, f), Path.Combine(work, f), true);
            File.Copy(magiskboot, Path.Combine(work, "magiskboot.exe"), true);
            File.Copy(image, Path.Combine(work, "boot.img"), true);

            log("[*] Magisk：调用官方 boot_patch.sh …");

            var psi = new ProcessStartInfo
            {
                FileName = sh,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = work,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("boot_patch.sh");
            psi.ArgumentList.Add("boot.img");
            // BOOTMODE=true 让 ui_print 输出到 stdout；PC 端无法解析 preinit（脚本会跳过或报无害错误）
            psi.Environment["BOOTMODE"] = "true";
            psi.Environment["KEEPVERITY"] = keepVerity.ToString().ToLowerInvariant();
            psi.Environment["KEEPFORCEENCRYPT"] = keepForceEncrypt.ToString().ToLowerInvariant();

            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var outTask = Task.Run(async () =>
            {
                string? l;
                while ((l = await proc.StandardOutput.ReadLineAsync()) is not null) log(l);
            });
            var errTask = Task.Run(async () =>
            {
                string? l;
                while ((l = await proc.StandardError.ReadLineAsync()) is not null) log(l);
            });
            try
            {
                await Task.WhenAll(outTask, errTask);
                await proc.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var newBoot = Path.Combine(work, "new-boot.img");
            if (proc.ExitCode != 0 || !File.Exists(newBoot))
                return new Result(false, null, $"boot_patch.sh 失败（退出码 {proc.ExitCode}）");

            // 额外注入强开 su/adbd（AOSP first-stage init 读取 /force_debuggable + /adb_debug.prop）
            if (forceAdbRoot || forceAdbDebug)
            {
                var injected = await InjectAdbDebugAsync(magiskboot, work, newBoot, forceAdbRoot, forceAdbDebug, log, ct);
                if (!injected.Ok) return injected;
                newBoot = injected.OutputPath!;
            }

            var outPath = Path.Combine(targetDir, $"magisk_patched_{DateTime.Now:yyyyMMdd_HHmmss}.img");
            File.Copy(newBoot, outPath, true);
            return new Result(true, outPath, "Magisk 修补完成");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new Result(false, null, ex.Message);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>把 /force_debuggable + /adb_debug.prop 注入到已修补镜像的 ramdisk。</summary>
    private static async Task<Result> InjectAdbDebugAsync(
        string magiskboot, string work, string newBoot, bool adbRoot, bool adbDebug,
        Action<string> log, CancellationToken ct)
    {
        log("[*] 注入强开 su/adbd：force_debuggable + adb_debug.prop …");
        var post = Path.Combine(work, "post");
        Directory.CreateDirectory(post);
        File.Copy(newBoot, Path.Combine(post, "new-boot.img"), true);
        File.Copy(magiskboot, Path.Combine(post, "magiskboot.exe"), true);
        File.WriteAllText(Path.Combine(post, "force_debuggable"), "");

        var props = new StringBuilder();
        if (adbRoot) props.Append("ro.debuggable=1\nro.force.debuggable=1\n");
        if (adbDebug) props.Append("ro.adb.secure=0\n");
        File.WriteAllText(Path.Combine(post, "adb_debug.prop"), props.ToString());

        var up = await RunAsync(magiskboot, new[] { "unpack", "new-boot.img" }, post, log, ct);
        if (up != 0 && up != 2 && up != 3)
            return new Result(false, null, "解包已修补镜像失败（注入 adb 时）");

        var ramdisk = new[] { "ramdisk.cpio", "vendor_ramdisk/init_boot.cpio", "vendor_ramdisk/ramdisk.cpio" }
            .Select(p => Path.Combine(post, p.Replace('/', Path.DirectorySeparatorChar)))
            .FirstOrDefault(File.Exists);
        if (ramdisk is null) return new Result(false, null, "注入 adb 时未找到 ramdisk");
        var rel = Path.GetRelativePath(post, ramdisk);

        var cp = await RunAsync(magiskboot,
            new[] { "cpio", rel, "add 0644 force_debuggable force_debuggable", "add 0644 adb_debug.prop adb_debug.prop" },
            post, log, ct);
        if (cp != 0) return new Result(false, null, "注入 force_debuggable/adb_debug.prop 失败");

        var rp = await RunAsync(magiskboot, new[] { "repack", "new-boot.img", "final.img" }, post, log, ct);
        var final = Path.Combine(post, "final.img");
        if (rp != 0 || !File.Exists(final))
            return new Result(false, null, "重打包（注入 adb 后）失败");

        return new Result(true, final, "已注入强开 su/adbd");
    }

    private static async Task<int> RunAsync(
        string exe, IReadOnlyList<string> args, string workDir, Action<string> log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = new Process { StartInfo = psi };
        p.Start();
        var t1 = Task.Run(async () =>
        {
            string? l;
            while ((l = await p.StandardOutput.ReadLineAsync()) is not null) log(l);
        });
        var t2 = Task.Run(async () =>
        {
            string? l;
            while ((l = await p.StandardError.ReadLineAsync()) is not null) log(l);
        });
        try
        {
            await Task.WhenAll(t1, t2);
            await p.WaitForExitAsync(ct);
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
        return p.ExitCode;
    }
}
