using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services.Edl;

/// <summary>字库/设备信息（类型/厂商/型号/容量/序列号/物理分区数）。</summary>
public sealed record EdlStorageInfo(string Type, string Vendor, string Model, long TotalBytes,
    string Serial = "", int PhysicalPartitions = 0)
{
    public string Display => $"{Type}" + (string.IsNullOrEmpty(Vendor) ? "" : $" · {Vendor}") +
                             (string.IsNullOrEmpty(Model) ? "" : $" {Model}");
}

/// <summary>
/// 走高通 QDLoader 串口驱动（qcusbser，COM 口）的 EDL 读取。
/// 用官方 QSaharaServer 加载 programmer、fh_loader 读字库/分区，免装 WinUSB（Zadig）。
/// </summary>
public static class EdlComTools
{
    private static string ToolDir => Path.Combine(AppContext.BaseDirectory, "tools", "qdl");

    /// <summary>
    /// 实时枚举当前实际连接的 9008 设备的 COM 口（VID_05C6 & PID_9008/9006/900E）。
    /// 读的是实时 PnP 设备树（Win32_SerialPort），设备一拔出立刻消失。
    /// 不能用注册表 Enum\USB —— 那是历史记录，设备拔出后 PortName 仍残留，会报出幽灵串口。
    /// </summary>
    public static List<(string Port, string Desc)> ListEdlComPorts()
    {
        var list = new List<(string, string)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Description, PNPDeviceID FROM Win32_SerialPort");
            foreach (var o in searcher.Get())
            {
                var pnp = o["PNPDeviceID"] as string ?? "";
                if (!IsEdlPnpId(pnp)) continue;
                if (o["DeviceID"] is not string port || string.IsNullOrWhiteSpace(port)) continue;
                var desc = o["Description"] as string ?? "Qualcomm 9008";
                list.Add((port, $"{desc} ({port})"));
            }
        }
        catch { }
        return list;
    }

    private static bool IsEdlPnpId(string pnpId) =>
        pnpId.Contains("VID_05C6&PID_9008", StringComparison.OrdinalIgnoreCase) ||
        pnpId.Contains("VID_05C6&PID_9006", StringComparison.OrdinalIgnoreCase) ||
        pnpId.Contains("VID_05C6&PID_900E", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sahara 加载 programmer 到设备（走 COM）。设备已在 firehose 时会失败，忽略即可。</summary>
    public static void LoadProgrammer(string comPort, string programmer, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "QSaharaServer.exe");
        if (!File.Exists(exe)) { log($"[!] 缺少 QSaharaServer.exe（{exe}）"); return; }
        // image_id=13（SM8750 免授权 programmer），同时映射常见 id 保险
        var arg = $"-p \\\\.\\{comPort} -s 13:\"{programmer}\" -s 14:\"{programmer}\" -s 1:\"{programmer}\"";
        var output = Run(exe, arg, ToolDir, 60000, ct);
        foreach (var l in output.Split('\n'))
        {
            var t = l.Trim();
            if (t.Length == 0) continue;
            if (t.Contains("FIREHOSE MODE", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("已进入FIREHOSE", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("Sahara protocol error", StringComparison.OrdinalIgnoreCase))
            {
                log("[*] 设备已在 firehose 模式（跳过 Sahara 加载）");
                return;
            }
        }
        log("[*] Sahara 加载完成");
    }

    /// <summary>把一段镜像写入指定位置（fh_loader --sendxml program）。</summary>
    public static void WriteImage(string comPort, string imagePath, int lun, long startSector,
        long numSectors, int sectorSize, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) { log("[!] 缺少 fh_loader.exe"); return; }
        var work = Path.GetDirectoryName(imagePath)!;
        var xml = Path.Combine(work, "program_one.xml");
        File.WriteAllText(xml,
            $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
            $"filename=\"{Path.GetFileName(imagePath)}\" physical_partition_number=\"{lun}\" " +
            $"start_sector=\"{startSector}\" num_partition_sectors=\"{numSectors}\"/></data>",
            new UTF8Encoding(false));
        Run(exe,
            $"--port=\\\\.\\{comPort} --memoryname=ufs --zlpawarehost=1 --noprompt " +
            $"--sendxml=\"{xml}\" --search_path=\"{work}\"",
            work, 90000, ct);
    }

    /// <summary>
    /// EDL 重启到指定模式：reset=系统 / reset_to_edl=EDL / off=关机；
    /// recovery / fastbootd = 写 misc 的 BCB 命令后 reset（对齐刷机匣）。
    /// </summary>
    public static void RebootTo(string comPort, string target, Action<string> log, CancellationToken ct = default)
    {
        if (target is "reset" or "reset_to_edl" or "off")
        {
            Reboot(comPort, target, log, ct);
            return;
        }

        // recovery / fastboot / fastbootd：写 misc 的 BCB 命令后 reset
        var bcb = target switch
        {
            "recovery" => "boot-recovery",
            "fastboot" => "boot-fastboot",     // 常被 ABL 解释为 bootloader fastboot 或 fastbootd
            "fastbootd" => "boot-fastbootd",
            _ => null
        };
        if (bcb is null) { log($"[!] 未知目标: {target}"); return; }

        log($"[EDL] 写 misc BCB: {bcb} …");
        var parts = ReadGpt(comPort, log, ct);
        var misc = parts.FirstOrDefault(p => p.Name.Equals("misc", StringComparison.OrdinalIgnoreCase));
        if (misc is null) { log("[!] 分区表里未找到 misc 分区"); return; }

        var sector = new byte[misc.FlashSectorSize];
        var cmd = Encoding.ASCII.GetBytes(bcb);
        Array.Copy(cmd, sector, Math.Min(cmd.Length, 32));

        var work = MakeWorkDir();
        var img = Path.Combine(work, "misc.bin");
        File.WriteAllBytes(img, sector);
        WriteImage(comPort, img, misc.PhysicalPartition, misc.StartSector, 1, misc.FlashSectorSize, log, ct);
        log("[EDL] misc BCB 已写入，开始复位…");
        Reboot(comPort, "reset", log, ct);
    }

    /// <summary>回读选中的分区到本地目录（逐分区执行，实时进度）。</summary>
    public static void ReadSelected(string comPort, IReadOnlyList<EdlPartitionItem> items, string outDir,
        Action<int, int, string> progress, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) { log("[!] 缺少 fh_loader.exe"); return; }
        var sel = items.Where(i => i.IsSelected).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选分区"); return; }

        string Safe(string n) => new string(n.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        Directory.CreateDirectory(outDir);
        log($"[EDL] 回读 {sel.Count} 个分区 → {outDir}");

        var ok = 0;
        for (var i = 0; i < sel.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var it = sel[i];
            progress(i, sel.Count, it.Name);
            var work = MakeWorkDir();
            var xml = Path.Combine(work, "read_one.xml");
            File.WriteAllText(xml,
                $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{it.FlashSectorSize}\" filename=\"{Safe(it.Name)}.img\" " +
                $"physical_partition_number=\"{it.PhysicalPartition}\" start_sector=\"{it.StartSector}\" " +
                $"num_partition_sectors=\"{it.NumSectors}\"/></data>",
                new UTF8Encoding(false));
            Run(exe,
                $"--port=\\\\.\\{comPort} --memoryname=ufs --zlpawarehost=1 --noprompt " +
                $"--convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"",
                work, 900000, ct);
            var src = Path.Combine(work, $"{Safe(it.Name)}.img");
            if (File.Exists(src))
            {
                try { File.Copy(src, Path.Combine(outDir, $"{Safe(it.Name)}.img"), true); ok++; log($"[+] ({i + 1}/{sel.Count}) {it.Name}.img ({new FileInfo(src).Length / 1024} KB)"); }
                catch (Exception e) { log($"[!] 保存 {it.Name} 失败: {e.Message}"); }
            }
            else log($"[!] ({i + 1}/{sel.Count}) 未读到 {it.Name}");
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 回读完成：{ok}/{sel.Count} 个分区 → {outDir}");
    }

    /// <summary>读字库信息（fh_loader --getstorageinfo）。</summary>
    public static EdlStorageInfo? ReadStorageInfo(string comPort, Action<string> log, CancellationToken ct = default)
    {
        var fh = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(fh)) { log("[!] 缺少 fh_loader.exe"); return null; }
        var work = MakeWorkDir();
        var output = Run(fh,
            $"--port=\\\\.\\{comPort} --memoryname=ufs --zlpawarehost=1 --noprompt --getstorageinfo={work}\\si.json",
            work, 60000, ct);
        if (output.Trim().Length == 0) { log("[!] 读字库：工具无输出（设备可能不在 firehose）"); return null; }

        string type = "", model = "", serial = "", vendor = "";
        long total = 0;
        var physical = 0;

        // fh_loader 会把设备返回的 JSON 原样打印：{"storage_info": {...}}
        var jm = Regex.Match(output, "\\{\"storage_info\":\\s*(\\{[^}]*\\})");
        if (jm.Success)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(jm.Groups[1].Value);
                var o = doc.RootElement;
                string S(string k) => o.TryGetProperty(k, out var v)
                    ? (v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
                long L(string k) => o.TryGetProperty(k, out var v) && v.TryGetInt64(out var x) ? x : 0;
                type = S("mem_type");
                model = S("prod_name");
                var sn = L("serial_num");
                serial = sn > 0 ? $"0x{sn:X}" : "";
                physical = (int)L("num_physical");
                total = L("total_blocks") * L("block_size");
            }
            catch (Exception e) { log($"[!] 解析字库 JSON 失败: {e.Message}"); }
        }
        else
        {
            if (output.Contains("emmc", StringComparison.OrdinalIgnoreCase)) type = "eMMC";
            else if (output.Contains("ufs", StringComparison.OrdinalIgnoreCase)) type = "UFS";
            var mc = Regex.Match(output, @"Logical Block Count:\s*0x([0-9a-f]+)", RegexOptions.IgnoreCase);
            if (mc.Success && long.TryParse(mc.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var b))
                total = b * 4096;
            log("[!] 未找到 storage_info JSON，使用文本回退");
        }

        // 厂商：Inquiry Command Output: MICRON  MT512GAYAX4U40  0212
        var vm = Regex.Match(output, @"Inquiry Command Output:\s*([A-Za-z0-9]+)\s+([A-Za-z0-9]+)", RegexOptions.IgnoreCase);
        if (vm.Success)
        {
            vendor = vm.Groups[1].Value.Trim();
            if (model.Length == 0) model = vm.Groups[2].Value.Trim();
        }

        log($"[EDL] 字库: type={type} vendor={vendor} model={model} " +
            $"容量={total / (double)(1L << 30):0.##}GB serial={serial} LUN={physical}");
        return new EdlStorageInfo(type.Length > 0 ? type : "未知", vendor, model, total, serial, physical);
    }

    /// <summary>读完整分区表（各 LUN 的 GPT，4096 字节扇区）。</summary>
    public static List<EdlPartitionItem> ReadGpt(string comPort, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) { log($"[!] 缺少 fh_loader.exe"); return new(); }

        var work = MakeWorkDir();
        var xml = Path.Combine(work, "read_luns.xml");
        var sb = new StringBuilder("<?xml version=\"1.0\" ?>\n<data>\n");
        for (var lun = 0; lun < 6; lun++)
            sb.Append($"  <program SECTOR_SIZE_IN_BYTES=\"4096\" filename=\"lun{lun}_head.bin\" label=\"LUN{lun}\" physical_partition_number=\"{lun}\" start_sector=\"0\" num_partition_sectors=\"128\"/>\n");
        sb.Append("</data>\n");
        File.WriteAllText(xml, sb.ToString());
        log($"[EDL] 读取分区表：{Path.GetFileName(xml)}（6 个 LUN × 128 扇区/4096B）");

        var arg = $"--port=\\\\.\\{comPort} --memoryname=ufs --zlpawarehost=1 --noprompt --convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"";
        Run(exe, arg, work, 90000, ct);

        var result = new List<EdlPartitionItem>();
        for (var lun = 0; lun < 6; lun++)
        {
            var bin = Path.Combine(work, $"lun{lun}_head.bin");
            if (!File.Exists(bin)) { log($"[EDL] LUN{lun}: 未读到数据（停止）"); break; }
            var len = new FileInfo(bin).Length;
            if (len < 8192) { log($"[EDL] LUN{lun}: 数据不足 {len} 字节（停止）"); break; }
            var parts = ParseGptLun(bin, lun);
            if (parts.Count == 0) { log($"[EDL] LUN{lun}: 无有效 GPT（停止）"); break; }
            log($"[EDL] LUN{lun}: {parts.Count} 个分区 ✓（{len / 1024} KB）");
            result.AddRange(parts);
        }
        log($"[+] 共读取 {result.Count} 个分区（{result.Select(p => p.PhysicalPartition).Distinct().Count()} 个 LUN）");
        return result;
    }

    /// <summary>刷入选中的分区（逐分区执行 + 分块写入，实时进度）。</summary>
    public static void FlashSelected(string comPort, IReadOnlyList<EdlPartitionItem> items, string imageDir,
        Action<int, int, string> progress, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "qcedlcmdhelper.exe");
        if (!File.Exists(exe)) { log("[!] 缺少 qcedlcmdhelper.exe"); return; }
        var sel = items.Where(i => i.IsSelected && i.HasFile).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选可刷的分区（需有匹配镜像）"); return; }
        log($"[EDL] 串口刷入 {sel.Count} 个分区…");

        var ok = 0;
        for (var i = 0; i < sel.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var it = sel[i];
            progress(i, sel.Count, it.Name);
            if (!File.Exists(it.FilePath))
            {
                log($"[!] ({i + 1}/{sel.Count}) 镜像不存在，跳过: {it.FilePath}");
                progress(i + 1, sel.Count, it.Name);
                continue;
            }
            // 分块写：-secpersend 控制每次写入的扇区数，避免串口大块传输卡死
            var chunk = Math.Max(1, Math.Min(it.NumSectors, 1024));
            var args = $"-p {comPort} -m fill -f \"{it.FilePath}\" -secsize {it.FlashSectorSize} " +
                       $"-lunnum {it.PhysicalPartition} -startsec {it.StartSector} -secnum {it.NumSectors} " +
                       $"-secpersend {chunk}";
            Run(exe, args, MakeWorkDir(), 1800000, ct);
            ok++;
            log($"[+] ({i + 1}/{sel.Count}) 已刷入 {it.Name} ← {Path.GetFileName(it.FilePath)}");
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 刷入完成：{ok} 个分区");
    }

    /// <summary>擦除选中的分区（逐分区执行，实时进度）。</summary>
    public static void EraseSelected(string comPort, IReadOnlyList<EdlPartitionItem> items,
        Action<int, int, string> progress, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) { log("[!] 缺少 fh_loader.exe"); return; }
        var sel = items.Where(i => i.IsSelected).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选分区"); return; }
        log($"[EDL] 串口擦除 {sel.Count} 个分区…");

        for (var i = 0; i < sel.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var it = sel[i];
            progress(i, sel.Count, it.Name);
            var work = MakeWorkDir();
            var xml = Path.Combine(work, "erase_one.xml");
            File.WriteAllText(xml,
                $"<?xml version=\"1.0\" ?><data><erase SECTOR_SIZE_IN_BYTES=\"{it.FlashSectorSize}\" " +
                $"physical_partition_number=\"{it.PhysicalPartition}\" start_sector=\"{it.StartSector}\" " +
                $"num_partition_sectors=\"{it.NumSectors}\"/></data>",
                new UTF8Encoding(false));
            Run(exe,
                $"--port=\\\\.\\{comPort} --memoryname=ufs --zlpawarehost=1 --noprompt --sendxml=\"{xml}\"",
                work, 600000, ct);
            log($"[+] ({i + 1}/{sel.Count}) 已擦除 {it.Name}");
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 擦除完成：{sel.Count} 个分区");
    }

    /// <summary>
    /// 按目标复位设备（串口发 &lt;power DelayInSeconds="1" value="..."/&gt;）：
    /// reset=系统，reset_to_edl=回到 EDL，off=关机。（与刷机匣一致；EDL 无法直接进 fastboot/recovery）
    /// </summary>
    public static void Reboot(string comPort, string mode, Action<string> log, CancellationToken ct = default)
    {
        // reset / off：用官方 fh_loader（会正确按扇区对齐打包，qcedlcmdhelper 之前因包长非 4096 倍数被拒）
        if (mode is "reset" or "off")
        {
            var fh = Path.Combine(ToolDir, "fh_loader.exe");
            if (!File.Exists(fh)) { log("[!] 缺少 fh_loader.exe"); return; }
            log($"[EDL] 发送 power {mode} …");
            Run(fh,
                $"--port=\\\\.\\{comPort} --memoryname=ufs --zlpawarehost=1 --noprompt --power={mode},1",
                MakeWorkDir(), 25000, ct);
            log($"[+] 已发送重启命令（{mode}）");
            return;
        }

        // reset_to_edl 等 fh_loader 不支持，退回 qcedlcmdhelper
        var exe = Path.Combine(ToolDir, "qcedlcmdhelper.exe");
        if (!File.Exists(exe)) { log($"[!] 缺少 qcedlcmdhelper.exe"); return; }
        var work = MakeWorkDir();
        var xml = Path.Combine(work, "power.xml");
        File.WriteAllText(xml,
            $"<?xml version=\"1.0\" ?><data><power DelayInSeconds=\"1\" value=\"{mode}\"/></data>",
            new UTF8Encoding(false));
        log($"[EDL] 发送 power {mode} …");
        Run(exe, $"-p {comPort} -m xml -f \"{xml}\"", work, 20000, ct);
        log($"[+] 已发送重启命令（{mode}）");
    }

    /// <summary>解析单个 LUN 的 GPT（4096 字节逻辑块，头在 LBA1）。</summary>
    private static List<EdlPartitionItem> ParseGptLun(string path, int lun)
    {
        var list = new List<EdlPartitionItem>();
        var d = File.ReadAllBytes(path);
        var baseOff = FindEfiPart(d);
        if (baseOff < 0) return list;

        var entryLba = BitConverter.ToUInt64(d, baseOff + 72);
        var num = BitConverter.ToUInt32(d, baseOff + 80);
        var esz = BitConverter.ToUInt32(d, baseOff + 84);
        if (esz < 128 || num == 0 || num > 4096) return list;

        var entOff = (long)entryLba * 4096; // 4096B 扇区
        for (var i = 0; i < num; i++)
        {
            var off = entOff + i * esz;
            if (off + 128 > d.Length) break;
            var allZero = true;
            for (var k = 0; k < 16; k++) if (d[off + k] != 0) { allZero = false; break; }
            if (allZero) continue;

            var first = (long)BitConverter.ToUInt64(d, (int)off + 32);
            var last = (long)BitConverter.ToUInt64(d, (int)off + 40);
            var name = Encoding.Unicode.GetString(d, (int)off + 56, 72).TrimEnd('\0', ' ');
            var sizeBytes = (last - first + 1) * 4096;

            list.Add(new EdlPartitionItem
            {
                Name = name,
                PhysicalPartition = lun,
                FirstLba = first,
                LastLba = last,
                StartSector = first,          // 4096B 扇区，直接可用
                NumSectors = last - first + 1,
                FlashSectorSize = 4096,
                SizeBytes = sizeBytes,
                IsSelected = false,
                Source = "gpt",
            });
        }
        return list;
    }

    private static int FindEfiPart(byte[] d)
    {
        for (var i = 0; i + 8 <= d.Length; i += 8)
            if (d[i] == (byte)'E' && d[i + 1] == (byte)'F' && d[i + 2] == (byte)'I' && d[i + 3] == (byte)' ' &&
                d[i + 4] == (byte)'P' && d[i + 5] == (byte)'A' && d[i + 6] == (byte)'R' && d[i + 7] == (byte)'T')
                return i;
        return -1;
    }

    private static string MakeWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "taocat_qdl_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>清理可能残留、占着串口的 qdl 工具进程。</summary>
    public static void KillStrayTools()
    {
        foreach (var name in new[] { "fh_loader", "qcedlcmdhelper", "QSaharaServer" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(entireProcessTree: true); p.WaitForExit(3000); } catch { }
                finally { try { p.Dispose(); } catch { } }
            }
        }
    }

    private static string Run(string exe, string args, string workDir, int timeoutMs, CancellationToken ct)
    {
        KillStrayTools(); // 先清掉上次可能卡住/残留、占着串口的工具进程
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var p = Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();

        var exited = false;
        try { exited = p.WaitForExit(timeoutMs); } catch { }
        if (!exited)
        {
            // 超时：强杀整个进程树（否则会残留、占住 COM 口导致后续命令卡死）
            try { p.Kill(entireProcessTree: true); } catch { }
            try { p.WaitForExit(8000); } catch { }
        }

        var text = "";
        try
        {
            if (Task.WaitAll(new Task[] { outTask, errTask }, 6000))
                text = outTask.Result + "\n" + errTask.Result;
            else
                text = "(进程未在超时内结束，已强制终止)";
        }
        catch { }
        try
        {
            var tail = text.Length > 4000 ? text[^4000..] : text;
            EncryptedLogger.Log("INFO", "EDL-COM", $"cmd={exe} {args}\n--- 输出 ---\n{tail}");
        }
        catch { }
        return text;
    }
}
