using System.Buffers.Binary;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services.Edl;

/// <summary>
/// 直连 QDLoader 9008 COM 口的字库探测：自实现 Sahara 握手 + firehose nop，
/// 不依赖 QSaharaServer / fh_loader 外部工具，没有子进程和临时目录。
/// 流程参考实测可靠的 MiUfsProbe（酷安@皓皓的小月）：
/// 读 hello（收不到先做状态复位自愈）→ 按设备请求流式下发 programmer → 等 firehose 就绪 →
/// 发 nop → 读到 ACK/NAK → 从响应文本正则解析 INFO: ufs/emmc 厂商行与 Chip serial num，
/// 再补一发 getstorageinfo 尽量凑齐型号/容量/LUN 数。
/// </summary>
public sealed class EdlSerialProbe : IDisposable
{
    /// <summary>firehose 探测只发这一条：字库信息 banner 会跟在 nop 的 ACK 附近。</summary>
    private const string NopCommand = "<?xml version=\"1.0\" ?><data><nop verbose=\"0\"  value=\"ping\"/></data>";
    private const string StorageInfoCommand = "<?xml version=\"1.0\" ?><data><getstorageinfo MemoryName=\"ufs\"/></data>";

    private const int WriteChunkSize = 16384;
    private const int WriteRetryCount = 7;

    // Sahara 命令号（高通 Sahara 协议）
    private const uint CmdHello = 1;
    private const uint CmdHelloResponse = 2;
    private const uint CmdReadData = 3;
    private const uint CmdEndTransfer = 4;
    private const uint CmdDone = 5;
    private const uint CmdDoneResponse = 6;
    private const uint CmdSwitchMode = 12;
    private const uint CmdReadData64 = 18;

    private readonly SerialPort _port;
    private readonly Action<string> _log;
    private readonly CancellationToken _ct;

    private EdlSerialProbe(string portName, Action<string> log, CancellationToken ct)
    {
        _log = log;
        _ct = ct;
        // 波特率对 USB CDC（QDLoader）无实际意义，只是打开句柄的形参
        _port = new SerialPort(portName, 9600)
        {
            ReadTimeout = 3000,
            WriteTimeout = 60_000,
            ReadBufferSize = 1 << 20,
            WriteBufferSize = 1 << 20,
        };
    }

