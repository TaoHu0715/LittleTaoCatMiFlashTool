using System.Text;
using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

/// <summary>GPT 分区表里的一项。</summary>
public sealed class GptPartition
{
    public int PhysicalPartition { get; init; }
    public string Name { get; init; } = "";
    public long FirstLba { get; init; }
    public long LastLba { get; init; }
    public long SizeBytes { get; init; }
    public string TypeGuid { get; init; } = "";

    public string SizeText => SizeBytes >= 1L << 30
        ? $"{SizeBytes / 1073741824.0:0.##} GB"
        : $"{SizeBytes / 1048576.0:0.##} MB";

    public string LbaText => $"{FirstLba} – {LastLba}";

    public string LunText => PhysicalPartition.ToString();
}

/// <summary>rawprogram*.xml 里的一个分区条目。</summary>
public sealed class RawProgramEntry
{
    public string FileName { get; init; } = "";
    public string Label { get; init; } = "";
    public int PhysicalPartition { get; init; }
    public long StartSector { get; init; }
    public long NumSectors { get; init; }
    public int SectorSize { get; init; } = 4096;
    public bool Sparse { get; init; }
    public long SizeKB { get; init; }
}

/// <summary>EDL 刷机编排：Sahara 下发 loader → Firehose configure → 按 rawprogram 刷分区。</summary>
public sealed class EdlFlasher
{
    public Action<string> Log { get; set; } = _ => { };
    public Action<int, int, string> Progress { get; set; } = (_, _, _) => { };

    /// <summary>在固件目录里找 programmer（prog_firehose*.elf / *.mbn）。</summary>
    public static string? FindProgrammer(string firmwareDir)
    {
        if (!Directory.Exists(firmwareDir)) return null;
        var patterns = new[] { "prog_firehose*.elf", "prog_firehose*.mbn", "prog_firehose*.melf",
                               "*firehose*.elf", "*firehose*.mbn", "*firehose*.melf", "*.melf" };
        foreach (var p in patterns)
        {
            var f = Directory.GetFiles(firmwareDir, p, SearchOption.AllDirectories)
                .OrderByDescending(x => new FileInfo(x).Length).FirstOrDefault();
            if (f is not null) return f;
        }
        return null;
    }

    /// <summary>找 rawprogram*.xml（优先 rawprogram0.xml）。</summary>
    public static string? FindRawProgram(string firmwareDir)
    {
        var all = FindRawPrograms(firmwareDir);
        return all.Count > 0 ? all[0] : null;
    }

