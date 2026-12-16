using System.Buffers.Binary;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;

namespace RomExtractor.Services.Edl;

/// <summary>
/// 直连 QDLoader 9008 COM 口的字库探测：自实现 Sahara 握手 + firehose nop，
/// 不依赖 QSaharaServer / fh_loader 外部工具，没有子进程和临时目录。
/// 流程参考实测可靠的 MiUfsProbe（酷安@皓皓的小月）：
/// 确认 hello 后按设备请求流式下发 programmer；静默设备只尝试 XML nop，禁止盲发 Sahara 复位包。
/// 发 nop 确认设备可接收 XML 命令；仅在读取字库时追加 getstorageinfo。
/// </summary>
public sealed class EdlSerialProbe : IDisposable
{
    /// <summary>firehose 探测只发这一条：字库信息 banner 会跟在 nop 的 ACK 附近。</summary>
    private const string NopCommand = "<?xml version=\"1.0\" ?><data><nop verbose=\"0\"  value=\"ping\"/></data>";

    private const int WriteChunkSize = 16384;

    // Sahara 命令号（高通 Sahara 协议）
    private const uint CmdHello = 1;
    private const uint CmdHelloResponse = 2;
    private const uint CmdReadData = 3;
    private const uint CmdEndTransfer = 4;
    private const uint CmdDone = 5;
    private const uint CmdDoneResponse = 6;
    private const uint CmdReadData64 = 18;

    private readonly SerialPort _port;
    private readonly Action<string> _log;
    private readonly CancellationToken _ct;
    private readonly CancellationTokenRegistration _cancellationRegistration;
    private readonly string _memoryName;
    private readonly List<byte> _saharaBuffer = new();
    private bool _firehoseReady;

    private EdlSerialProbe(string portName, Action<string> log, CancellationToken ct, string memoryName)
    {
        _log = log;
        _ct = ct;
        _memoryName = memoryName.Equals("emmc", StringComparison.OrdinalIgnoreCase) ? "emmc" : "ufs";
        // 波特率对 USB CDC（QDLoader）无实际意义，只是打开句柄的形参
        _port = new SerialPort(portName, 9600)
        {
            ReadTimeout = 3000,
            WriteTimeout = 60_000,
            ReadBufferSize = 1 << 20,
            WriteBufferSize = 1 << 20,
        };
        _cancellationRegistration = ct.Register(static state =>
        {
            // Closing our handle interrupts synchronous writes as well as reads.
            try { ((SerialPort)state!).Close(); } catch { }
        }, _port);
    }

    /// <summary>打开串口完成一次探测。programmer 传空时假定设备已在 firehose（跳过 Sahara）。
    /// 返回 null = 串口通但没解析到字库信息；端口占用/协议错误抛异常。</summary>
    public static EdlStorageInfo? Probe(string comPort, string? programmer, Action<string> log,
        CancellationToken ct = default, string memoryName = "ufs")
        => ProbeConnection(comPort, programmer, log, ct, memoryName).Info;

