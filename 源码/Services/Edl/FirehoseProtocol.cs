using System.Text;

namespace RomExtractor.Services.Edl;

/// <summary>
/// Qualcomm Firehose 协议：Sahara 之后用 XML 命令刷写/读取/擦除分区。
/// 参考 bkerler/edl 的 firehose.py。命令以 &lt;data&gt; 包裹，设备回 ACK/NAK。
/// </summary>
public sealed class FirehoseProtocol
{
    private readonly WinUsbDevice _dev;
    private readonly Action<string> _log;
    private int _maxPayload = 1 << 20; // 1MB，configure 后可被设备改写

    public FirehoseProtocol(WinUsbDevice dev, Action<string> log)
    {
        _dev = dev;
        _log = log;
    }

    public int MaxPayload => _maxPayload;

    /// <summary>读取字库信息（getstorageinfo，best-effort）。</summary>
    public (bool ok, long totalSectors, int numPhysicalPartitions, string raw) GetStorageInfo()
    {
        try
        {
            SendXml("<?xml version=\"1.0\" ?><data><getstorageinfo/></data>");
            var text = ReadResponseXml("getstorageinfo");
            if (text.Contains("value=\"NAK\"", StringComparison.OrdinalIgnoreCase))
                return (false, 0, 0, text);

            long Get(string key)
            {
                var m = System.Text.RegularExpressions.Regex.Match(text, key + "=\"?(\\d+)\"?");
                return m.Success && long.TryParse(m.Groups[1].Value, out var v) ? v : 0;
            }
            return (true, Get("total_sectors"), (int)Get("num_physical_partitions"), text);
        }
        catch
        {
            return (false, 0, 0, "");
        }
    }

    /// <summary>初始 configure：协商内存类型与最大负载。</summary>
    public void Configure(string memoryName = "ufs")
    {
        var xml = $"<?xml version=\"1.0\" ?><data><configure MemoryName=\"{memoryName}\" " +
                  "MaxPayloadSizeToTargetInBytes=\"1048576\" ZLPAwareHost=\"1\" SkipStorageInit=\"0\"/></data>";
        SendAndExpectAck(xml, "configure");
        _log($"[Firehose] 已 configure（MemoryName={memoryName}, MaxPayload={_maxPayload}）");
    }

    /// <summary>把文件刷入指定物理分区（start_sector 起，占 numSectors 个扇区）。</summary>
    public void ProgramFile(string filePath, int physicalPartition, long startSector, long numSectors, int sectorSize)
    {
        var fname = Path.GetFileName(filePath);
        var size = new FileInfo(filePath).Length;
        var program = $"<program SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" filename=\"{fname}\" " +
                      $"physical_partition_number=\"{physicalPartition}\" start_sector=\"{startSector}\" " +
                      $"num_partition_sectors=\"{numSectors}\"/>";

        // 1) 下发 program 命令并等 ACK
        SendAndExpectAck($"<?xml version=\"1.0\" ?><data>{program}</data>", $"program({fname})");

        // 2) 发送原始数据（Write 内部已按块写），再等 ACK
        using (var fs = File.OpenRead(filePath))
        {
            var buf = new byte[Math.Min(_maxPayload, 1 << 20)];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                _dev.Write(buf, 0, n);
        }
        ExpectAck($"program data({fname}, {size / 1024} KB)");
    }

    /// <summary>擦除指定范围。</summary>
    public void Erase(int physicalPartition, long startSector, long numSectors, int sectorSize)
    {
        var xml = $"<?xml version=\"1.0\" ?><data><erase SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
                  $"physical_partition_number=\"{physicalPartition}\" start_sector=\"{startSector}\" " +
                  $"num_partition_sectors=\"{numSectors}\"/></data>";
        SendAndExpectAck(xml, $"erase(pp={physicalPartition}, {startSector}+{numSectors})");
    }

    /// <summary>从分区读取指定扇区数，返回原始字节。</summary>
    public byte[] ReadBytes(int physicalPartition, long startSector, long numSectors, int sectorSize)
    {
        var xml = $"<?xml version=\"1.0\" ?><data><read SECTOR_SIZE_IN_BYTES=\"{sectorSize}\" " +
                  $"physical_partition_number=\"{physicalPartition}\" start_sector=\"{startSector}\" " +
                  $"num_partition_sectors=\"{numSectors}\"/></data>";
        SendAndExpectAck(xml, $"read(pp={physicalPartition}, {startSector}+{numSectors})");

        var total = checked((int)(numSectors * sectorSize));
        var data = new byte[total];
        var got = 0;
        var buf = new byte[Math.Min(_maxPayload, 1 << 20)];
        while (got < total)
        {
            var n = _dev.Read(buf, 15000);
            if (n <= 0) break;
            var take = Math.Min(n, total - got);
            Array.Copy(buf, 0, data, got, take);
            got += take;
        }
        ExpectAck("read data");
        return data;
    }

    /// <summary>从分区读取到文件。</summary>
    public void ReadFile(string outPath, int physicalPartition, long startSector, long numSectors, int sectorSize)
    {
        var data = ReadBytes(physicalPartition, startSector, numSectors, sectorSize);
        var dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(outPath, data);
    }

    /// <summary>复位设备（刷完重启）。</summary>
    public void PowerReset(bool afterResponse = true)
    {
        var xml = $"<?xml version=\"1.0\" ?><data><power value=\"reset\" DelayInSeconds=\"1\"/></data>";
        SendAndExpectAck(xml, "power reset");
    }

    // ==================== 底层 ====================

    private void SendAndExpectAck(string xml, string context)
    {
        SendXml(xml);
        ExpectAck(context);
    }

    private void SendXml(string xml)
    {
        _dev.Write(Encoding.UTF8.GetBytes(xml));
    }

    /// <summary>读到设备返回的 XML，校验 value=ACK。</summary>
    private void ExpectAck(string context)
    {
        var text = ReadResponseXml(context);
        if (text.Contains("value=\"NAK\"", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Firehose {context} 被设备拒绝（NAK）：{ExtractError(text)}");
        if (!text.Contains("value=\"ACK\"", StringComparison.OrdinalIgnoreCase) && !text.Contains("<response", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Firehose {context} 未收到 ACK：{Trim(text)}");

        // 从 configure 的回复里取目标最大负载
        var m = System.Text.RegularExpressions.Regex.Match(text,
            @"MaxPayloadSizeToTargetInBytes=""?(\d+)""?");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var mp) && mp >= 4096)
            _maxPayload = mp;
    }

    private string ReadResponseXml(string context)
    {
        var sb = new StringBuilder();
        var buf = new byte[4096];
        var deadline = Environment.TickCount64 + 30000;
        while (Environment.TickCount64 < deadline)
        {
            var n = _dev.Read(buf, 10000);
            if (n <= 0) continue;
            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
            var s = sb.ToString();
            if (s.Contains("</data>", StringComparison.OrdinalIgnoreCase)) break;
            if (s.Contains("value=\"NAK\"", StringComparison.OrdinalIgnoreCase)) break;
        }
        if (sb.Length == 0) throw new IOException($"Firehose {context} 无响应（超时）");
        return sb.ToString();
    }

    private static string ExtractError(string xml)
    {
        var m = System.Text.RegularExpressions.Regex.Match(xml, @"(error=""[^""]*""|value=""NAK"")");
        return m.Success ? m.Value : Trim(xml);
    }

    private static string Trim(string s) => s.Length > 300 ? s[..300] + "…" : s;
}
