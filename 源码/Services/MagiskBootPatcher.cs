using System.Diagnostics;
using System.IO.Compression;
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
        // Kitsune：保留 stub.apk（boot_patch.sh 会把它压进 ramdisk），无 init-ld
        "magisk-delta" => new[] { "boot_patch.sh", "util_functions.sh", "magiskinit", "magisk", "stub.apk" },
        // 官方 / Alpha：单个 magisk + init-ld；31.x 起 stub 已从 APK 移除、boot_patch 零引用
        _ => new[] { "boot_patch.sh", "util_functions.sh", "magiskinit", "magisk", "init-ld" }
    };

    /// <summary>用户自选 Magisk APK：APK 内条目 → 工作目录文件名（与 ScriptFilesFor 产物同名同义）。
    /// required=false 的条目存在才解——旧版官方包没有 init-ld、31.x+ 没有 stub.apk，按 APK 实际布局走。</summary>
    private static readonly (string Entry, string Dest, bool Required)[] ApkEntries =
    {
        ("assets/boot_patch.sh", "boot_patch.sh", true),
        ("assets/util_functions.sh", "util_functions.sh", true),
        ("lib/arm64-v8a/libmagiskinit.so", "magiskinit", true),
        ("lib/arm64-v8a/libmagisk.so", "magisk", false),
        ("lib/arm64-v8a/libmagisk32.so", "magisk32", false),
        ("lib/arm64-v8a/libmagisk64.so", "magisk64", false),
        ("lib/arm64-v8a/libinit-ld.so", "init-ld", false),
        ("assets/stub.apk", "stub.apk", false),
    };

    /// <summary>选取 APK 时的轻校验：只检查关键条目在不在，不解压（真正的解压+完整校验在 ExtractApkAssets）。</summary>
    public static void ValidateApk(string apkPath)
    {
        using var zip = ZipFile.OpenRead(apkPath);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries) names.Add(e.FullName.Replace('\\', '/'));
        if (!names.Contains("assets/boot_patch.sh") || !names.Contains("assets/util_functions.sh")
            || !names.Contains("lib/arm64-v8a/libmagiskinit.so"))
            throw new InvalidDataException("APK 里没有 assets/boot_patch.sh 等修补材料——这是 Magisk 系 APK 吗？（官方/Alpha/Kitsune 均可）");
        var hasMagisk = names.Contains("lib/arm64-v8a/libmagisk.so");
        var has3264 = names.Contains("lib/arm64-v8a/libmagisk32.so") && names.Contains("lib/arm64-v8a/libmagisk64.so");
        if (!hasMagisk && !has3264)
            throw new InvalidDataException("APK 里没有 magisk 主二进制（libmagisk.so 或 libmagisk32/64.so）——不支持的布局");
    }

    /// <summary>从用户自选的 Magisk 系 APK（官方/Alpha/Kitsune/fork）解出修补材料到临时 staging 目录。
    /// 脚本与二进制取自同一个 APK——版本/布局天然一致，旧版没有 init-ld 也能过。
    /// 布局不对（缺关键条目/不是 zip）抛带人话提示的异常。返回 staging 目录，调用方负责修补结束后删除。</summary>
    public static string ExtractApkAssets(string apkPath, Action<string> log)
    {
        if (!File.Exists(apkPath))
            throw new FileNotFoundException("APK 文件不存在", apkPath);
        var stage = Path.Combine(Path.GetTempPath(), "magisk_apk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);

        ZipArchive zip;
        try { zip = ZipFile.OpenRead(apkPath); }
        catch (InvalidDataException ex)
        {
            try { Directory.Delete(stage, true); } catch { }
            throw new InvalidDataException($"无法作为 zip/APK 打开（文件损坏？）: {ex.Message}");
        }
        try
        {
            var byName = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in zip.Entries)
                byName.TryAdd(e.FullName.Replace('\\', '/'), e);

            var extracted = new List<string>();
            bool hasMagisk = false, has32 = false, has64 = false;
            string? missingRequired = null;
            foreach (var (entry, dest, required) in ApkEntries)
            {
                if (!byName.TryGetValue(entry, out var e))
                {
                    missingRequired ??= required ? entry : null;
                    continue;
                }
                using var src = e.Open();
                using var dst = File.Create(Path.Combine(stage, dest));
                src.CopyTo(dst);
                extracted.Add($"{dest}（{e.Length / 1024.0:F0} KB）");
                if (dest == "magisk") hasMagisk = true;
                else if (dest == "magisk32") has32 = true;
                else if (dest == "magisk64") has64 = true;
            }

            if (missingRequired is not null)
                throw new InvalidDataException($"APK 里没有 {missingRequired}——这是 Magisk 系 APK 吗？（官方/Alpha/Kitsune 均可）");
            if (!hasMagisk && !(has32 && has64))
                throw new InvalidDataException("APK 里没有 magisk 主二进制（libmagisk.so 或 libmagisk32/64.so）——不支持的布局");

            log($"[*] 从本地 APK 解出修补材料: {string.Join(", ", extracted)}");
            return stage;
        }
        catch
        {
            zip.Dispose();
            try { Directory.Delete(stage, true); } catch { }
            throw;
        }
        finally
        {
            zip.Dispose();
        }
    }

    public static async Task<Result> PatchAsync(
        string image,
        string outDir,
        string provider,
        bool keepVerity,
        bool keepForceEncrypt,
        bool forceAdbRoot,
        bool forceAdbDebug,
        Action<string> log,
        CancellationToken ct = default,
        string? customSourceDir = null)
    {
        // 各方案各自的二进制目录：magisk / magisk-alpha / magisk-delta
        var subDir = provider switch
        {
            "magisk-alpha" => "magisk-alpha",
            "magisk-delta" => "magisk-delta",
            _ => "magisk"
        };
        var scriptFiles = ScriptFilesFor(provider);
        var magiskboot = ToolsUpdateService.ResolveFile("magiskboot\\magiskboot.exe");
        var sh = ToolsUpdateService.ResolveFile($"{subDir}\\sh.exe");

        if (!File.Exists(magiskboot))
            return new Result(false, null, "未找到 tools\\magiskboot\\magiskboot.exe");
        if (!File.Exists(sh))
            return new Result(false, null, $"未找到 tools\\{subDir}\\sh.exe（busybox）");

        // customSourceDir（用户自选 APK 解出）时目录里有什么用什么——条目完整性已由
        // ExtractApkAssets 按该 APK 的实际布局校验过，不再套 ScriptFilesFor（旧版布局会误杀）
        if (customSourceDir is not null)
        {
            if (!File.Exists(Path.Combine(customSourceDir, "boot_patch.sh")))
                return new Result(false, null, "自定义 APK 材料目录缺 boot_patch.sh");
        }
        else
        {
            foreach (var f in scriptFiles)
            {
                if (!File.Exists(ToolsUpdateService.ResolveFile($"{subDir}\\{f}")))
                    return new Result(false, null, $"未找到 tools\\{subDir}\\{f}（{provider} 官方文件）");
            }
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
            // 官方文件（或自选 APK 材料）+ magiskboot + 待修补镜像，全部放进工作目录（脚本以自身目录为 cwd）
            if (customSourceDir is not null)
            {
                foreach (var f in Directory.EnumerateFiles(customSourceDir))
                    File.Copy(f, Path.Combine(work, Path.GetFileName(f)), true);
            }
            else
            {
                foreach (var f in scriptFiles)
                    File.Copy(ToolsUpdateService.ResolveFile($"{subDir}\\{f}"), Path.Combine(work, f), true);
            }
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
                // 先等进程退出（唯一能感知取消的一步），退出后再收干净输出：
                // 泵任务要等子进程关管道（即退出）才完成，顺序反了取消在子进程运行期间完全失效
                await proc.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            await Task.WhenAll(outTask, errTask);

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
            // 先等进程退出（唯一能感知取消的一步），退出后再收干净输出：
            // 泵任务要等子进程关管道（即退出）才完成，顺序反了取消在子进程运行期间完全失效
            await p.WaitForExitAsync(ct);
            await Task.WhenAll(t1, t2);
        }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
        return p.ExitCode;
    }
}