    /// <summary>找目录下所有 rawprogram*.xml（多 LUN 固件每个 LUN 一个），按编号排序。</summary>
    public static List<string> FindRawPrograms(string firmwareDir)
    {
        if (!Directory.Exists(firmwareDir)) return new List<string>();
        return Directory.GetFiles(firmwareDir, "rawprogram*.xml", SearchOption.AllDirectories)
            .OrderBy(RawProgramNumber)
            .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int RawProgramNumber(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var digits = new string(stem.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var v) ? v : 999;
    }

    /// <summary>解析 rawprogram XML 的分区条目。</summary>
    public static List<RawProgramEntry> ParseRawProgram(string rawProgramPath)
    {
        var list = new List<RawProgramEntry>();
        var doc = XDocument.Load(rawProgramPath);

        static long L(XElement e, string name, long def = 0)
        {
            var v = e.Attribute(name)?.Value;
            if (string.IsNullOrWhiteSpace(v)) return def;
            v = v.Trim();
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return Convert.ToInt64(v, 16);
            return long.TryParse(v, out var r) ? r : def;
        }

        foreach (var e in doc.Descendants())
        {
            if (!e.Name.LocalName.Equals("program", StringComparison.OrdinalIgnoreCase)) continue;
            var fname = e.Attribute("filename")?.Value?.Trim() ?? "";
            var label = e.Attribute("label")?.Value?.Trim() ?? "";
            // 空文件名的分区也保留（XML 里读到的“其他分区”，即使不刷入也展示）
            if (string.IsNullOrWhiteSpace(fname) && string.IsNullOrWhiteSpace(label)) continue;
            list.Add(new RawProgramEntry
            {
                FileName = fname,
                Label = label,
                PhysicalPartition = (int)L(e, "physical_partition_number"),
                StartSector = L(e, "start_sector"),
                NumSectors = L(e, "num_partition_sectors"),
                SectorSize = (int)L(e, "SECTOR_SIZE_IN_BYTES", 4096),
                Sparse = string.Equals(e.Attribute("sparse")?.Value, "true", StringComparison.OrdinalIgnoreCase),
                SizeKB = L(e, "size_in_KB"),
            });
        }
        return list;
    }

    /// <summary>
    /// 完整刷机。programmerPath=firehose elf，rawProgramPath=rawprogram.xml，imageDir=镜像所在目录。
    /// </summary>
    public async Task FlashAsync(EdlDeviceInfo device, string programmerPath, string rawProgramPath,
        string imageDir, bool resetAfter, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var loader = File.ReadAllBytes(programmerPath);
            Log($"[EDL] 设备: {device.Display}");
            Log($"[EDL] 引导程序: {Path.GetFileName(programmerPath)} ({loader.Length / 1024} KB)");

            using var dev = new WinUsbDevice();
            dev.Open(device.Path);
            Log("[EDL] WinUSB 已连接");

            // 1) Sahara 下发 loader
            SaharaProtocol.UploadLoader(dev, loader, Log, ct);
            Log("[EDL] Sahara 完成，进入 Firehose");

            // 等待 loader 起来
            Thread.Sleep(500);

            // 2) Firehose configure（内存类型从 loader 名推断）
            var memory = programmerPath.Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
            var firehose = new FirehoseProtocol(dev, Log);
            firehose.Configure(memory);

            // 3) 解析分区表并按序刷入
            var entries = ParseRawProgram(rawProgramPath);
            Log($"[EDL] 分区条目: {entries.Count} 个（{Path.GetFileName(rawProgramPath)}）");

            var idx = 0;
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                var imgPath = Path.Combine(imageDir, e.FileName);
                if (!File.Exists(imgPath))
                {
                    // 有些 xml 用子目录名
                    var alt = Directory.GetFiles(imageDir, e.FileName, SearchOption.AllDirectories).FirstOrDefault();
                    if (alt is null) { Log($"[EDL] ({idx}/{entries.Count}) 跳过（镜像缺失）: {e.FileName}"); continue; }
                    imgPath = alt;
                }

                Progress(idx - 1, entries.Count, e.FileName);
                Log($"[EDL] ({idx}/{entries.Count}) 刷入 {e.FileName} → {e.Label} @扇区 {e.StartSector} ({e.NumSectors} 扇区)");
                firehose.ProgramFile(imgPath, e.PhysicalPartition, e.StartSector, e.NumSectors, e.SectorSize);
                Progress(idx, entries.Count, e.FileName);
            }

            // 4) 复位
            if (resetAfter)
            {
                Log("[EDL] 刷写完成，复位设备…");
                try { firehose.PowerReset(); } catch (Exception ex) { Log($"[EDL] 复位命令异常（可忽略）: {ex.Message}"); }
            }
            Log("[EDL] 全部完成 ✓");
        }, ct);
    }

    /// <summary>
    /// 只读取信息：Sahara 下发 loader → configure → 读取各 LUN 的 GPT 分区表。
    /// 返回分区列表与总容量。
    /// </summary>
    public async Task<(List<GptPartition> partitions, long totalBytes, string storageType)> ReadInfoAsync(
        EdlDeviceInfo device, string programmerPath, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var loader = File.ReadAllBytes(programmerPath);
            Log($"[EDL] 设备: {device.Display}");
            Log($"[EDL] 引导程序: {Path.GetFileName(programmerPath)}");

            using var dev = new WinUsbDevice();
            dev.Open(device.Path);
            Log("[EDL] WinUSB 已连接");

            SaharaProtocol.UploadLoader(dev, loader, Log, ct);
            Log("[EDL] Sahara 完成，进入 Firehose");
            Thread.Sleep(500);

            // 探测字库类型：先按 loader 名推断，失败则换另一种
            var preferred = programmerPath.Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
            var firehose = new FirehoseProtocol(dev, Log);
            string storageType;
            try { firehose.Configure(preferred); storageType = preferred; }
            catch (Exception e)
            {
                Log($"[EDL] configure {preferred} 失败（{e.Message}），改试另一种字库…");
                storageType = preferred == "ufs" ? "emmc" : "ufs";
                firehose.Configure(storageType);
            }
            Log($"[EDL] 字库类型: {storageType.ToUpperInvariant()}");

            var si = firehose.GetStorageInfo();
            if (si.ok)
                Log($"[EDL] getstorageinfo: total_sectors={si.totalSectors}, physical_partitions={si.numPhysicalPartitions}");
            else
                Log("[EDL] 该 loader 不支持 getstorageinfo，容量改用 GPT 数据");

            var parts = new List<GptPartition>();
            long totalBytes = 0;
            for (var pp = 0; pp < 6; pp++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var (p, total) = ReadOneGpt(firehose, pp);
                    if (p.Count == 0) { Log($"[EDL] LUN {pp} 无有效 GPT，停止"); break; }
                    parts.AddRange(p);
                    if (pp == 0 && total > 0) totalBytes = total;
                }
                catch (Exception ex)
                {
                    Log($"[EDL] LUN {pp} 读取失败，停止: {ex.Message}");
                    break;
                }
            }
            Log($"[EDL] 共读取 {parts.Count} 个分区，总容量 {(totalBytes > 0 ? $"{totalBytes / 1073741824.0:0.##} GB" : "未知")}");
            return (parts, totalBytes, storageType.ToUpperInvariant());
        }, ct);
    }

    private (List<GptPartition> list, long totalBytes) ReadOneGpt(FirehoseProtocol fh, int pp)
    {
        // GPT 头在 LBA1（512 字节扇区）
        var header = fh.ReadBytes(pp, 1, 1, 512);
        if (header.Length < 92 || Encoding.ASCII.GetString(header, 0, 8) != "EFI PART")
            return (new List<GptPartition>(), 0);

        var altLba = BitConverter.ToUInt64(header, 32);
        var entryLba = BitConverter.ToUInt64(header, 72);
        var numEntries = BitConverter.ToUInt32(header, 80);
        var entrySize = BitConverter.ToUInt32(header, 84);
        if (entrySize < 128 || numEntries == 0 || numEntries > 4096)
            return (new List<GptPartition>(), 0);

        var totalBytes = ((long)altLba + 1) * 512;
        var entriesBytes = (long)numEntries * entrySize;
        var sectors = (entriesBytes + 511) / 512;
        var raw = fh.ReadBytes(pp, (long)entryLba, sectors, 512);

        var list = new List<GptPartition>();
        for (var i = 0; i < numEntries; i++)
        {
            var off = (int)(i * entrySize);
            if (off + 128 > raw.Length) break;
            var typeGuid = new Guid(raw.AsSpan(off, 16)).ToString();
            if (typeGuid == "00000000-0000-0000-0000-000000000000") continue;
            var first = (long)BitConverter.ToUInt64(raw, off + 32);
            var last = (long)BitConverter.ToUInt64(raw, off + 40);
            var name = Encoding.Unicode.GetString(raw, off + 56, 72).TrimEnd('\0', ' ');
            list.Add(new GptPartition
            {
                PhysicalPartition = pp,
                Name = name,
                FirstLba = first,
                LastLba = last,
                SizeBytes = (last - first + 1) * 512,
                TypeGuid = typeGuid,
            });
        }
        Log($"[EDL] LUN {pp}: {list.Count} 个分区，总容量 {totalBytes / 1073741824.0:0.##} GB");
        return (list, totalBytes);
    }

    /// <summary>从 rawprogram XML 直接构建分区列表（厂商精确的扇区/文件，最安全）。</summary>
    public static List<EdlPartitionItem> LoadFromRawProgram(string rawProgramPath)
    {
        var entries = ParseRawProgram(rawProgramPath);
        var dir = Path.GetDirectoryName(rawProgramPath) ?? "";
        var list = new List<EdlPartitionItem>();
        foreach (var e in entries)
        {
            var file = ResolveImage(dir, e.FileName);
            var name = !string.IsNullOrWhiteSpace(e.Label)
                ? e.Label
                : Path.GetFileNameWithoutExtension(e.FileName);
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new EdlPartitionItem
            {
                Name = name,
                PhysicalPartition = e.PhysicalPartition,
                StartSector = e.StartSector,
                NumSectors = e.NumSectors,
                FlashSectorSize = e.SectorSize,
                SizeBytes = e.NumSectors * e.SectorSize,
                FilePath = file,
                IsSelected = file is not null,
                Source = "xml",
            });
        }
        return list;
    }

    /// <summary>从多个 rawprogram XML（多 LUN，每个 LUN 一个）合并构建分区列表，按 LUN + 起始扇区排序。</summary>
    public static List<EdlPartitionItem> LoadFromRawPrograms(IEnumerable<string> paths)
    {
        var all = new List<EdlPartitionItem>();
        foreach (var p in paths)
        {
            try { all.AddRange(LoadFromRawProgram(p)); }
            catch { /* 忽略单个 XML 解析失败 */ }
        }
        return all.OrderBy(x => x.PhysicalPartition).ThenBy(x => x.StartSector).ToList();
    }

    private static string? ResolveImage(string dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(dir)) return null;
        var direct = Path.Combine(dir, fileName);
        if (File.Exists(direct)) return direct;
        return Directory.GetFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
    }

    /// <summary>单独读取字库类型（eMMC/UFS）：Sahara → configure 探测 → getstorageinfo。</summary>
    public async Task<(string storageType, long totalSectors, int physicalPartitions)> ReadStorageTypeAsync(
        EdlDeviceInfo device, string programmerPath, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var loader = File.ReadAllBytes(programmerPath);
            Log($"[EDL] 设备: {device.Display}");
            Log($"[EDL] 引导程序: {Path.GetFileName(programmerPath)}");

            using var dev = new WinUsbDevice();
            dev.Open(device.Path);
            Log("[EDL] WinUSB 已连接");

            SaharaProtocol.UploadLoader(dev, loader, Log, ct);
            Log("[EDL] Sahara 完成，进入 Firehose");
            Thread.Sleep(500);

            var preferred = programmerPath.Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
            var fh = new FirehoseProtocol(dev, Log);
            string type;
            try { fh.Configure(preferred); type = preferred; }
            catch (Exception e)
            {
                Log($"[EDL] configure {preferred} 失败（{e.Message}），改试另一种字库…");
                type = preferred == "ufs" ? "emmc" : "ufs";
                fh.Configure(type);
            }
            Log($"[EDL] 字库类型: {type.ToUpperInvariant()}");

            var si = fh.GetStorageInfo();
            if (si.ok)
                Log($"[EDL] getstorageinfo: total_sectors={si.totalSectors}, physical_partitions={si.numPhysicalPartitions}");
            else
                Log("[EDL] 该 loader 不支持 getstorageinfo（字库类型仍可由 configure 判定）");

            return (type.ToUpperInvariant(), si.totalSectors, si.numPhysicalPartitions);
        }, ct);
    }

    /// <summary>刷入选中的分区（按 GPT 位置 + 匹配的镜像文件）。</summary>
    public async Task FlashSelectedAsync(EdlDeviceInfo device, string programmerPath,
        IReadOnlyList<EdlPartitionItem> items, bool resetAfter, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            var toFlash = items.Where(i => i.IsSelected && i.HasFile).ToList();
            if (toFlash.Count == 0) { Log("[EDL] 没有勾选可刷的分区（需有匹配镜像）"); return; }
            var loader = File.ReadAllBytes(programmerPath);
            Log($"[EDL] 设备: {device.Display}，准备刷入 {toFlash.Count} 个分区");

            using var dev = new WinUsbDevice();
            dev.Open(device.Path);
            SaharaProtocol.UploadLoader(dev, loader, Log, ct);
            Thread.Sleep(500);

            var memory = programmerPath.Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
            var fh = new FirehoseProtocol(dev, Log);
            fh.Configure(memory);

            var idx = 0;
            foreach (var it in toFlash)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                Progress(idx - 1, toFlash.Count, it.Name);
                Log($"[EDL] ({idx}/{toFlash.Count}) 刷入 {it.Name} ← {it.FileName} @扇区 {it.StartSector}（{it.NumSectors}×{it.FlashSectorSize}）");
                fh.ProgramFile(it.FilePath!, it.PhysicalPartition, it.StartSector, it.NumSectors, it.FlashSectorSize);
                Progress(idx, toFlash.Count, it.Name);
            }

            if (resetAfter)
            {
                Log("[EDL] 复位设备…");
                try { fh.PowerReset(); } catch (Exception ex) { Log($"[EDL] 复位异常（可忽略）: {ex.Message}"); }
            }
            Log("[EDL] 选中分区刷写完成 ✓");
        }, ct);
    }

    /// <summary>擦除选中的分区。</summary>
    public async Task EraseSelectedAsync(EdlDeviceInfo device, string programmerPath,
        IReadOnlyList<EdlPartitionItem> items, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            var list = items.Where(i => i.IsSelected).ToList();
            if (list.Count == 0) { Log("[EDL] 没有勾选分区"); return; }
            var loader = File.ReadAllBytes(programmerPath);
            using var dev = new WinUsbDevice();
            dev.Open(device.Path);
            SaharaProtocol.UploadLoader(dev, loader, Log, ct);
            Thread.Sleep(500);
            var memory = programmerPath.Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
            var fh = new FirehoseProtocol(dev, Log);
            fh.Configure(memory);

            var idx = 0;
            foreach (var it in list)
            {
                ct.ThrowIfCancellationRequested();
                idx++;
                Progress(idx - 1, list.Count, it.Name);
                Log($"[EDL] ({idx}/{list.Count}) 擦除 {it.Name} @扇区 {it.StartSector}（{it.NumSectors}×{it.FlashSectorSize}）");
                fh.Erase(it.PhysicalPartition, it.StartSector, it.NumSectors, it.FlashSectorSize);
                Progress(idx, list.Count, it.Name);
            }
            Log("[EDL] 擦除完成 ✓");
        }, ct);
    }

    /// <summary>复位设备（重启）。</summary>
    public async Task RebootAsync(EdlDeviceInfo device, string programmerPath, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            var loader = File.ReadAllBytes(programmerPath);
            using var dev = new WinUsbDevice();
            dev.Open(device.Path);
            SaharaProtocol.UploadLoader(dev, loader, Log, ct);
            Thread.Sleep(500);
            var memory = programmerPath.Contains("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
            var fh = new FirehoseProtocol(dev, Log);
            fh.Configure(memory);
            Log("[EDL] 复位设备…");
            try { fh.PowerReset(); } catch (Exception ex) { Log($"[EDL] 复位异常（可忽略）: {ex.Message}"); }
            Log("[EDL] 复位命令已发送 ✓");
        }, ct);
    }
}
