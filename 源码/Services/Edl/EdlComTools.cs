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
    /// 枚举 9008 设备：装了驱动的（QDLoader COM 口）+ 检测到但缺驱动的（无 COM 口，UI 提示安装）。
    /// 读的是实时 PnP 设备树，设备一拔出立刻消失。
    /// 不能用注册表 Enum\USB —— 那是历史记录，设备拔出后 PortName 仍残留，会报出幽灵串口。
    /// ⚠️ 必须查 Win32_PnPEntity 而不是 Win32_SerialPort：实机（dada，QDLoader 驱动）实测
    /// qcusbser 串口只出现在 PnPEntity，Win32_SerialPort 整类为空，用后者永远检测不到设备。
    /// </summary>
    public static List<EdlDeviceInfo> ListEdlDevices()
    {
        var list = new List<EdlDeviceInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity");
            foreach (var o in searcher.Get())
            {
                var pnp = o["PNPDeviceID"] as string ?? "";
                if (!IsEdlPnpId(pnp)) continue;
                // 名称形如 "Qualcomm HS-USB QDLoader 9008 (COM10)"；缺驱动时通常没有 COM 后缀
                //（如 "QUSB_BULK_CID:xxxx" 或"未知设备"）
                var name = o["Name"] as string ?? "Qualcomm 9008";
                var m = Regex.Match(name, @"\((COM\d+)\)", RegexOptions.IgnoreCase);
                list.Add(m.Success
                    ? new EdlDeviceInfo { ComPort = m.Groups[1].Value }
                    : new EdlDeviceInfo { NeedsDriver = true });
            }
        }
        catch { }
        return list;
    }

    private static bool IsEdlPnpId(string pnpId) =>
        pnpId.Contains("VID_05C6&PID_9008", StringComparison.OrdinalIgnoreCase) ||
        pnpId.Contains("VID_05C6&PID_9006", StringComparison.OrdinalIgnoreCase) ||
        pnpId.Contains("VID_05C6&PID_900E", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sahara 加载 programmer 到设备（走 COM）。设备已在 firehose 时会失败，忽略即可。
    /// programmer 为空/文件不存在时直接跳过（firehose 已由别的工具或上次会话加载的场景）。</summary>
    public static void LoadProgrammer(string comPort, string programmer, Action<string> log, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(programmer) || !File.Exists(programmer))
        {
            log("[*] 未选择引导文件：假设设备已在 firehose 模式，跳过引导下发直接尝试");
            return;
        }
        var exe = Path.Combine(ToolDir, "QSaharaServer.exe");
        if (!File.Exists(exe)) { log($"[!] 缺少 QSaharaServer.exe（{exe}）"); return; }
        // image_id=13（SM8750 免授权 programmer），同时映射常见 id 保险
        var arg = $"-p \\\\.\\{comPort} -s 13:\"{programmer}\" -s 14:\"{programmer}\" -s 1:\"{programmer}\"";
        var output = Run(exe, arg, ToolDir, 60000, ct);
        var enteredFirehose = false;
        foreach (var l in output.Split('\n'))
        {
            var t = l.Trim();
            if (t.Length == 0) continue;
            if (t.Contains("FIREHOSE MODE", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("已进入FIREHOSE", StringComparison.OrdinalIgnoreCase))
            {
                enteredFirehose = true;
                break;
            }
        }
        if (enteredFirehose)
        {
            log("[*] 设备已在 firehose 模式（跳过 Sahara 加载）");
            return;
        }
        // Sahara 报错不一定代表「已在 firehose」：programmer 不兼容/损坏、image_id 不对也会报。
        // 这里只能提示风险，真正的可用性由后续命令验证。
        if (output.Contains("Sahara protocol error", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("ERROR:", StringComparison.Ordinal))
            log("[!] Sahara 加载未确认成功（可能已在 firehose，也可能是引导不兼容），继续尝试后续命令…");
        else
            log("[*] Sahara 加载完成");
    }

    /// <summary>把一段镜像写入指定位置（fh_loader --sendxml program）。失败即抛异常。</summary>
    public static void WriteImage(string comPort, string imagePath, int lun, long startSector,
        long numSectors, int sectorSize, string memoryName, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        // XML 放自己的临时目录，--search_path 指向镜像所在目录（fh_loader 按 filename 找镜像）
        var work = MakeWorkDir();
        var xml = Path.Combine(work, "program_one.xml");
        File.WriteAllText(xml,
            $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
            $"filename=\"{Path.GetFileName(imagePath)}\" physical_partition_number=\"{lun}\" " +
            $"start_sector=\"{startSector}\" num_partition_sectors=\"{numSectors}\"/></data>",
            new UTF8Encoding(false));
        RunChecked(exe,
            $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt " +
            $"--sendxml=\"{xml}\" --search_path=\"{Path.GetDirectoryName(imagePath)}\"",
            work, 90000, ct, $"写入镜像 {Path.GetFileName(imagePath)}");
        try { Directory.Delete(work, true); } catch { }
    }

    /// <summary>
    /// EDL 重启到指定模式：reset=系统 / reset_to_edl=EDL / off=关机；
    /// recovery / fastbootd = 写 misc 的 BCB 命令后 reset（对齐刷机匣）。
    /// </summary>
    public static void RebootTo(string comPort, string target, string memoryName, int sectorSize,
        Action<string> log, CancellationToken ct = default)
    {
        if (target is "reset" or "reset_to_edl" or "off")
        {
            Reboot(comPort, target, memoryName, log, ct);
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
        var parts = ReadGpt(comPort, memoryName, sectorSize, log, ct);
        var misc = parts.FirstOrDefault(p => p.Name.Equals("misc", StringComparison.OrdinalIgnoreCase));
        if (misc is null) throw new IOException("分区表里未找到 misc 分区");

        var sector = new byte[misc.FlashSectorSize];
        var cmd = Encoding.ASCII.GetBytes(bcb);
        Array.Copy(cmd, sector, Math.Min(cmd.Length, 32));

        var work = MakeWorkDir();
        var img = Path.Combine(work, "misc.bin");
        File.WriteAllBytes(img, sector);
        try
        {
            WriteImage(comPort, img, misc.PhysicalPartition, misc.StartSector, 1, misc.FlashSectorSize, memoryName, log, ct);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
        log("[EDL] misc BCB 已写入，开始复位…");
        Reboot(comPort, "reset", memoryName, log, ct);
    }

    /// <summary>回读选中的分区到本地目录（逐分区执行，实时进度）。单个分区失败不中断整批。</summary>
    public static void ReadSelected(string comPort, IReadOnlyList<EdlPartitionItem> items, string outDir,
        Action<int, int, string> progress, Action<string> log, string memoryName, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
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
            try
            {
                var xml = Path.Combine(work, "read_one.xml");
                File.WriteAllText(xml,
                    $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{it.FlashSectorSize}\" filename=\"{Safe(it.Name)}.img\" " +
                    $"physical_partition_number=\"{it.PhysicalPartition}\" start_sector=\"{it.StartSector}\" " +
                    $"num_partition_sectors=\"{it.NumSectors}\"/></data>",
                    new UTF8Encoding(false));
                try
                {
                    Run(exe,
                        $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt " +
                        $"--convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"",
                        work, 900000, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { log($"[!] ({i + 1}/{sel.Count}) 回读 {it.Name} 出错: {e.Message}"); }
                var src = Path.Combine(work, $"{Safe(it.Name)}.img");
                if (File.Exists(src) && new FileInfo(src).Length > 0)
                {
                    try { File.Copy(src, Path.Combine(outDir, $"{Safe(it.Name)}.img"), true); ok++; log($"[+] ({i + 1}/{sel.Count}) {it.Name}.img ({new FileInfo(src).Length / 1024} KB)"); }
                    catch (Exception e) { log($"[!] 保存 {it.Name} 失败: {e.Message}"); }
                }
                else log($"[!] ({i + 1}/{sel.Count}) 未读到 {it.Name}");
            }
            finally { try { Directory.Delete(work, true); } catch { } }
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 回读完成：{ok}/{sel.Count} 个分区 → {outDir}");
    }

    /// <summary>读字库信息（fh_loader --getstorageinfo）。</summary>
    public static EdlStorageInfo? ReadStorageInfo(string comPort, string memoryName, Action<string> log, CancellationToken ct = default)
    {
        var fh = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(fh)) { log("[!] 缺少 fh_loader.exe"); return null; }
        var work = MakeWorkDir();
        var output = Run(fh,
            $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt --getstorageinfo={work}\\si.json",
            work, 60000, ct);
        try { Directory.Delete(work, true); } catch { }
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

    /// <summary>读完整分区表（各 LUN 的 GPT）。memoryName + 扇区大小由调用方按设备类型传入；
    /// maxLun 用设备回报的 num_physical（默认 8 兜底）——超读不存在的 LUN 只会刷一屏吓人的报错。</summary>
    public static List<EdlPartitionItem> ReadGpt(string comPort, string memoryName, int sectorSize,
        Action<string> log, CancellationToken ct = default, int maxLun = 8)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) { log($"[!] 缺少 fh_loader.exe"); return new(); }
        maxLun = Math.Clamp(maxLun, 1, 8);

        var work = MakeWorkDir();
        List<EdlPartitionItem> result;
        try
        {
            var xml = Path.Combine(work, "read_luns.xml");
            var sb = new StringBuilder("<?xml version=\"1.0\" ?>\n<data>\n");
            for (var lun = 0; lun < maxLun; lun++)
                sb.Append($"  <program SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" filename=\"lun{lun}_head.bin\" label=\"LUN{lun}\" physical_partition_number=\"{lun}\" start_sector=\"0\" num_partition_sectors=\"128\"/>\n");
            sb.Append("</data>\n");
            File.WriteAllText(xml, sb.ToString());
            log($"[EDL] 读取分区表：{memoryName} / {sectorSize}B 扇区（{maxLun} 个 LUN × 128 扇区）");

            var arg = $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt --convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"";
            Run(exe, arg, work, 90000, ct);

            result = new List<EdlPartitionItem>();
            for (var lun = 0; lun < maxLun; lun++)
            {
                var bin = Path.Combine(work, $"lun{lun}_head.bin");
                if (!File.Exists(bin)) { log($"[EDL] LUN{lun}: 未读到数据（停止）"); break; }
                var len = new FileInfo(bin).Length;
                if (len < sectorSize * 2) { log($"[EDL] LUN{lun}: 数据不足 {len} 字节（停止）"); break; }
                var parts = ParseGptLun(bin, lun, sectorSize);
                if (parts.Count == 0) { log($"[EDL] LUN{lun}: 无有效 GPT（停止）"); break; }
                log($"[EDL] LUN{lun}: {parts.Count} 个分区 ✓（{len / 1024} KB）");
                result.AddRange(parts);
            }
        }
        finally { try { Directory.Delete(work, true); } catch { } }
        log($"[+] 共读取 {result.Count} 个分区（{result.Select(p => p.PhysicalPartition).Distinct().Count()} 个 LUN）");
        return result;
    }

    /// <summary>刷入选中的分区（逐分区执行 + 分块写入，实时进度）。任一分区失败立即抛异常停止。</summary>
    public static void FlashSelected(string comPort, IReadOnlyList<EdlPartitionItem> items, string imageDir,
        Action<int, int, string> progress, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "qcedlcmdhelper.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 qcedlcmdhelper.exe");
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
            // 分块写：-secpersend 控制每次写入的扇区数，避免串口大块传输卡死；
            // 超时按数据量估算（约 1MB/s 串口速率）再留 2 分钟余量，下限 5 分钟
            var bytes = (double)it.NumSectors * it.FlashSectorSize;
            var timeoutMs = Math.Clamp((int)(bytes / (1024 * 1024)) * 1000 + 120_000, 300_000, 3_600_000);
            var chunk = Math.Max(1, Math.Min(it.NumSectors, 1024));
            var args = $"-p {comPort} -m fill -f \"{it.FilePath}\" -secsize {it.FlashSectorSize} " +
                       $"-lunnum {it.PhysicalPartition} -startsec {it.StartSector} -secnum {it.NumSectors} " +
                       $"-secpersend {chunk}";
            try
            {
                RunChecked(exe, args, MakeWorkDir(), timeoutMs, ct, $"刷入 {it.Name}");
            }
            finally { try { CleanupWorkDirs(); } catch { } }
            ok++;
            log($"[+] ({i + 1}/{sel.Count}) 已刷入 {it.Name} ← {Path.GetFileName(it.FilePath)}");
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 刷入完成：{ok} 个分区");
    }

    /// <summary>擦除选中的分区（逐分区执行，实时进度）。失败立即抛异常停止。</summary>
    public static void EraseSelected(string comPort, IReadOnlyList<EdlPartitionItem> items,
        Action<int, int, string> progress, Action<string> log, string memoryName, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        var sel = items.Where(i => i.IsSelected).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选分区"); return; }
        log($"[EDL] 串口擦除 {sel.Count} 个分区…");

        for (var i = 0; i < sel.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var it = sel[i];
            progress(i, sel.Count, it.Name);
            var work = MakeWorkDir();
            try
            {
                var xml = Path.Combine(work, "erase_one.xml");
                File.WriteAllText(xml,
                    $"<?xml version=\"1.0\" ?><data><erase SECTOR_SIZE_IN_BYTES=\"{it.FlashSectorSize}\" " +
                    $"physical_partition_number=\"{it.PhysicalPartition}\" start_sector=\"{it.StartSector}\" " +
                    $"num_partition_sectors=\"{it.NumSectors}\"/></data>",
                    new UTF8Encoding(false));
                RunChecked(exe,
                    $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt --sendxml=\"{xml}\"",
                    work, 600000, ct, $"擦除 {it.Name}");
                log($"[+] ({i + 1}/{sel.Count}) 已擦除 {it.Name}");
            }
            finally { try { Directory.Delete(work, true); } catch { } }
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 擦除完成：{sel.Count} 个分区");
    }

    /// <summary>
    /// 按目标复位设备（串口发 &lt;power DelayInSeconds="1" value="..."/&gt;）：
    /// reset=系统，reset_to_edl=回到 EDL，off=关机。（与刷机匣一致；EDL 无法直接进 fastboot/recovery）
    /// 复位后设备可能立刻掉线，工具报错属正常，因此不做输出校验。
    /// </summary>
    public static void Reboot(string comPort, string mode, string memoryName, Action<string> log, CancellationToken ct = default)
    {
        // reset / off：用官方 fh_loader（会正确按扇区对齐打包，qcedlcmdhelper 之前因包长非 4096 倍数被拒）
        if (mode is "reset" or "off")
        {
            var fh = Path.Combine(ToolDir, "fh_loader.exe");
            if (!File.Exists(fh)) { log("[!] 缺少 fh_loader.exe"); return; }
            log($"[EDL] 发送 power {mode} …");
            var outDir = MakeWorkDir();
            try
            {
                Run(fh,
                    $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt --power={mode},1",
                    outDir, 25000, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 复位后设备掉线导致的工具报错属正常 */ }
            finally { try { Directory.Delete(outDir, true); } catch { } }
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
        try
        {
            Run(exe, $"-p {comPort} -m xml -f \"{xml}\"", work, 20000, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* 复位后设备掉线导致的工具报错属正常 */ }
        finally { try { Directory.Delete(work, true); } catch { } }
        log($"[+] 已发送重启命令（{mode}）");
    }

    /// <summary>解析单个 LUN 的 GPT（头在 LBA1，扇区大小由调用方传入）。</summary>
    private static List<EdlPartitionItem> ParseGptLun(string path, int lun, int sectorSize)
    {
        var list = new List<EdlPartitionItem>();
        var d = File.ReadAllBytes(path);
        // GPT 头规范上固定在 LBA1；找不到再全量扫描兜底（个别固件把头放在别处）
        var baseOff = sectorSize;
        if (baseOff + 8 > d.Length || !IsEfiPartSignature(d, baseOff))
        {
            baseOff = FindEfiPart(d);
            if (baseOff < 0) return list;
        }

        var entryLba = BitConverter.ToUInt64(d, baseOff + 72);
        var num = BitConverter.ToUInt32(d, baseOff + 80);
        var esz = BitConverter.ToUInt32(d, baseOff + 84);
        if (esz < 128 || num == 0 || num > 4096) return list;
        var backupLba = (long)BitConverter.ToUInt64(d, baseOff + 32);

        // 把 GPT 本体也列为两个分区（对齐主流 9008 工具与小米 rawprogram 的同名约定）：
        // gpt_mainN = 起始 6 扇区（保护 MBR + 主表，4096B 扇区即 24KB），
        // gpt_backupN = 末 5 扇区（备份表，20KB，起点 = 头里的 BackupLBA - 4）。
        // 救砖刷分区表用的就是这两个名字（gpt_main0.bin / gpt_backup0.bin）。
        if (backupLba > 5)
        {
            list.Add(new EdlPartitionItem
            {
                Name = $"gpt_backup{lun}",
                PhysicalPartition = lun,
                FirstLba = backupLba - 4,
                LastLba = backupLba,
                StartSector = backupLba - 4,
                NumSectors = 5,
                FlashSectorSize = sectorSize,
                SizeBytes = 5L * sectorSize,
                IsSelected = false,
                Source = "gpt",
            });
        }
        list.Insert(0, new EdlPartitionItem
        {
            Name = $"gpt_main{lun}",
            PhysicalPartition = lun,
            FirstLba = 0,
            LastLba = 5,
            StartSector = 0,
            NumSectors = 6,
            FlashSectorSize = sectorSize,
            SizeBytes = 6L * sectorSize,
            IsSelected = false,
            Source = "gpt",
        });

        var entOff = (long)entryLba * sectorSize;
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
            var sizeBytes = (last - first + 1) * sectorSize;

            list.Add(new EdlPartitionItem
            {
                Name = name,
                PhysicalPartition = lun,
                FirstLba = first,
                LastLba = last,
                StartSector = first,
                NumSectors = last - first + 1,
                FlashSectorSize = sectorSize,
                SizeBytes = sizeBytes,
                IsSelected = false,
                Source = "gpt",
            });
        }
        return list;
    }

    private static bool IsEfiPartSignature(byte[] d, int off) =>
        off + 8 <= d.Length && d[off] == (byte)'E' && d[off + 1] == (byte)'F' && d[off + 2] == (byte)'I' &&
        d[off + 3] == (byte)' ' && d[off + 4] == (byte)'P' && d[off + 5] == (byte)'A' &&
        d[off + 6] == (byte)'R' && d[off + 7] == (byte)'T';

    private static int FindEfiPart(byte[] d)
    {
        for (var i = 0; i + 8 <= d.Length; i += 8)
            if (IsEfiPartSignature(d, i)) return i;
        return -1;
    }

    private static string MakeWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "taocat_qdl_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        lock (_workDirs) _workDirs.Add(dir);
        return dir;
    }

    private static readonly object _workDirsLock = new();
    private static readonly List<string> _workDirs = new();

    /// <summary>删除本次操作登记的全部临时目录（含回读的中间产物），在操作收尾时调用。</summary>
    public static void CleanupWorkDirs()
    {
        string[] dirs;
        lock (_workDirsLock) { dirs = _workDirs.ToArray(); _workDirs.Clear(); }
        foreach (var d in dirs)
        {
            try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// 清理上次应用异常退出（崩溃/强杀）时遗留、仍占着串口的 qdl 工具进程。
    /// 只应在进入 9008 页面时调用一次 —— 正常操作期间绝不能无差别杀：
    /// 用户可能同时开着 QFIL 等其它 Qualcomm 工具，误杀会毁掉别人的操作。
    /// </summary>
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

    /// <summary>工具输出里的明确失败特征（fh_loader / qcedlcmdhelper / QSaharaServer）。</summary>
    private static bool OutputIndicatesFailure(string text) =>
        text.Contains("value=\"NAK\"", StringComparison.OrdinalIgnoreCase)   // firehose XML NAK
        || text.Contains("error=\"", StringComparison.OrdinalIgnoreCase)    // firehose response error 属性
        || text.Contains("ERROR:", StringComparison.Ordinal)                // qdl 工具错误行前缀
        || text.Contains("Function failed", StringComparison.OrdinalIgnoreCase)
        || text.Contains("[EDL] 工具超时", StringComparison.Ordinal);       // Run 内部超时标记

    /// <summary>
    /// 运行 qdl 工具并等待结束。ct 取消时立即杀掉进程树并抛 OperationCanceledException；
    /// 超时同样杀进程树。输出写入加密日志（截尾）。
    /// </summary>
    private static string Run(string exe, string args, string workDir, int timeoutMs, CancellationToken ct)
    {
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
        // 先启动异步读排空输出缓冲，再等退出 —— 否则缓冲写满会把进程卡死到超时
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        bool timedOut = false;
        // 取消/超时都直接杀进程树，保证 COM 口立刻释放
        using (ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } }))
        {
            if (!p.WaitForExit(timeoutMs))
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(8000); } catch { }
            }
        }

        var text = "";
        try
        {
            if (Task.WaitAll(new Task[] { outTask, errTask }, 6000))
                text = outTask.Result + "\n" + errTask.Result;
        }
        catch { }
        if (timedOut) text += "\n[EDL] 工具超时（已强制终止）";
        ct.ThrowIfCancellationRequested();

        try
        {
            var tail = text.Length > 4000 ? text[^4000..] : text;
            EncryptedLogger.Log("INFO", "EDL-COM", $"cmd={exe} {args}\n--- 输出 ---\n{tail}");
        }
        catch { }
        return text;
    }

    /// <summary>运行并校验输出：发现失败特征立即抛 IOException（写操作必须失败即停，杜绝虚假成功）。</summary>
    private static string RunChecked(string exe, string args, string workDir, int timeoutMs,
        CancellationToken ct, string what)
    {
        var text = Run(exe, args, workDir, timeoutMs, ct);
        if (OutputIndicatesFailure(text))
            throw new IOException($"{what} 失败（工具报错）：{FirstFailureLine(text)}");
        return text;
    }

    /// <summary>从工具输出里摘出第一条失败行，给用户看。</summary>
    private static string FirstFailureLine(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0) continue;
            if (l.Contains("value=\"NAK\"", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("error=\"", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("ERROR:", StringComparison.Ordinal) ||
                l.Contains("Function failed", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("[EDL] 工具超时", StringComparison.Ordinal))
                return l.Length > 200 ? l[..200] : l;
        }
        return "(无详细信息)";
    }
}