    /// <summary>打开串口完成一次探测。programmer 传空时假定设备已在 firehose（跳过 Sahara）。
    /// 返回 null = 串口通但没解析到字库信息；端口占用/协议错误抛异常。</summary>
    public static EdlStorageInfo? Probe(string comPort, string? programmer, Action<string> log,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(comPort)) return null;
        using var probe = new EdlSerialProbe(comPort, log, ct);
        return probe.Run(programmer);
    }

    public void Dispose()
    {
        try { if (_port.IsOpen) _port.Close(); } catch { }
        _port.Dispose();
    }

    // ==================== 主流程 ====================

    private EdlStorageInfo? Run(string? programmer)
    {
        var hasProgrammer = !string.IsNullOrWhiteSpace(programmer) && File.Exists(programmer);
        try
        {
            _port.Open();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            throw new IOException($"无法打开串口 {_port.PortName}：可能被 MiFlash 或其他工具占用（{e.Message}）");
        }
        Log($"[*] 已打开 {_port.PortName}，开始 9008 字库探测");

        // 先探设备状态：800ms 内来 hello = 还在 Sahara；来 XML/INFO 文本 = 已在 firehose
        var first = TryReadBytes(800);
        var fed = false;
        if (LooksLikeFirehose(first))
        {
            Log("[*] 设备已在 firehose 模式（跳过 Sahara 握手）");
        }
        else if (PacketCommand(first) == CmdHello)
        {
            if (!hasProgrammer)
                Log("[!] 设备在 Sahara 模式但未选择引导文件，无法进入 firehose");
            else
            {
                FeedProgrammer(programmer!, first);
                fed = true;
            }
        }
        else if (hasProgrammer)
        {
            // Sahara 状态复位：拽进命令模式再切回镜像模式，设备会重发 hello（自愈卡死会话）。
            // 设备进 EDL 后 hello 只发一次，串口开晚了收不到全靠这招救回来
            var hello = RecoverHello();
            if (hello.Length > 0)
            {
                FeedProgrammer(programmer!, hello);
                fed = true;
            }
            else
            {
                Log("[!] Sahara hello 始终未收到，按设备已在 firehose 直接尝试 nop");
            }
        }
        else
        {
            Log("[*] 未选择引导文件：假设设备已在 firehose 模式，直接尝试 nop");
        }

        if (fed) Sleep(1000); // programmer 刚启动，等 firehose 就绪

        // nop + 读 banner。探测阶段收到的所有文本（残留 banner / ACK 响应 / getstorageinfo）
        // 全部拼在一起参与解析，宁多勿漏
        var fresh = new StringBuilder();
        try
        {
            Log("[*] 发送 firehose nop，读取字库信息 …");
            WriteChunked(Encoding.Latin1.GetBytes(NopCommand));
            var nopResp = ReadTextUntilAck(5000);
            Log($"[*] nop 响应 {nopResp.Length} 字符: {Clamp(nopResp, 800)}");
            fresh.Append(nopResp);
            EnrichWithStorageInfo(fresh);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Log($"[!] nop 阶段异常: {e.Message}");
        }

        var info = Parse(fresh.ToString());
        string? full = null;
        if (info.Type == "未知" && info.Vendor.Length == 0 && info.Serial.Length == 0)
        {
            // 新鲜响应里什么都没有，再把开头的残留字节也拉进来碰碰运气
            full = ToText(first) + fresh;
            info = Parse(full);
        }
        if (info.Type == "未知" && info.Vendor.Length == 0 && info.Serial.Length == 0)
        {
            Log("[!] 未解析到字库信息（响应里没有 INFO: ufs/emmc 检测行与 Chip serial num）");
            Log("[*] 响应片段: " + Clamp(full ?? fresh.ToString(), 400));
            return null;
        }
        if (info.Type == "未知")
        {
            // 设备已在 firehose 且启动 banner 已刷过：只剩 Chip serial 可读（小米 devprg 认证前
            // 只收 nop/sig，getstorageinfo 也进不去）。想看厂商就重进一次 EDL 再读
            Log("[*] 字库类型未读到（启动 banner 已刷过），序列号仍有效；重进 EDL 后再读可得厂商");
        }
        Log($"[+] 字库: {info.Type} · {info.Vendor}" +
            (info.Model.Length > 0 ? $" {info.Model}" : "") +
            (info.Serial.Length > 0 ? $" · SN {info.Serial}" : ""));
        return info;
    }

    // ==================== Sahara：下发 programmer ====================

    private void FeedProgrammer(string path, byte[] hello)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        SendHelloResponse(0); // mode 0 = IMAGE_TX_PENDING，进入镜像传输
        Log($"[*] Sahara hello 已收到（协议版本见包），开始下发 programmer：{Path.GetFileName(path)}");
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            var pkt = ReadPacket();
            switch (PacketCommand(pkt))
            {
                case CmdReadData: // 32 位读请求：cmd,len,offset,length
                    if (pkt.Length < 16) throw new IOException("Sahara READ_DATA 包不完整");
                    SendChunk(fs, BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(8)),
                        unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(12))));
                    break;
                case CmdReadData64: // 64 位读请求：cmd,len,imageId,offset,length
                    if (pkt.Length < 32) throw new IOException("Sahara READ_DATA64 包不完整");
                    var off64 = (long)BinaryPrimitives.ReadUInt64LittleEndian(pkt.AsSpan(16));
                    var len64 = BinaryPrimitives.ReadUInt64LittleEndian(pkt.AsSpan(24));
                    if (len64 > int.MaxValue) throw new IOException("programmer 请求的 length 超出支持范围");
                    SendChunk(fs, off64, (int)len64);
                    Log($"[*] sahara read 64b data offset {off64}, length {len64}");
                    break;
                case CmdEndTransfer: // cmd,len,imageId,status
                    if (pkt.Length < 16) throw new IOException("Sahara END_IMAGE_TRANSFER 包不完整");
                    var status = BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(12));
                    if (status != 0)
                        throw new IOException($"Sahara end transfer status 非 0（{status}），引导文件可能与机型不匹配");
                    SendDone();
                    if (PacketCommand(ReadPacket()) != CmdDoneResponse)
                        throw new IOException("programmer 传输失败（未收到 DONE 响应）");
                    Log("[*] programmer 下发完成，firehose 已启动");
                    return;
                default:
                    throw new IOException($"Sahara 返回未知命令 {PacketCommand(pkt)}（引导文件可能与机型不匹配）");
            }
        }
    }

    private void SendChunk(FileStream fs, long offset, int length)
    {
        if (length == 0) return;
        if (offset < 0 || length < 0 || offset + length > fs.Length)
            throw new IOException($"programmer 请求范围无效（offset={offset}, length={length}, 文件 {fs.Length} 字节）——引导文件可能不完整");
        var buf = new byte[length];
        fs.Position = offset;
        for (var i = 0; i < length;)
        {
            var n = fs.Read(buf, i, length - i);
            if (n == 0) throw new EndOfStreamException("读取 programmer 文件失败");
            i += n;
        }
        WriteProgrammerBlock(buf, length);
    }

    /// <summary>hello 一直收不到时的复位循环：清缓冲 → hello_response(mode=3 命令模式) →
    /// switch-mode(mode=0 回镜像模式) → 设备重发 hello。最多 10 轮（约 20 秒）。</summary>
    private byte[] RecoverHello()
    {
        for (var i = 1; i <= 10; i++)
        {
            _ct.ThrowIfCancellationRequested();
            Log($"[*] 未收到 hello，复位 Sahara 状态后重试（{i}/10）");
            try { _port.DiscardInBuffer(); _port.DiscardOutBuffer(); } catch { }
            SendHelloResponse(3);
            TryReadBytes(500);
            SendSwitchMode();
            Sleep(500);
            var b = TryReadBytes(1000);
            if (PacketCommand(b) == CmdHello) return b;
        }
        return Array.Empty<byte>();
    }

    // ==================== 协议封包 ====================

    private void SendHelloResponse(uint mode)
    {
        // 48 字节：cmd=2, len=48, version=2, version_min=1, mode + 6×uint 保留。
        // 第 5 个 uint（规范上是 max_command_len 的位置）保持 0，实测设备接受
        var b = new byte[48];
        WriteU32(b, 0, CmdHelloResponse);
        WriteU32(b, 4, 48);
        WriteU32(b, 8, 2);
        WriteU32(b, 12, 1);
        WriteU32(b, 20, mode);
        WriteChunked(b);
    }

    private void SendSwitchMode()
    {
        var b = new byte[12];
        WriteU32(b, 0, CmdSwitchMode);
        WriteU32(b, 4, 12);
        WriteU32(b, 8, 0); // mode 0 = IMAGE_TX_PENDING
        WriteChunked(b);
    }

    private void SendDone()
    {
        var b = new byte[8];
        WriteU32(b, 0, CmdDone);
        WriteU32(b, 4, 8);
        WriteChunked(b);
    }

    private static void WriteU32(byte[] b, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), value);

    // ==================== 串口读写 ====================

    private void WriteChunked(byte[] buffer)
    {
        for (var i = 0; i < buffer.Length;)
        {
            var n = Math.Min(WriteChunkSize, buffer.Length - i);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    _port.Write(buffer, i, n);
                    break;
                }
                catch (TimeoutException) when (attempt < WriteRetryCount)
                {
                    Log($"[*] 写入超时，重试 {attempt}/{WriteRetryCount}");
                    Sleep(300);
                }
                catch (TimeoutException e)
                {
                    throw new TimeoutException("写入超时：设备可能断开、端口被占用，或引导文件与机型不匹配", e);
                }
            }
            i += n;
        }
    }

    private void WriteProgrammerBlock(byte[] buffer, int length)
    {
        try
        {
            _port.Write(buffer, 0, length);
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException("下发 programmer 数据块超时：请确认端口未被 MiFlash 占用，或引导文件与机型匹配", e);
        }
    }

    /// <summary>聚合读：读到数据后再等 20ms 静默，把同一帧凑齐，避免半包。</summary>
    private byte[] TryReadBytes(int waitMs)
    {
        var buf = new List<byte>();
        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (DateTime.UtcNow < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            var n = _port.BytesToRead;
            if (n > 0)
            {
                var tmp = new byte[n];
                int read;
                try { read = _port.Read(tmp, 0, n); }
                catch (TimeoutException) { read = 0; }
                if (read > 0) buf.AddRange(tmp.Take(read));
                Thread.Sleep(20);
                if (_port.BytesToRead == 0) break;
            }
            else
            {
                Thread.Sleep(20);
            }
        }
        return buf.ToArray();
    }

    private byte[] ReadPacket()
    {
        var b = TryReadBytes(5000);
        if (b.Length == 0) throw new TimeoutException("等待 Sahara 响应超时");
        return b;
    }

    /// <summary>累积读文本直到 firehose 回 ACK/NAK；超时则把已收到的都交出去。</summary>
    private string ReadTextUntilAck(int waitMs)
    {
        var buf = new StringBuilder();
        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (DateTime.UtcNow < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            var chunk = TryReadBytes(250);
            if (chunk.Length == 0) continue;
            buf.Append(ToText(chunk));
            var s = buf.ToString();
            if (s.Contains("<response value=\"ACK\"", StringComparison.OrdinalIgnoreCase) ||
                s.Contains("<response value=\"NAK\"", StringComparison.OrdinalIgnoreCase))
                return s;
        }
        return buf.ToString();
    }

    /// <summary>补一发 getstorageinfo，尽量凑齐型号/容量/LUN 数；失败静默（nop banner 已保底）。
    /// 小米 devprg 认证前只收 nop/sig，会回 ERROR 拒绝——属于预期，别当错误。</summary>
    private void EnrichWithStorageInfo(StringBuilder text)
    {
        try
        {
            WriteChunked(Encoding.Latin1.GetBytes(StorageInfoCommand));
            var resp = ReadTextUntilAck(4000);
            text.Append(resp);
            Log("[*] getstorageinfo 响应: " + Clamp(resp, 400));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Log($"[*] getstorageinfo 未响应（不影响已有结果）: {Compact(e.Message)}");
        }
    }

    private void Sleep(int ms)
    {
        if (_ct.WaitHandle.WaitOne(ms)) throw new OperationCanceledException(_ct);
    }

    private void Log(string msg) => _log(msg);

    private static string ToText(byte[] b) => Encoding.Latin1.GetString(b);

    private static bool LooksLikeFirehose(byte[] data)
    {
        if (data.Length == 0) return false;
        var s = ToText(data);
        return s.Contains("<?xml", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("<response", StringComparison.OrdinalIgnoreCase) ||
               s.Contains("INFO:", StringComparison.OrdinalIgnoreCase);
    }

    private static uint PacketCommand(byte[] b) =>
        b.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(b) : 0;

    private static string Compact(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = Regex.Replace(text, "\\s+", " ").Trim();
        return text.Length > 180 ? text[..180] + "…" : text;
    }

    /// <summary>保长截断：压掉换行缩进但保留更多原始内容，用于调试日志。</summary>
    private static string Clamp(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = Regex.Replace(text, "\\s+", " ").Trim();
        return text.Length > max ? text[..max] + "…" : text;
    }

    // ==================== 响应解析 ====================

    private static EdlStorageInfo Parse(string text)
    {
        string type = "", vendor = "", model = "", serial = "";
        long total = 0;
        var physical = 0;

        // firehose 启动 banner：INFO: ufs: SAMSUNG KLUDG4UHDB-B2E1 …（首词厂商，其余型号）。
        // ⚠️ 只信带厂商的检测行！nop 响应的「Supported Functions」列表里也有裸的 INFO: emmc / INFO: ufs，
        // 那是 programmer 支持的存储类型清单（两种都会列出），拿它判断类型必错——小米14 实测踩过
        var m = Regex.Match(text, "INFO:\\s*(ufs|emmc)\\s*:\\s*([^\"<\\r\\n]+)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            type = NormalizeType(m.Groups[1].Value);
            var parts = Regex.Split(m.Groups[2].Value.Trim(), "\\s+");
            vendor = parts[0];
            if (parts.Length > 1) model = string.Join(" ", parts, 1, parts.Length - 1);
        }

        m = Regex.Match(text, "Chip serial num \\(([^)]+)\\)", RegexOptions.IgnoreCase);
        if (m.Success) serial = m.Groups[1].Value.Trim();

        // getstorageinfo 的 JSON（"key":"v"）与 XML 属性（key="v"）两种形态都兼容
        string Kv(string key)
        {
            var km = Regex.Match(text, $"\"?{key}\"?\\s*[:=]\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
            return km.Success ? km.Groups[1].Value.Trim() : "";
        }
        long KvNum(string key)
        {
            var km = Regex.Match(text, $"\"?{key}\"?\\s*[:=]\\s*\"?(\\d+)", RegexOptions.IgnoreCase);
            return km.Success && long.TryParse(km.Groups[1].Value, out var v) ? v : 0;
        }

        var memType = Kv("mem_type");
        if (memType.Length == 0) memType = Kv("storage_type");
        if (type.Length == 0 && memType.Length > 0) type = NormalizeType(memType);
        if (model.Length == 0) model = Kv("prod_name");
        if (serial.Length == 0)
        {
            var sn = KvNum("serial_num");
            if (sn > 0) serial = $"0x{sn:X}";
        }
        physical = (int)KvNum("num_physical");
        var blocks = KvNum("total_blocks");
        var blockSize = KvNum("block_size");
        if (blocks > 0 && blockSize > 0)
            total = blocks * blockSize;
        else
        {
            // eMMC 老固件的文本回退
            var lc = Regex.Match(text, "Logical Block Count:\\s*0x([0-9a-fA-F]+)");
            if (lc.Success && long.TryParse(lc.Groups[1].Value,
                    System.Globalization.NumberStyles.HexNumber, null, out var blk))
                total = blk * 4096;
        }

        return new EdlStorageInfo(type.Length > 0 ? type : "未知", vendor, model, total, serial, physical);
    }

    private static string NormalizeType(string t) => t.Trim().ToLowerInvariant() switch
    {
        "ufs" => "UFS",
        "emmc" => "eMMC",
        _ => t.Trim()
    };
}
