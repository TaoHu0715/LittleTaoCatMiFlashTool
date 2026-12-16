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
        var header = BootImageHeader.Probe(path);
        if (header is not null)
            return new Info(header.Kind, header.HeaderVersion, header.OsVersion, header.KernelSize, header.RamdiskSize);
        try
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[16];
            if (fs.Read(buf, 0, buf.Length) < buf.Length) return null;

            if (BitConverter.ToUInt32(buf, 0) == SparseMagic)
                return new Info("sparse", 0, 0, 0, 0);

            if (buf[0] == 0x7f && buf[1] == 'E' && buf[2] == 'L' && buf[3] == 'F')
                return new Info("elf-kernel", 0, 0, 0, 0);
            return null;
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
        ct.ThrowIfCancellationRequested();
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

            if (!await UnpackAsync(magiskboot, tmp, ct)) return null;

            var kernel = Path.Combine(tmp, "kernel");
            if (!File.Exists(kernel)) return null;

            // 版本串在内核头部附近；只扫前 16MB 而不是整内核 ReadAllBytes+ASCII 化
            //（GKI 内核 30-60MB，全量读约烧 2 倍内核大小内存）
            var limit = Math.Min(new FileInfo(kernel).Length, 16L << 20);
            using (var fs = File.OpenRead(kernel))
            {
                var buf = new byte[limit];
                await fs.ReadExactlyAsync(buf, ct);
                return ParseKmiFromKernel(buf);
            }
        }
        catch (OperationCanceledException) { throw; }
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
        ct.ThrowIfCancellationRequested();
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

            if (!await UnpackAsync(magiskboot, tmp, ct)) return null;

            var kernel = Path.Combine(tmp, "kernel");
            if (!File.Exists(kernel)) return null;
            return await ScanVermagicAsync(kernel, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log?.Invoke($"[-] 内核 vermagic 提取失败: {ex.Message}"); return null; }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    private static async Task<bool> UnpackAsync(string magiskboot, string workingDirectory, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var startInfo = ProcessRunner.CreateStartInfo(magiskboot, new[] { "unpack", "boot.img" }, workingDirectory);
        try
        {
            await ProcessRunner.RunAsync(startInfo, cancellationToken: linked.Token);
            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
