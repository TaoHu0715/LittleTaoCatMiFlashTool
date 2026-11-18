using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// AnyKernel3 内核替换：解出 AK3 zip 里的内核镜像，用 magiskboot 解包目标 boot、
/// 替换 kernel 后重打包。不依赖 romx。
/// 内核候选名与优先级、PATCHVBMETAFLAG、nocompflag 三项行为对齐官方
/// AnyKernel3 tools/ak3-core.sh 的 flash_boot。
/// </summary>
public static class Ak3Patcher
{
    public sealed record Result(bool Ok, string? OutputPath, string Message);

    /// <summary>官方 ak3-core.sh flash_boot 的候选顺序：先 zImage 后 Image，逐项取第一个命中。</summary>
    private static readonly string[] KernelNames =
    {
        "zImage", "zImage-dtb", "Image", "Image-dtb", "Image.gz", "Image.gz-dtb",
        "Image.bz2", "Image.bz2-dtb", "Image.lzo", "Image.lzo-dtb",
        "Image.lzma", "Image.lzma-dtb", "Image.xz", "Image.xz-dtb",
        "Image.lz4", "Image.lz4-dtb", "Image.fit",
        "kernel" // 官方名单没有这一项，个别三方包才这么命名，放最后兜底
    };

    public static async Task<Result> ApplyAsync(string ak3Zip, string bootImage, string outDir, Action<string> log, CancellationToken ct)
    {
        var magiskboot = Path.Combine(AppContext.BaseDirectory, "tools", "magiskboot", "magiskboot.exe");
        if (!File.Exists(magiskboot)) return new Result(false, null, "未找到 magiskboot.exe");
        if (!File.Exists(ak3Zip)) return new Result(false, null, "未找到 AK3 zip");
        if (!File.Exists(bootImage)) return new Result(false, null, "未找到目标 boot 镜像");

        var work = Path.Combine(Path.GetTempPath(), "ak3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var ak3dir = Path.Combine(work, "ak3");
            log("[*] 解压 AnyKernel3 包…");
            try { await Task.Run(() => ZipFile.ExtractToDirectory(ak3Zip, ak3dir, true), ct); }
            catch (OperationCanceledException) { throw; } // 取消不能报成「解压失败」
            catch (Exception ex) { return new Result(false, null, $"解压 AK3 失败: {ex.Message}"); }

            var kernel = FindKernel(ak3dir);
            if (kernel is null)
                return new Result(false, null, "AK3 包内未找到内核镜像（zImage / Image / Image.gz / Image.lz4 等）");
            log($"[*] AK3 内核: {Path.GetFileName(kernel)}（{new FileInfo(kernel).Length / 1024} KB）");

            // 官方 ak3-core.sh：patch_vbmeta_flag 决定 repack 时的 PATCHVBMETAFLAG，
            // ramdisk_compression=none|cpio 时给 repack 加 -n。
            var (vbmetaFlag, ramdiskCompression) = ReadAnyKernelVars(ak3dir);
            var repackArgs = new List<string> { "repack" };
            if (IsNoneOrCpio(ramdiskCompression))
            {
                repackArgs.Add("-n");
                log($"[*] anykernel.sh: ramdisk_compression={ramdiskCompression} → magiskboot repack -n");
            }
            repackArgs.Add("boot.img");

            var magiskbootEnv = new Dictionary<string, string>();
            var existingVbmeta = Environment.GetEnvironmentVariable("PATCHVBMETAFLAG");
            if (!string.IsNullOrWhiteSpace(existingVbmeta))
            {
                magiskbootEnv["PATCHVBMETAFLAG"] = existingVbmeta;
                log($"[*] 沿用环境变量 PATCHVBMETAFLAG={existingVbmeta}");
            }
            else
            {
                // 官方 ak3-core.sh:391-395 的 case 只有三条分支：
                //   auto|"" → 未设置环境变量时导出 false；1 → true；其它 → false
                // 也就是说无论 anykernel.sh 是否声明，官方都会显式导出 PATCHVBMETAFLAG。
                var value = string.Equals(vbmetaFlag, "1", StringComparison.OrdinalIgnoreCase) ? "true" : "false";
                magiskbootEnv["PATCHVBMETAFLAG"] = value;
                log(vbmetaFlag is null
                    ? $"[*] anykernel.sh 未声明 patch_vbmeta_flag → PATCHVBMETAFLAG={value}（官方默认分支）"
                    : $"[*] anykernel.sh: patch_vbmeta_flag={vbmetaFlag} → PATCHVBMETAFLAG={value}");
            }

            var bdir = Path.Combine(work, "boot");
            Directory.CreateDirectory(bdir);
            File.Copy(bootImage, Path.Combine(bdir, "boot.img"), true);

            log("[*] magiskboot 解包目标 boot…");
            var up = await RunAsync(magiskboot, new[] { "unpack", "boot.img" }, bdir, log, ct);
            if (up != 0) return new Result(false, null, "解包 boot 失败");

            File.Copy(kernel, Path.Combine(bdir, "kernel"), true);
            log("[*] 已替换内核，重打包…");
            var rp = await RunAsync(magiskboot, repackArgs, bdir, log, ct, magiskbootEnv);
            if (rp != 0) return new Result(false, null, "重打包失败");

            var newBoot = Path.Combine(bdir, "new-boot.img");
            if (!File.Exists(newBoot)) return new Result(false, null, "未生成 new-boot.img");

            var imageDir = Path.GetDirectoryName(bootImage);
            if (string.IsNullOrEmpty(imageDir)) imageDir = AppContext.BaseDirectory;
            var targetDir = string.IsNullOrWhiteSpace(outDir) ? Path.Combine(imageDir, "patched") : outDir;
            Directory.CreateDirectory(targetDir);
            var outPath = Path.Combine(targetDir, $"ak3_patched_{DateTime.Now:yyyyMMdd_HHmmss}.img");
            File.Copy(newBoot, outPath, true);
            return new Result(true, outPath, "AK3 内核替换完成");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new Result(false, null, ex.Message); }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    private static string? FindKernel(string dir)
    {
        // 官方只查 AK3 顶层（$AKHOME），保持同样的优先级；
        // 顶层没有时再递归一次，兼容把镜像塞进子目录的第三方包。
        var top = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly);
        foreach (var name in KernelNames)
        {
            var hit = top.FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        var all = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
        foreach (var name in KernelNames)
        {
            var hit = all.FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>读取 anykernel.sh 里的 patch_vbmeta_flag / ramdisk_compression（官方旧 API 变量）。</summary>
    private static (string? VbmetaFlag, string? RamdiskCompression) ReadAnyKernelVars(string ak3dir)
    {
        try
        {
            var script = Path.Combine(ak3dir, "anykernel.sh");
            if (!File.Exists(script)) return (null, null);
            var text = File.ReadAllText(script);
            static string? Grab(string text, string key)
            {
                var m = System.Text.RegularExpressions.Regex.Match(text,
                    $@"(?m)^\s*{key}\s*=\s*[""']?([^""'\s;#]+)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return m.Success ? m.Groups[1].Value : null;
            }
            return (Grab(text, "patch_vbmeta_flag"), Grab(text, "ramdisk_compression"));
        }
        catch
        {
            return (null, null);
        }
    }

    private static bool IsNoneOrCpio(string? value) =>
        value is not null &&
        (value.Equals("none", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("cpio", StringComparison.OrdinalIgnoreCase));

    private static async Task<int> RunAsync(string exe, IReadOnlyList<string> args, string dir, Action<string> log, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = dir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null)
        {
            foreach (var (k, v) in env) psi.Environment[k] = v;
        }
        using var p = new Process { StartInfo = psi };
        p.Start();
        var t1 = Task.Run(async () => { string? l; while ((l = await p.StandardOutput.ReadLineAsync()) is not null) log(l); });
        var t2 = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) is not null) log(l); });
        // 先等进程退出（唯一能感知取消的一步），退出后再收干净输出：
        // 泵任务要等子进程关管道（即退出）才完成，顺序反了取消在子进程运行期间完全失效
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        await Task.WhenAll(t1, t2);
        return p.ExitCode;
    }
}