    public static (EdlStorageInfo? Info, bool FirehoseReady) ProbeConnection(
        string comPort, string? programmer, Action<string> log,
        CancellationToken ct = default, string memoryName = "ufs", bool readStorageInfo = true)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(comPort)) return (null, false);
        try
        {
            using var probe = new EdlSerialProbe(comPort, log, ct, memoryName);
            var info = probe.Run(programmer, readStorageInfo);
            ct.ThrowIfCancellationRequested();
            return (info, probe._firehoseReady);
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is not OperationCanceledException)
        {
            throw new OperationCanceledException("9008 探测已取消。", e, ct);
        }
    }

    public void Dispose()
    {
        _cancellationRegistration.Dispose();
        try { if (_port.IsOpen) _port.Close(); } catch { }
        _port.Dispose();
    }

    // ==================== 主流程 ====================

    private EdlStorageInfo? Run(string? programmer, bool readStorageInfo)
    {
        var hasProgrammer = !string.IsNullOrWhiteSpace(programmer) && File.Exists(programmer);
        try
        {
            _ct.ThrowIfCancellationRequested();
            _port.Open();
            _ct.ThrowIfCancellationRequested();
        }
        catch (UnauthorizedAccessException e) when (!_ct.IsCancellationRequested)
        {
            throw new IOException($"无法独占打开串口 {_port.PortName}，请检查是否被其他工具占用（{e.Message}）", e);
        }
        catch (IOException e) when (!_ct.IsCancellationRequested)
        {
            throw new IOException($"无法打开串口 {_port.PortName}，请检查 USB 连接和 QDLoader 驱动（{e.Message}）", e);
        }
        Log($"[*] 已打开 {_port.PortName}，确认 9008 连接");

        // 先探设备状态：800ms 内来 hello = 还在 Sahara；来 XML/INFO 文本 = 已在 firehose
        var first = TryReadBytes(800);
        var fed = false;
        if (LooksLikeFirehose(first))
        {
            Log("[*] 设备已在 firehose 模式（跳过 Sahara 握手）");
        }
        else if (LooksLikeSaharaHello(first))
        {
            _saharaBuffer.AddRange(first);
            var hello = ReadPacket();
            if (!hasProgrammer)
                throw new IOException("设备已确认在 Sahara 模式，请选择匹配的引导文件后重试。");
            else
            {
                FeedProgrammer(programmer!, hello);
                first = _saharaBuffer.ToArray();
                _saharaBuffer.Clear();
                fed = true;
            }
        }
        else
        {
            Log("[*] 未确认 Sahara hello：仅发送 XML nop 探测已有 firehose，不复位设备协议状态");
        }

        if (fed) Sleep(1000); // programmer 刚启动，等 firehose 就绪

        // nop + 读 banner。探测阶段收到的所有文本（残留 banner / ACK 响应 / getstorageinfo）
        // 全部拼在一起参与解析，宁多勿漏
        var fresh = new StringBuilder(LooksLikeFirehose(first) ? ToText(first) : "");
        try
        {
            Log("[*] 发送 firehose nop，确认设备可接收命令 …");
            _firehoseReady = false;
            WriteChunked(Encoding.Latin1.GetBytes(NopCommand));
            var nopResp = ReadTextUntilAck(5000);
            Log($"[*] nop 响应 {nopResp.Length} 字符: {Clamp(nopResp, 800)}");
            fresh.Append(nopResp);
            if (_firehoseReady && readStorageInfo) EnrichWithStorageInfo(fresh);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (!_ct.IsCancellationRequested)
        {
            Log($"[!] nop 阶段异常: {e.Message}");
        }

        if (!_firehoseReady)
        {
            Log("[!] 串口已打开，但未确认 Firehose 可接收命令。请确认引导匹配，必要时重新进入 EDL。");
            return null;
        }
        if (!readStorageInfo) return null;

        var info = EdlStorageInfoParser.Parse(fresh.ToString());
        string? full = null;
        if (!HasStorageInfo(info))
        {
            // 新鲜响应里什么都没有，再把开头的残留字节也拉进来碰碰运气
            full = ToText(first) + fresh;
            info = EdlStorageInfoParser.Parse(full);
        }
        if (!HasStorageInfo(info))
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
        if (PacketCommand(hello) != CmdHello || hello.Length < 48)
            throw new InvalidDataException("Sahara hello 包不完整，已停止下发引导。");
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        SendHelloResponse(0); // mode 0 = IMAGE_TX_PENDING，进入镜像传输
        Log($"[*] Sahara hello 已收到（协议版本见包），开始下发 programmer：{Path.GetFileName(path)}");
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            var pkt = ReadPacket();
            switch (PacketCommand(pkt))
            {
                case CmdReadData: // cmd,len,imageId,offset,length
                case CmdReadData64: // 64 位读请求：cmd,len,imageId,offset,length
                    var request = EdlProbeProtocol.ParseReadRequest(pkt);
                    SendChunk(fs, request.Offset, request.Length);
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
        if (offset < 0 || length < 0 || offset > fs.Length || length > fs.Length - offset)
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
            _ct.ThrowIfCancellationRequested();
            var n = Math.Min(WriteChunkSize, buffer.Length - i);
            try
            {
                _port.Write(buffer, i, n);
            }
            catch (TimeoutException e)
            {
                // A timed-out write may already be partial; replaying it corrupts the protocol frame.
                throw new TimeoutException("写入超时，已停止发送；请确认设备连接和引导文件，必要时重新进入 EDL。", e);
            }
            i += n;
        }
    }

    private void WriteProgrammerBlock(byte[] buffer, int length)
    {
        _ct.ThrowIfCancellationRequested();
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
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            _ct.ThrowIfCancellationRequested();
            if (EdlProbeProtocol.TryTakeSaharaPacket(_saharaBuffer, out var packet)) return packet;
            _saharaBuffer.AddRange(TryReadBytes(250));
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException("等待完整 Sahara 响应超时");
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
            if (EdlProbeProtocol.HasFirehoseCommandResponse(s))
            {
                _firehoseReady = true;
                return s;
            }
        }
        return buf.ToString();
    }

    /// <summary>补一发 getstorageinfo，尽量凑齐型号/容量/LUN 数；未收完整响应时禁止复用会话。
    /// 小米 devprg 认证前只收 nop/sig，会回 ERROR 拒绝——属于预期，别当错误。</summary>
    private void EnrichWithStorageInfo(StringBuilder text)
    {
        try
        {
            var command = $"<?xml version=\"1.0\" ?><data><getstorageinfo MemoryName=\"{_memoryName}\" physical_partition_number=\"0\"/></data>";
            _firehoseReady = false;
            WriteChunked(Encoding.Latin1.GetBytes(command));
            var resp = ReadTextUntilAck(4000);
            text.Append(resp);
            Log("[*] getstorageinfo 响应: " + Clamp(resp, 400));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (!_ct.IsCancellationRequested)
        {
            Log($"[*] getstorageinfo 未响应，当前会话不可复用: {Compact(e.Message)}");
        }
    }

    private void Sleep(int ms)
    {
        if (_ct.WaitHandle.WaitOne(ms)) throw new OperationCanceledException(_ct);
    }

    private void Log(string msg) => _log(msg);

    private static bool HasStorageInfo(EdlStorageInfo info) =>
        info.Type != "未知" || info.Vendor.Length > 0 || info.Model.Length > 0 ||
        info.Serial.Length > 0 || info.SectorSize > 0 || info.TotalBytes > 0 || info.PhysicalPartitions > 0;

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

    private static bool LooksLikeSaharaHello(byte[] data) =>
        PacketCommand(data) == CmdHello
        || (data.Length is > 0 and < 4 && data[0] == CmdHello && data.Skip(1).All(b => b == 0));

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

}
