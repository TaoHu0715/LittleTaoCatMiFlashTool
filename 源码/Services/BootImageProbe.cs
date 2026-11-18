using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// boot/init_boot/vendor_boot 镜像探测（替代 romx img）。
/// 头部/类型用 C# 直接解析；KMI 需要内核版本，用 magiskboot 解包内核后从 linux_banner 提取。
/// </summary>
public static class BootImageProbe
{
    public sealed record Info(string Kind, uint HeaderVersion, uint OsVersion, long KernelSize, long RamdiskSize);

    private const uint SparseMagic = 0xED26FF3A;

    /// <summary>解析镜像头，返回类型/版本/大小。无法识别返回 null。</summary>
    public static Info? Probe(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[64];
            if (fs.Read(buf, 0, 64) < 16) return null;

            if (BitConverter.ToUInt32(buf, 0) == SparseMagic)
                return new Info("sparse", 0, 0, 0, 0);

            var magic = Encoding.ASCII.GetString(buf, 0, 8);
            if (magic == "VNDRBOOT")
                return new Info("vendor_boot", BitConverter.ToUInt32(buf, 8), 0, 0, 0);
            if (magic.StartsWith("\x7fELF", StringComparison.Ordinal))
                return new Info("elf-kernel", 0, 0, 0, 0);
            if (magic != "ANDROID!") return null;

            // header_version 在偏移 40（v0/v1/v2 与 v3/v4 同位置）；v3/v4 的 os_version 在 16
            var v40 = BitConverter.ToUInt32(buf, 40);
            var v44 = BitConverter.ToUInt32(buf, 44);
            uint ver;
            uint osVersion;
            long kernelSize;
            long ramdiskSize;
            if (v40 >= 3)
            {
                ver = v40;
                osVersion = BitConverter.ToUInt32(buf, 16);
                kernelSize = BitConverter.ToUInt32(buf, 8);
                ramdiskSize = BitConverter.ToUInt32(buf, 12);
            }
            else if (v40 == 1 || v40 == 2)
            {
                ver = v40;
                osVersion = v44;
                kernelSize = BitConverter.ToUInt32(buf, 8);
                ramdiskSize = BitConverter.ToUInt32(buf, 16);
            }
            else
            {
                ver = 0;
                osVersion = v44;
                kernelSize = BitConverter.ToUInt32(buf, 8);
                ramdiskSize = BitConverter.ToUInt32(buf, 16);
            }

            // GKI：kernel_size==0 的 v3/v4 镜像是 init_boot，否则是 boot
            var kind = kernelSize == 0 && ver >= 3 ? "init_boot" : "boot";
            return new Info(kind, ver, osVersion, kernelSize, ramdiskSize);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>仅把 os_version 解成 Android 主版本（0 表示未知）。</summary>
    public static int AndroidMajorFromOsVersion(uint osVersion) => (int)((osVersion >> 25) & 0x7F);

    /// <summary>
    /// 用 magiskboot 解包 boot 镜像，从内核 linux_banner 提取 KMI（如 android15-6.6）。
    /// 解不出来返回 null。
    /// </summary>
    public static async Task<string?> DetectKmiFromBootAsync(string bootImage, Action<string>? log = null, CancellationToken ct = default)
    {
        var magiskboot = Path.Combine(AppContext.BaseDirectory, "tools", "magiskboot", "magiskboot.exe");
        if (!File.Exists(magiskboot))
        {
            log?.Invoke("[-] 未找到 magiskboot.exe，无法从内核提取 KMI");
            return null;
        }

        var tmp = Path.Combine(Path.GetTempPath(), "kmi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var img = Path.Combine(tmp, "boot.img");
            File.Copy(bootImage, img, true);

            var psi = new ProcessStartInfo
            {
                FileName = magiskboot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tmp
            };
            psi.ArgumentList.Add("unpack");
            psi.ArgumentList.Add("boot.img");
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var drain = Task.Run(async () =>
            {
                try { await proc.StandardOutput.ReadToEndAsync(); } catch { }
                try { await proc.StandardError.ReadToEndAsync(); } catch { }
            });
            if (!proc.WaitForExit(30000)) { try { proc.Kill(true); } catch { } return null; }
            try { await drain; } catch { }

            var kernel = Path.Combine(tmp, "kernel");
            if (!File.Exists(kernel)) return null;

            // 版本串在内核头部附近；只扫前 16MB 而不是整内核 ReadAllBytes+ASCII 化
            //（GKI 内核 30-60MB，全量读约烧 2 倍内核大小内存）
            var limit = Math.Min(new FileInfo(kernel).Length, 16L << 20);
            using (var fs = File.OpenRead(kernel))
            {
                var buf = new byte[limit];
                await fs.ReadExactlyAsync(buf);
                return ParseKmiFromKernel(buf);
            }
        }
        catch (Exception ex) { log?.Invoke($"[-] 内核 KMI 提取失败: {ex.Message}"); return null; }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    /// <summary>在内核二进制里搜索版本串并解析 KMI。</summary>
    public static string? ParseKmiFromKernel(byte[] kernel)
    {
        // 在内核里找 "N.N.N[-...]androidNN" 或 "Linux version N.N.N-..."
        var text = Encoding.ASCII.GetString(kernel);
        var m = Regex.Match(text, @"(\d+\.\d+)\.\d+[^\x00]{0,48}?android(\d+)");
        if (m.Success) return $"android{m.Groups[2].Value}-{m.Groups[1].Value}";

        var m2 = Regex.Match(text, @"Linux version (\d+\.\d+)\.\d+");
        if (m2.Success) return AndroidTools.KmiFromUname(m2.Groups[1].Value + ".0");
        return null;
    }

    /// <summary>读取 .ko 的 vermagic（模块加载兼容性的关键）。解析失败返回 null。</summary>
    public static string? ReadKoVermagic(string koPath)
    {
        try
        {
            var text = Encoding.ASCII.GetString(File.ReadAllBytes(koPath));
            var m = Regex.Match(text, @"vermagic=([\x20-\x7E]+)");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>分块扫描文件里的 vermagic 串（vermagic 可能在镜像任意位置，不能只看头部）。</summary>
    public static async Task<string?> ScanVermagicAsync(string file, CancellationToken ct = default)
    {
        const int Chunk = 8 << 20, Overlap = 256;
        using var fs = File.OpenRead(file);
        var buf = new byte[Chunk + Overlap];
        var carry = 0;
        int n;
        while ((n = await fs.ReadAsync(buf.AsMemory(carry, Chunk), ct)) > 0)
        {
            var total = carry + n;
            var m = Regex.Match(Encoding.ASCII.GetString(buf, 0, total), @"vermagic=([\x20-\x7E]+)");
            if (m.Success) return m.Groups[1].Value.Trim();
            carry = Math.Min(Overlap, total);
            Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
        }
        return null;
    }

    /// <summary>vermagic 中内核真正逐字比对的部分：开了 modversions 的内核会跳过前面的内核版本号，
    /// 只比对第一个空格之后的 flags 段（SMP/preempt/…/aarch64，缺一项即拒载）。</summary>
    public static string VermagicFlags(string vermagic)
    {
        var i = vermagic.IndexOf(' ');
        return i < 0 ? vermagic : vermagic[(i + 1)..];
    }

    /// <summary>用 magiskboot 解包镜像、从内核提取 vermagic（仅含内核的 boot 镜像；init_boot 无内核返回 null）。
    /// vermagic 散布在内核镜像任意位置，分块全量扫描。</summary>
    public static async Task<string?> DetectKernelVermagicAsync(string image, Action<string>? log = null, CancellationToken ct = default)
    {
        var magiskboot = Path.Combine(AppContext.BaseDirectory, "tools", "magiskboot", "magiskboot.exe");
        if (!File.Exists(magiskboot))
        {
            log?.Invoke("[-] 未找到 magiskboot.exe，无法提取内核 vermagic");
            return null;
        }

        var tmp = Path.Combine(Path.GetTempPath(), "verm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var img = Path.Combine(tmp, "boot.img");
            File.Copy(image, img, true);

            var psi = new ProcessStartInfo
            {
                FileName = magiskboot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = tmp
            };
            psi.ArgumentList.Add("unpack");
            psi.ArgumentList.Add("boot.img");
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var drain = Task.Run(async () =>
            {
                try { await proc.StandardOutput.ReadToEndAsync(); } catch { }
                try { await proc.StandardError.ReadToEndAsync(); } catch { }
            });
            if (!proc.WaitForExit(30000)) { try { proc.Kill(true); } catch { } return null; }
            try { await drain; } catch { }

            var kernel = Path.Combine(tmp, "kernel");
            if (!File.Exists(kernel)) return null;
            return await ScanVermagicAsync(kernel, ct);
        }
        catch (Exception ex) { log?.Invoke($"[-] 内核 vermagic 提取失败: {ex.Message}"); return null; }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
