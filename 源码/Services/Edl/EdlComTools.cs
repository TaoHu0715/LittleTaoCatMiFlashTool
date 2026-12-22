using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services.Edl;

/// <summary>字库/设备信息（类型/厂商/型号/容量/序列号/物理分区数）。</summary>
public sealed record EdlStorageInfo(string Type, string Vendor, string Model, long TotalBytes,
    string Serial = "", int PhysicalPartitions = 0, int SectorSize = 0)
{
    public string Display => $"{Type}" + (string.IsNullOrEmpty(Vendor) ? "" : $" · {Vendor}") +
                             (string.IsNullOrEmpty(Model) ? "" : $" {Model}");
}

/// <summary>
/// 走高通 QDLoader 串口驱动（qcusbser，COM 口）的 EDL 读取。
/// 先确认 Sahara/Firehose 状态，再用 fh_loader 读写字库/分区，免装 WinUSB（Zadig）。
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
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, PNPDeviceID FROM Win32_PnPEntity");
        using var devices = searcher.Get();
        // If WMI fails, report a query failure instead of treating it as a disconnect during a transfer.
        foreach (ManagementBaseObject device in devices)
        {
            using (device)
            {
                var pnp = device["PNPDeviceID"] as string ?? "";
                if (!IsEdlPnpId(pnp)) continue;
                // 名称形如 "Qualcomm HS-USB QDLoader 9008 (COM10)"；缺驱动时通常没有 COM 后缀
                //（如 "QUSB_BULK_CID:xxxx" 或"未知设备"）
                var name = device["Name"] as string ?? "Qualcomm 9008";
                var m = Regex.Match(name, @"\((COM\d+)\)", RegexOptions.IgnoreCase);
                list.Add(m.Success
                    ? new EdlDeviceInfo { ComPort = m.Groups[1].Value }
                    : new EdlDeviceInfo { NeedsDriver = true });
            }
        }
        return list;
    }

    private static bool IsEdlPnpId(string pnpId) =>
        pnpId.Contains("VID_05C6&PID_9008", StringComparison.OrdinalIgnoreCase) ||
        pnpId.Contains("VID_05C6&PID_9006", StringComparison.OrdinalIgnoreCase) ||
        pnpId.Contains("VID_05C6&PID_900E", StringComparison.OrdinalIgnoreCase);

    /// <summary>每次确认当前协议状态，已有 Firehose 时复用；只有收到 Sahara hello 才下发引导。</summary>
    public static void LoadProgrammer(string comPort, string programmer, Action<string> log,
        CancellationToken ct = default, string memoryName = "ufs")
    {
        ct.ThrowIfCancellationRequested();
        var probe = EdlSerialProbe.ProbeConnection(comPort, programmer, log, ct, memoryName, readStorageInfo: false);
        if (!probe.FirehoseReady)
            throw new IOException($"串口 {comPort} 已打开，但设备未确认可接收 Firehose 命令。请检查引导文件，必要时重新进入 9008。");
    }

    /// <summary>firehose configure 握手：设置 MaxPayloadSizeToTargetInBytes / AlwaysValidate / SkipStorageInit。
    /// 必须在首次读写操作前调用，否则大包传输和校验策略全靠工具默认值。</summary>
    public static void ConfigureFirehose(string comPort, string memoryName, int sectorSize,
        Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) return;
        var work = MakeWorkDir();
        try
        {
            var xml = Path.Combine(work, "configure.xml");
            File.WriteAllText(xml,
                "<?xml version=\"1.0\" ?><data>" +
                "<configure MemoryName=\"" + memoryName + "\" " +
                "MaxPayloadSizeToTargetInBytes=\"" + EdlFirehoseCommand.MaxPayloadBytes + "\" " +
                "AlwaysValidate=\"0\" " +
                "SkipStorageInit=\"0\" " +
                "SECTOR_SIZE_IN_BYTES=\"" + sectorSize + "\"/>" +
                "</data>",
                new UTF8Encoding(false));
            var output = Run(exe,
                EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) + $" --configure",
                work, 30000, ct);
            if (EdlToolOutput.FindFailureLine(output) is { } failure)
                throw new IOException("fh_loader 拒绝了 Firehose configure：" + failure);
            log("[EDL] firehose configure 完成");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log($"[!] firehose configure 失败: {ex.Message}"); }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    private static void ConfigureFirehoseForOperation(string comPort, string memoryName, int sectorSize,
        Action<string> log, CancellationToken ct)
    {
        if (sectorSize <= 0) throw new IOException($"无效的 Firehose 扇区大小：{sectorSize}");
        ConfigureFirehose(comPort, memoryName, sectorSize, log, ct);
    }

    /// <summary>把一段镜像写入指定位置（fh_loader --sendxml program）。失败即抛异常。超时按数据量估算。</summary>
    public static void WriteImage(string comPort, string imagePath, int lun, long startSector,
        long numSectors, int sectorSize, string memoryName, Action<string> log, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        ConfigureFirehoseForOperation(comPort, memoryName, sectorSize, log, ct);
        // sparse 镜像自动展开
        if (EdlFlasher.IsSparseImage(imagePath))
        {
            log("[EDL] 检测到 sparse 镜像，展开中…");
            var expanded = EdlFlasher.ExpandSparse(imagePath, log);
            if (expanded is not null) imagePath = expanded;
            else throw new IOException($"sparse 镜像展开失败: {Path.GetFileName(imagePath)}");
        }
        // XML 放自己的临时目录，--search_path 指向镜像所在目录（fh_loader 按 filename 找镜像）
        var work = MakeWorkDir();
        try
        {
            var xml = Path.Combine(work, "program_one.xml");
            File.WriteAllText(xml,
                $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
                $"filename=\"{Path.GetFileName(imagePath)}\" physical_partition_number=\"{lun}\" " +
                $"start_sector=\"{startSector}\" num_partition_sectors=\"{numSectors}\"/></data>",
                new UTF8Encoding(false));
            // 超时按数据量估算（约 1MB/s 串口速率 + 2 分钟余量），下限 5 分钟、上限 60 分钟
            var bytes = (double)numSectors * sectorSize;
            var timeoutMs = Math.Clamp((int)(bytes / (1024 * 1024)) * 1000 + 120_000, 300_000, 3_600_000);
            RunChecked(exe,
                EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) + " " +
                $"--sendxml=\"{xml}\" --search_path=\"{Path.GetDirectoryName(imagePath)}\"",
                work, timeoutMs, ct, $"写入镜像 {Path.GetFileName(imagePath)}");
        }
        finally { try { Directory.Delete(work, true); } catch { } } // 抛异常也要清，否则每次失败漏一个临时目录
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

    /// <summary>回读选中的分区到本地目录（逐分区执行，实时进度）。工具失败时停止，避免继续使用未确认的会话。
    /// 回读进度是真数据：fh_loader 把读出的数据写到工作目录文件，轮询文件大小即真实字节，
    /// 除以分区期望容量得真百分比，相邻两次的差 ÷ 间隔 = 真速度。</summary>
    public static async Task ReadSelected(string comPort, IReadOnlyList<EdlPartitionItem> items, string outDir,
        Action<int, int, string> progress, Action<string> log, string memoryName, CancellationToken ct = default,
        Action<int, int, string, double>? live = null, bool generateXml = true)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        var sel = items.Where(i => i.IsSelected).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选分区"); return; }
        RequireAbsoluteSectors(sel);

        string Safe(string n) => new string(n.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        Directory.CreateDirectory(outDir);
        log($"[EDL] 回读 {sel.Count} 个分区 → {outDir}");
        ConfigureFirehoseForOperation(comPort, memoryName,
            sel.Select(item => item.FlashSectorSize).FirstOrDefault(size => size > 0), log, ct);

        var ok = 0;
        var readbackEntries = new List<(string FileName, string Label, int PhysicalPartition,
            long StartSector, long NumSectors, int SectorSize)>();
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
                var src = Path.Combine(work, $"{Safe(it.Name)}.img");
                var expectBytes = checked(it.NumSectors * (long)it.FlashSectorSize);
                if (expectBytes <= 0) throw new IOException($"分区 {it.Name} 容量无效，已中止回读");
                var timeoutMs = (int)Math.Clamp(expectBytes / (1024 * 1024) * 1000 + 120_000, 300_000, 3_600_000);
                var lastLen = 0L;
                var lastTs = Stopwatch.GetTimestamp();
                var speed = 0.0;
                void ReportReadProgress()
                {
                    var len = File.Exists(src) ? new FileInfo(src).Length : 0;
                    var dt = (Stopwatch.GetTimestamp() - lastTs) / (double)Stopwatch.Frequency;
                    if (dt >= 0.4 && len > lastLen) { speed = (len - lastLen) / dt; lastLen = len; lastTs = Stopwatch.GetTimestamp(); }
                    var pct = Math.Min(99.9, len * 100.0 / expectBytes);
                    live?.Invoke(i, sel.Count,
                        $"{it.Name} {EdlPartitionItem.Fmt(len)} / {EdlPartitionItem.Fmt(expectBytes)} · {FmtRate(speed)}", pct);
                }
                var args = EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) + " " +
                           $"--convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"";
                var (output, exitCode) = await RunStreamAsync(exe, args, work, timeoutMs, ct,
                    liveLog: log, livePct: null, liveProgress: ReportReadProgress).ConfigureAwait(false);
                if (exitCode != 0 || string.IsNullOrWhiteSpace(output) || OutputIndicatesFailure(output))
                    throw new IOException($"回读 {it.Name} 失败（退出码 {exitCode}）：{FirstFailureLine(output)}");
                // 回读完整性：字节数不足 num_partition_sectors × 扇区大小 = 被超时截断，
                // 只按「>0 字节」判断会把不完整镜像当成功导出（多于期望值可能是工具对齐填充，放行）。
                var expectBytes2 = (long)it.NumSectors * it.FlashSectorSize;
                var len2 = File.Exists(src) ? new FileInfo(src).Length : 0;
                if (len2 >= expectBytes2 && len2 > 0)
                {
                    if (len2 > expectBytes2)
                        log($"[*] ({i + 1}/{sel.Count}) {it.Name} 回读 {len2 / 1024} KB（分区 {expectBytes2 / 1024} KB，含对齐填充）");
                    var fileName = $"{Safe(it.Name)}.img";
                    try
                    {
                        File.Copy(src, Path.Combine(outDir, fileName), true);
                        readbackEntries.Add((fileName, it.Name, it.PhysicalPartition,
                            it.StartSector, it.NumSectors, it.FlashSectorSize));
                        ok++;
                        log($"[+] ({i + 1}/{sel.Count}) {it.Name}.img ({len2 / 1024} KB)");
                    }
                    catch (Exception e) { throw new IOException($"保存回读镜像 {it.Name} 失败：{e.Message}", e); }
                }
                else
                    throw new IOException($"{it.Name} 回读不完整（期望 {expectBytes2} 字节，实际 {len2} 字节），已停止回读");
            }
            finally { try { Directory.Delete(work, true); } catch { } }
            progress(i + 1, sel.Count, it.Name);
        }
        if (generateXml && readbackEntries.Count > 0)
        {
            try
            {
                var xmlFiles = EdlReadbackXml.Write(outDir, readbackEntries);
                log($"[+] 已生成回读分区表：{string.Join("、", xmlFiles.Select(Path.GetFileName))}");
            }
            catch (Exception ex)
            {
                throw new IOException($"回读分区表生成失败：{ex.Message}", ex);
            }
        }
        log($"[+] 回读完成：{ok}/{sel.Count} 个分区 → {outDir}");
    }

    /// <summary>读取字库信息；已确认 Firehose 后，即使型号缺失也不得重新发起 Sahara。</summary>
    public static EdlStorageInfo? ReadStorageInfo(string comPort, string memoryName, string? programmer,
        Action<string> log, CancellationToken ct = default)
    {
        var probe = EdlSerialProbe.ProbeConnection(comPort, programmer, log, ct, memoryName);
        if (!probe.FirehoseReady)
            throw new IOException("未收到完整 firehose 响应，无法安全读取设备信息。");
        var info = probe.Info;
        if (info is not null && info.SectorSize > 0 && info.PhysicalPartitions > 0) return info;

        log("[*] firehose 会话已确认，补读 fh_loader 字库几何信息…");
        var extra = ReadStorageInfoViaFhLoader(comPort, memoryName, log, ct);
        if (extra is null) return info;
        if (info is null) return extra;
        return new EdlStorageInfo(extra.Type != "未知" ? extra.Type : info.Type,
            extra.Vendor.Length > 0 ? extra.Vendor : info.Vendor,
            extra.Model.Length > 0 ? extra.Model : info.Model,
            extra.TotalBytes > 0 ? extra.TotalBytes : info.TotalBytes,
            extra.Serial.Length > 0 ? extra.Serial : info.Serial,
            extra.PhysicalPartitions > 0 ? extra.PhysicalPartitions : info.PhysicalPartitions,
            extra.SectorSize > 0 ? extra.SectorSize : info.SectorSize);
    }

    /// <summary>读字库信息（fh_loader --getstorageinfo，老路径：要求设备已在 firehose）。</summary>
    private static EdlStorageInfo? ReadStorageInfoViaFhLoader(string comPort, string memoryName,
        Action<string> log, CancellationToken ct = default)
    {
        var fh = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(fh)) { log("[!] 缺少 fh_loader.exe"); return null; }
        var work = MakeWorkDir();
        try
        {
            var json = Path.Combine(work, "si.json");
            var output = Run(fh, EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) +
                $" --getstorageinfo=\"{json}\"", work, 60000, ct);
            if (File.Exists(json)) output += "\n" + File.ReadAllText(json);
            if (string.IsNullOrWhiteSpace(output) || OutputIndicatesFailure(output))
            {
                log($"[!] 补读字库信息未成功：{FirstFailureLine(output)}");
                return null;
            }
            var info = EdlStorageInfoParser.Parse(output);
            log($"[EDL] 字库: type={info.Type} vendor={info.Vendor} model={info.Model} " +
                $"容量={info.TotalBytes} bytes sector={info.SectorSize} LUN={info.PhysicalPartitions}");
            return info;
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    /// <summary>逐 LUN 读取并校验 GPT，按真实逻辑扇区和条目数组计算容量。</summary>
    public static List<EdlPartitionItem> ReadGpt(string comPort, string memoryName, int sectorSize,
        Action<string> log, CancellationToken ct = default, int maxLun = 8)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        if (sectorSize < 512 || sectorSize > 65536 || (sectorSize & (sectorSize - 1)) != 0)
            throw new IOException($"无效的逻辑扇区大小：{sectorSize}");
        maxLun = Math.Clamp(maxLun, 1, 8);
        const long maxPrimaryBytes = 32L * 1024 * 1024;
        var work = MakeWorkDir();
        var result = new List<EdlPartitionItem>();
        try
        {
            byte[]? ReadRegion(int lun, long start, long count, int bytesPerSector, string name, bool optionalLun = false)
            {
                ct.ThrowIfCancellationRequested();
                var xml = Path.Combine(work, name + ".xml");
                var bin = Path.Combine(work, name + ".bin");
                File.WriteAllText(xml,
                    $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{bytesPerSector}\" " +
                    $"filename=\"{name}.bin\" physical_partition_number=\"{lun}\" " +
                    $"start_sector=\"{start}\" num_partition_sectors=\"{count}\"/></data>",
                    new UTF8Encoding(false));
                var output = Run(exe, EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) +
                    $" --convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"", work, 90000, ct);
                if (OutputIndicatesFailure(output))
                {
                    if (optionalLun && (Regex.IsMatch(output,
                        @"Failed to open (?:the )?(?:UFS|eMMC)(?: Device slot \d+)? partition \d+", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(output, @"Failed to open device,\s*type:(?:UFS|eMMC),\s*slot:\d+,\s*lun:\d+\s+error:3\b",
                            RegexOptions.IgnoreCase)))
                    {
                        log($"[EDL] LUN{lun}: 设备未提供此物理分区，跳过");
                        return null;
                    }
                    throw new IOException($"读取 LUN{lun} GPT 失败：{FirstFailureLine(output)}");
                }
                var expected = checked(count * bytesPerSector);
                if (string.IsNullOrWhiteSpace(output) || !File.Exists(bin) || new FileInfo(bin).Length < expected)
                    throw new IOException($"LUN{lun} GPT 回读不完整（期望 {expected} 字节），已停止解析。");
                return File.ReadAllBytes(bin);
            }

            log($"[EDL] 读取分区表：{memoryName} / {sectorSize}B，检查 {maxLun} 个 LUN");
            for (var lun = 0; lun < maxLun; lun++)
            {
                var data = ReadRegion(lun, 0, 128, sectorSize, $"lun{lun}_head", optionalLun: true);
                if (data is null) continue;
                var required = EdlGptGeometry.GetRequiredPrimaryBytes(data, sectorSize);
                if (required is null)
                {
                    log($"[EDL] LUN{lun}: 未发现主 GPT，继续检查后续 LUN");
                    continue;
                }
                if (required > maxPrimaryBytes)
                    throw new IOException($"LUN{lun} GPT 请求范围异常（{required} 字节），已停止读取。");
                if (required > data.LongLength)
                {
                    var count = checked((required.Value + sectorSize - 1) / sectorSize);
                    data = ReadRegion(lun, 0, count, sectorSize, $"lun{lun}_full")!;
                }
                EdlGptLayout layout;
                try
                {
                    layout = EdlGptGeometry.Parse(data, sectorSize)!;
                }
                catch (InvalidDataException ex) when (ex.Message.Contains("分区范围无效", StringComparison.Ordinal))
                {
                    // Some UFS firmware leaves stale vendor entries beyond the current
                    // usable range while keeping the GPT header/array CRC valid. Keep
                    // the trusted entries and make the skipped slot visible in logs.
                    log($"[!] LUN{lun}: 发现越界 GPT 条目，忽略无效条目后继续：{ex.Message}");
                    layout = EdlGptGeometry.Parse(data, sectorSize, skipInvalidEntries: true)!;
                    if (layout.Partitions.Count == 0)
                        throw;
                }
                (long StartSector, long NumSectors)? backup = null;
                var backupHeader = ReadRegion(lun, layout.BackupLba, 1, layout.SectorSize, $"lun{lun}_backup_header")!;
                try
                {
                    backup = EdlGptGeometry.GetBackupRegion(data, backupHeader, layout.SectorSize);
                }
                catch (InvalidDataException ex)
                {
                    log($"[!] LUN{lun}: 备份 GPT 头无效，不提供推测的备份表读写范围：{ex.Message}");
                }
                var parts = CreateGptItems(layout, lun, backup);
                result.AddRange(parts);
                log($"[EDL] LUN{lun}: {parts.Count} 个分区，实际扇区 {layout.SectorSize}B");
                foreach (var part in parts)
                    log($"[EDL] LUN{lun}/{part.Name}: start={part.StartSector} sectors={part.NumSectors} " +
                        $"sector={part.FlashSectorSize} bytes={part.SizeBytes}");
            }
        }
        finally { try { Directory.Delete(work, true); } catch { } }
        if (result.Count == 0) throw new IOException("未读到通过完整性校验的 GPT 分区表。");
        log($"[+] 共读取 {result.Count} 个分区（{result.Select(p => p.PhysicalPartition).Distinct().Count()} 个 LUN）");
        return result;
    }

    /// <summary>刷入选中的分区（逐分区执行 + 分块写入，实时进度）。任一分区失败立即抛异常停止。
    /// 返回实际刷入的分区数（跳过的不计），供调用方如实汇报，杜绝“全部跳过也报完成”。
    /// live = (已完成分区数, 总数, 当前分区名, 当前分区百分比, 当前已写字节, 当前分区总字节, 当前速度字节/秒)。
    /// 工具没有百分比且无法从输出文件获得字节时，百分比和速度为 -1，不伪造传输数据。</summary>
    public static async Task<int> FlashSelected(string comPort, IReadOnlyList<EdlPartitionItem> items, string imageDir,
        Action<int, int, string> progress, Action<string> log, CancellationToken ct = default,
        Action<int, int, string, double, long, long, double>? live = null, string memoryName = "ufs")
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        var sel = items.Where(i => i.IsSelected && i.HasFile).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选可刷的分区（需有匹配镜像）"); return 0; }
        if (sel.FirstOrDefault(i => i.FileSectorOffset != 0) is { } slice)
            throw new IOException($"分区 {slice.Name} 使用镜像内偏移 file_sector_offset，当前版本尚未支持从镜像中间刷写");
        log($"[EDL] 串口刷入 {sel.Count} 个分区…");
        ConfigureFirehoseForOperation(comPort, memoryName,
            sel.Select(item => item.FlashSectorSize).FirstOrDefault(size => size > 0), log, ct);

        var ok = 0;
        for (var i = 0; i < sel.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var it = sel[i];
            progress(i, sel.Count, it.Name);
            var imagePath = it.FilePath!;
            if (!File.Exists(imagePath))
            {
                log($"[!] ({i + 1}/{sel.Count}) 镜像不存在，跳过: {imagePath}");
                progress(i + 1, sel.Count, it.Name);
                continue;
            }
            if (EdlFlasher.IsSparseImage(imagePath))
            {
                log($"[EDL] {it.Name} 是 sparse 镜像，展开中…");
                var expanded = EdlFlasher.ExpandSparse(imagePath, log);
                if (expanded is not null) imagePath = expanded;
                else throw new IOException($"sparse 镜像展开失败: {Path.GetFileName(imagePath)}，拒绝把 sparse 原文件当 raw 写入");
            }

            var fileLen = new FileInfo(imagePath).Length;
            var isSparse = EdlFlasher.IsSparseImage(imagePath);
            var isGptCapacity = it.Source == "gpt";
            var partitionCapacitySectors = it.NumSectors;
            var numSectors = partitionCapacitySectors;
            if (isGptCapacity)
            {
                numSectors = EdlImageGeometry.ResolveProgramSectors(
                    fileLen, it.FlashSectorSize);
            }
            else if (numSectors <= 0)
            {
                numSectors = EdlImageGeometry.ResolveDynamicSectors(isSparse, fileLen, it.FlashSectorSize, imagePath);
            }
            if (numSectors <= 0)
                throw new IOException($"分区 {it.Name} 容量未知，拒绝按零扇区写入");
            var allowedBytes = checked((isGptCapacity ? partitionCapacitySectors : numSectors) * (long)it.FlashSectorSize);
            if (fileLen > allowedBytes && !isSparse)
                log($"[!] 镜像 {Path.GetFileName(imagePath)}（{EdlPartitionItem.Fmt(fileLen)}）大于分区 {it.Name} 可写容量（{EdlPartitionItem.Fmt(allowedBytes)}）；仍按镜像长度继续刷写，可能覆盖相邻分区");

            log(isGptCapacity
                ? $"[EDL] {it.Name}：镜像写入 {numSectors} 扇区（{EdlPartitionItem.Fmt(checked(numSectors * (long)it.FlashSectorSize))}），GPT 分区容量 {partitionCapacitySectors} 扇区（{EdlPartitionItem.Fmt(allowedBytes)}）"
                : $"[EDL] {it.Name}：Firehose 写入范围 {numSectors} 扇区（{EdlPartitionItem.Fmt(allowedBytes)}）");

            var timeoutMs = Math.Clamp((int)(fileLen / (1024 * 1024)) * 1000 + 120_000, 300_000, 3_600_000);
            var work = MakeWorkDir();
            try
            {
                var xml = Path.Combine(work, "program_one.xml");
                var transferChunk = EdlImageGeometry.ResolveTransferChunkSectors(
                    EdlFirehoseCommand.MaxTransferChunkBytes, it.FlashSectorSize);
                var transferCount = EdlImageGeometry.TransferChunkCount(numSectors, transferChunk);
                var entries = new List<(string FileName, int Lun, string StartSector, long Sectors, int SectorSize, long FileSectorOffset)>();
                var entryStart = it.StartSector;
                var entryRemaining = numSectors;
                while (entryRemaining > 0)
                {
                    var entrySectors = Math.Min(entryRemaining, transferChunk);
                    entries.Add((Path.GetFileName(imagePath), it.PhysicalPartition,
                        entryStart.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        entrySectors, it.FlashSectorSize, checked(numSectors - entryRemaining)));
                    entryStart = checked(entryStart + entrySectors);
                    entryRemaining -= entrySectors;
                }
                File.WriteAllText(xml, EdlFirehoseCommand.BuildProgramXml(entries), new UTF8Encoding(false));
                log($"[EDL] 单进程连续写入 {it.Name}：{transferCount} 个有界 <program> 条目，每条最多 {transferChunk * it.FlashSectorSize / 1024} KiB");

                var confirmedBytes = 0L;
                var totalBytes = checked(numSectors * (long)it.FlashSectorSize);
                var speedBytesPerSecond = -1.0;
                var transferStarted = Stopwatch.GetTimestamp();
                var lastReportedBytes = 0L;
                var lastReportedAt = transferStarted;
                void ReportLive(bool finished = false)
                {
                    var pct = EdlProgressMath.PercentAtBytes(confirmedBytes, totalBytes, finished);
                    live?.Invoke(i, sel.Count, it.Name, pct, confirmedBytes, totalBytes, speedBytesPerSecond);
                }

                log($"[EDL] 当前分区 {it.Name}，请求 payload {EdlFirehoseCommand.MaxPayloadBytes / 1024} KiB；单个 fh_loader 进程连续处理 {transferCount} 个有界条目");
                var args = EdlFirehoseCommand.BuildProgramArguments(
                    comPort, memoryName, xml, Path.GetDirectoryName(imagePath)!);
                var (output, exitCode) = await RunStreamAsync(exe, args, work, timeoutMs, ct,
                    liveLog: log,
                    livePct: pct =>
                    {
                        // --showpercentagecomplete is the only trustworthy
                        // in-flight signal exposed by this fh_loader build.
                        var bytes = EdlProgressMath.BytesAtPercent(pct, totalBytes);
                        if (bytes < 0 || bytes < confirmedBytes) return;
                        var now = Stopwatch.GetTimestamp();
                        var dt = (now - lastReportedAt) / (double)Stopwatch.Frequency;
                        if (dt >= 0.25 && bytes > lastReportedBytes)
                        {
                            speedBytesPerSecond = (bytes - lastReportedBytes) / dt;
                            lastReportedBytes = bytes;
                            lastReportedAt = now;
                        }
                        confirmedBytes = bytes;
                        ReportLive();
                    },
                    liveProgress: null);
                EdlToolOutput.RequireWriteCompletion($"刷入 {it.Name}", output, exitCode);
                var transferElapsed = (Stopwatch.GetTimestamp() - transferStarted) / (double)Stopwatch.Frequency;
                speedBytesPerSecond = EdlProgressMath.BytesPerSecond(0, totalBytes, transferElapsed);
                confirmedBytes = totalBytes;
                ReportLive(finished: true);
            }
            finally { try { Directory.Delete(work, true); } catch { } }

            ok++;
            log($"[+] ({i + 1}/{sel.Count}) 已刷入 {it.Name} ← {Path.GetFileName(imagePath)}");
            progress(i + 1, sel.Count, it.Name);
        }
        if (ok > 0)
            log($"[+] {ok}/{sel.Count} 个分区写入已确认，{comPort} 的刷写进程已退出");
        else
            log("[!] 本次没有写入分区");
        return ok;
    }


    /// <summary>应用 patch*.xml 修补条目（刷完分区表后修正 GPT 备份表偏移等）。</summary>
    public static void ApplyPatches(string comPort, IReadOnlyList<PatchEntry> patches,
        Action<int, int, string> progress, Action<string> log, string memoryName, CancellationToken ct = default)
    {
        if (patches.Count == 0) return;
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        log($"[EDL] 应用 {patches.Count} 条 patch 修补…");

        for (var i = 0; i < patches.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var p = patches[i];
            progress(i, patches.Count, p.What.Length > 0 ? p.What : $"patch@{p.ByteOffset:X}");
            var work = MakeWorkDir();
            try
            {
                // 把 value（hex 字符串）写成二进制文件
                var valBytes = Convert.FromHexString(p.Value.Replace(" ", ""));
                var img = Path.Combine(work, "patch_val.bin");
                File.WriteAllBytes(img, valBytes);
                var xml = Path.Combine(work, "patch_one.xml");
                // patch 的 start_sector 是绝对扇区号；byte_offset 是分区内字节偏移
                var absSector = p.StartSector + (p.ByteOffset / p.SectorSize);
                var sectorOff = p.ByteOffset % p.SectorSize;
                File.WriteAllText(xml,
                    $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{p.SectorSize}\" " +
                    $"filename=\"patch_val.bin\" physical_partition_number=\"{p.PhysicalPartition}\" " +
                    $"start_sector=\"{absSector}\" num_partition_sectors=\"{(valBytes.Length + p.SectorSize - 1) / p.SectorSize}\"/></data>",
                    new UTF8Encoding(false));
                RunChecked(exe,
                    EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) + " " +
                    $"--sendxml=\"{xml}\" --search_path=\"{work}\"",
                    work, 60000, ct, $"patch {p.What}");
                log($"[+] ({i + 1}/{patches.Count}) patch OK: {p.What}");
            }
            finally { try { Directory.Delete(work, true); } catch { } }
            progress(i + 1, patches.Count, p.What);
        }
        log($"[+] patch 修补完成：{patches.Count} 条");
    }

    /// <summary>写后 SHA256 校验：回读分区数据并与本地镜像比对哈希。</summary>
    public static bool VerifyAfterFlash(string comPort, EdlPartitionItem item,
        Action<string> log, string memoryName, CancellationToken ct = default)
    {
        if (!item.HasFile) return true;
        RequireAbsoluteSectors(new[] { item });
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) return true;
        var work = MakeWorkDir();
        try
        {
            // 回读分区
            var xml = Path.Combine(work, "verify_read.xml");
            File.WriteAllText(xml,
                $"<?xml version=\"1.0\" ?><data><program SECTOR_SIZE_IN_BYTES=\"{item.FlashSectorSize}\" filename=\"verify.bin\" " +
                $"physical_partition_number=\"{item.PhysicalPartition}\" start_sector=\"{item.StartSector}\" " +
                $"num_partition_sectors=\"{item.NumSectors}\"/></data>",
                new UTF8Encoding(false));
            Run(exe,
                EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) + " " +
                $"--convertprogram2read --sendxml=\"{xml}\" --search_path=\"{work}\"",
                work, 300000, ct);

            var readBack = Path.Combine(work, "verify.bin");
            if (!File.Exists(readBack)) { log($"[!] 校验 {item.Name}: 回读文件不存在"); return false; }

            // 计算哈希比对
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var fs1 = File.OpenRead(item.FilePath!);
            var hash1 = sha.ComputeHash(fs1);
            using var fs2 = File.OpenRead(readBack);
            var hash2 = sha.ComputeHash(fs2);
            var match = hash1.SequenceEqual(hash2);
            log(match
                ? $"[+] 校验 {item.Name}: SHA256 一致 ✓"
                : $"[!] 校验 {item.Name}: SHA256 不一致 ✗（本地 {Convert.ToHexString(hash1)[..16]}… 回读 {Convert.ToHexString(hash2)[..16]}…）");
            return match;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log($"[!] 校验 {item.Name} 失败: {ex.Message}"); return false; }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    /// <summary>擦除选中的分区（逐分区执行，实时进度）。失败立即抛异常停止。</summary>
    public static void EraseSelected(string comPort, IReadOnlyList<EdlPartitionItem> items,
        Action<int, int, string> progress, Action<string> log, string memoryName, CancellationToken ct = default)
    {
        var exe = Path.Combine(ToolDir, "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException("缺少 fh_loader.exe");
        var sel = items.Where(i => i.IsSelected).ToList();
        if (sel.Count == 0) { log("[!] 没有勾选分区"); return; }
        RequireAbsoluteSectors(sel);
        log($"[EDL] 串口擦除 {sel.Count} 个分区…");
        ConfigureFirehoseForOperation(comPort, memoryName,
            sel.Select(item => item.FlashSectorSize).FirstOrDefault(size => size > 0), log, ct);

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
                    EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) + $" --sendxml=\"{xml}\"",
                    work, 600000, ct, $"擦除 {it.Name}");
                log($"[+] ({i + 1}/{sel.Count}) 已擦除 {it.Name}");
            }
            finally { try { Directory.Delete(work, true); } catch { } }
            progress(i + 1, sel.Count, it.Name);
        }
        log($"[+] 擦除完成：{sel.Count} 个分区");
    }

    private static void RequireAbsoluteSectors(IEnumerable<EdlPartitionItem> items)
    {
        if (items.FirstOrDefault(i => i.StartSector < 0) is { } relative)
            throw new IOException($"分区 {relative.Name} 使用磁盘末尾相对地址，请先读取设备分区表定位该分区");
    }

    /// <summary>发送 power 命令，并确认目标执行回应或工具的完整成功结果。</summary>
    public static void Reboot(string comPort, string mode, string memoryName, Action<string> log, CancellationToken ct = default)
    {
        if (mode is not ("reset" or "off" or "reset_to_edl"))
            throw new ArgumentException($"不支持的 power 模式：{mode}", nameof(mode));
        var useXml = mode == "reset_to_edl";
        var exe = Path.Combine(ToolDir, useXml ? "qcedlcmdhelper.exe" : "fh_loader.exe");
        if (!File.Exists(exe)) throw new IOException($"缺少 {Path.GetFileName(exe)}");
        var work = MakeWorkDir();
        string output;
        try
        {
            log($"[EDL] 发送 power {mode} …");
            if (useXml)
            {
                var xml = Path.Combine(work, "power.xml");
                File.WriteAllText(xml,
                    $"<?xml version=\"1.0\" ?><data><power DelayInSeconds=\"1\" value=\"{mode}\"/></data>",
                    new UTF8Encoding(false));
                output = Run(exe, $"-p {comPort} -m xml -f \"{xml}\"", work, 20000, ct);
            }
            else
            {
                output = Run(exe, EdlFirehoseCommand.BuildBaseArguments(comPort, memoryName) +
                    $" --power={mode},1", work, 25000, ct);
            }
        }
        finally { try { Directory.Delete(work, true); } catch { } }
        if (!EdlPowerResponse.IsConfirmed(output, allowXmlAck: useXml))
            throw new IOException($"power {mode} 未确认成功：{FirstFailureLine(output)}");
        log($"[+] 设备已确认 power 请求（{mode}）");
    }

    private static List<EdlPartitionItem> CreateGptItems(EdlGptLayout layout, int lun,
        (long StartSector, long NumSectors)? backup)
    {
        EdlPartitionItem Item(string name, long first, long count, string typeGuid = "") => new()
        {
            Name = name,
            PhysicalPartition = lun,
            FirstLba = first,
            LastLba = checked(first + count - 1),
            StartSector = first,
            NumSectors = count,
            FlashSectorSize = layout.SectorSize,
            SizeBytes = checked(count * layout.SectorSize),
            TypeGuid = typeGuid,
            IsSelected = false,
            Source = "gpt",
        };
        var list = new List<EdlPartitionItem> { Item($"gpt_main{lun}", 0, layout.PrimarySectors) };
        if (backup is { } region)
            list.Add(Item($"gpt_backup{lun}", region.StartSector, region.NumSectors));
        list.AddRange(layout.Partitions.Select(p => Item(p.Name, p.FirstLba, p.NumSectors, p.TypeGuid)));
        return list;
    }

    private static string MakeWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "taocat_qdl_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        lock (_workDirsLock) _workDirs.Add(dir);
        return dir;
    }

    /// <summary>给外部模块（如 EdlFlasher.ExpandSparse）用的登记式临时目录，随 CleanupWorkDirs 一起清理。</summary>
    public static string NewWorkDir() => MakeWorkDir();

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


    /// <summary>工具输出里的明确失败特征（fh_loader / qcedlcmdhelper / QSaharaServer）。</summary>
    private static bool OutputIndicatesFailure(string text) => EdlToolOutput.FindFailureLine(text) is not null;

    /// <summary>
    /// 运行 qdl 工具并等待结束。ct 取消时立即杀掉进程树并抛 OperationCanceledException；
    /// 超时同样杀进程树。输出写入加密日志（截尾）。
    /// </summary>
    private static ProcessStartInfo ToolStartInfo(string exe, string args, string workDir) => new()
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

    private static string Run(string exe, string args, string workDir, int timeoutMs, CancellationToken ct)
    {
        LogToolStart(exe, args, timeoutMs);
        var result = EdlProcessRunner.RunAsync(ToolStartInfo(exe, args, workDir),
            TimeSpan.FromMilliseconds(timeoutMs), ct).GetAwaiter().GetResult();
        var text = result.Output;
        if (result.ExitCode != 0) text += $"\n[EDL] 工具退出码={result.ExitCode}";
        try
        {
            var tail = text.Length > 4000 ? text[^4000..] : text;
            EncryptedLogger.Log("INFO", "EDL-COM", $"cmd={exe} {args}\n--- 输出 ---\n{tail}");
        }
        catch { }
        return text;
    }

    /// <summary>运行 fh_loader 写操作并确认完成回执。</summary>
    private static string RunChecked(string exe, string args, string workDir, int timeoutMs,
        CancellationToken ct, string what)
    {
        var text = Run(exe, args, workDir, timeoutMs, ct);
        EdlToolOutput.RequireWriteCompletion(what, text);
        return text;
    }

    private static string FmtRate(double b)
        => b < 0 ? "速度：等待工具进度" : b >= 1024 * 1024 ? $"速度：{b / 1024 / 1024:0.0} MB/s" : $"速度：{b / 1024:0} KB/s";

    private static string FmtLiveBytes(long bytes, long total)
        => bytes < 0 || total < 0 ? "" : $" · {EdlPartitionItem.Fmt(bytes)}/{EdlPartitionItem.Fmt(total)}";

    /// <summary>流式运行 EDL 工具：输出逐行转发，并轮询回调刷新当前进度。</summary>
    private static async Task<(string Output, int ExitCode)> RunStreamAsync(
        string exe, string args, string workDir, int timeoutMs, CancellationToken ct,
        Action<string>? liveLog, Action<double>? livePct, Action? liveProgress = null)
    {
        LogToolStart(exe, args, timeoutMs);
        void OnLine(string line)
        {
            liveLog?.Invoke(line);
            var m = Regex.Match(line, @"(\d{1,3}(?:\.\d+)?)\s*%");
            if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var pct))
                livePct?.Invoke(Math.Min(pct, 100.0));
        }
        var result = await EdlProcessRunner.RunAsync(ToolStartInfo(exe, args, workDir),
            TimeSpan.FromMilliseconds(timeoutMs), ct, OnLine, liveProgress).ConfigureAwait(false);
        try
        {
            var tail = result.Output.Length > 4000 ? result.Output[^4000..] : result.Output;
            EncryptedLogger.Log("INFO", "EDL-COM", $"cmd={exe} {args}\n--- 输出 ---\n{tail}");
        }
        catch { }
        return (result.Output, result.ExitCode);
    }

    private static void LogToolStart(string exe, string args, int timeoutMs)
    {
        try { EncryptedLogger.Log("INFO", "EDL-COM", $"start cmd={exe} {args} timeoutMs={timeoutMs}"); }
        catch { }
    }

    /// <summary>从工具输出里摘出第一条失败行，给用户看。</summary>
    private static string FirstFailureLine(string text) => EdlToolOutput.FindFailureLine(text) ?? "(无详细信息)";
}
