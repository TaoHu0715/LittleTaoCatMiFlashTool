using System.Text;

namespace RomExtractor.Services.Edl;

/// <summary>
/// Qualcomm Sahara 协议（9008 引导阶段）：握手 → 下发 firehose loader（ELF）→ 等待其运行。
/// 参考 bkerler/edl 的 sahara.py 实现。
/// </summary>
public static class SaharaProtocol
{
    private const uint CMD_HELLO = 0x01;
    private const uint CMD_HELLO_RESP = 0x02;
    private const uint CMD_READ_DATA = 0x03;
    private const uint CMD_END_IMAGE_TX = 0x04;
    private const uint CMD_DONE = 0x05;
    private const uint CMD_DONE_RESP = 0x06;
    private const uint CMD_RESET = 0x07;
    private const uint CMD_MEMORY_DEBUG = 0x08;
    private const uint CMD_MEMORY_READ = 0x09;
    private const uint CMD_CMD_READY = 0x0A;
    private const uint CMD_SWITCH_MODE = 0x0B;
    private const uint CMD_EXECUTE = 0x0C;
    private const uint CMD_EXECUTE_RESP = 0x0D;
    private const uint CMD_EXECUTE_DATA = 0x0E;

    private const uint STATUS_SUCCESS = 0x00;

    /// <summary>
    /// 执行 Sahara：下发 loader 到设备。返回后设备应已运行 firehose。
    /// </summary>
    public static void UploadLoader(WinUsbDevice dev, byte[] loader, Action<string> log, CancellationToken ct)
    {
        // 1) 读 HELLO（设备主动发）
        var (cmd, _, payload) = ReadPacket(dev, ct);
        if (cmd != CMD_HELLO)
            throw new IOException($"Sahara: 期望 HELLO，收到 0x{cmd:X2}（设备可能不在 9008 模式）");

        uint version = BitConverter.ToUInt32(payload, 0);
        uint minVersion = BitConverter.ToUInt32(payload, 4);
        uint maxWriteSize = BitConverter.ToUInt32(payload, 8);
        uint mode = BitConverter.ToUInt32(payload, 12);
        log($"[Sahara] HELLO: version={version} min={minVersion} maxWrite={maxWriteSize} mode={mode}");

        // 2) 回 HELLO_RESP（协商到 <=2 的版本，兼容性最好）
        var respVersion = Math.Min(version, 2u);
        var resp = new byte[respVersion == 2 ? 16 : 12];
        WriteU32(resp, 0, respVersion);
        WriteU32(resp, 4, Math.Min(minVersion, respVersion));
        WriteU32(resp, 8, maxWriteSize == 0 ? 0x1000 : maxWriteSize);
        if (respVersion == 2) WriteU32(resp, 12, 0);
        SendPacket(dev, CMD_HELLO_RESP, resp);
        log($"[Sahara] 已回 HELLO_RESP (version={respVersion})");

        // 3) 循环：响应 READ_DATA，直到 DONE
        long totalSent = 0;
        var seenCmdReady = false;
        var guard = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (++guard > 100000) throw new IOException("Sahara: 循环次数异常");

            var (pcmd, plen, ppayload) = ReadPacket(dev, ct);
            switch (pcmd)
            {
                case CMD_READ_DATA:
                {
                    // payload: image_id(u32) + offset(u64) + length(u32)
                    var imageId = BitConverter.ToUInt32(ppayload, 0);
                    var offset = BitConverter.ToUInt64(ppayload, 4);
                    var length = BitConverter.ToUInt32(ppayload, 12);
                    if (offset + length > (ulong)loader.Length)
                        throw new IOException($"Sahara: READ_DATA 越界 offset={offset} len={length} file={loader.Length}");

                    var chunk = new byte[length];
                    Array.Copy(loader, (long)offset, chunk, 0, (int)length);
                    SendPacket(dev, CMD_READ_DATA, chunk);
                    totalSent += length;
                    if (totalSent % (1 << 20) < length)
                        log($"[Sahara] 已下发 {totalSent / 1024} KB / {loader.Length / 1024} KB (img={imageId})");
                    break;
                }
                case CMD_END_IMAGE_TX:
                {
                    var imageId = BitConverter.ToUInt32(ppayload, 0);
                    var status = BitConverter.ToUInt32(ppayload, 4);
                    log($"[Sahara] END_OF_IMAGE: image={imageId} status=0x{status:X2}");
                    if (status != STATUS_SUCCESS)
                        throw new IOException($"Sahara: 镜像传输失败 status=0x{status:X2}");
                    break;
                }
                case CMD_DONE:
                {
                    log("[Sahara] DONE，回 DONE_RESP");
                    SendPacket(dev, CMD_DONE_RESP, Array.Empty<byte>());
                    return;
                }
                case CMD_CMD_READY:
                {
                    seenCmdReady = true;
                    log("[Sahara] CMD_READY");
                    // 回一个 CMD_READY 确认（部分实现需要）
                    SendPacket(dev, CMD_CMD_READY, Array.Empty<byte>());
                    break;
                }
                case CMD_SWITCH_MODE:
                {
                    log("[Sahara] SWITCH_MODE");
                    break;
                }
                case CMD_EXECUTE:
                case CMD_EXECUTE_RESP:
                case CMD_EXECUTE_DATA:
                {
                    log($"[Sahara] 执行相关命令 0x{pcmd:X2}");
                    break;
                }
                case CMD_MEMORY_DEBUG:
                case CMD_MEMORY_READ:
                {
                    log($"[Sahara] 内存调试命令 0x{pcmd:X2}（忽略）");
                    break;
                }
                default:
                    log($"[Sahara] 未知命令 0x{pcmd:X2} len={plen}（忽略）");
                    break;
            }

            // 某些设备发完 END_OF_IMAGE 后直接开始 firehose（不再发 DONE），这里给一次机会
            if (seenCmdReady && totalSent >= loader.Length) return;
        }
    }

    // ==================== 底层 ====================

    private static (uint cmd, uint len, byte[] payload) ReadPacket(WinUsbDevice dev, CancellationToken ct)
    {
        var hdr = new byte[8];
        var got = dev.ReadExact(hdr, 8);
        if (got < 8) throw new IOException($"Sahara: 读取包头失败（收到 {got} 字节）");
        var cmd = BitConverter.ToUInt32(hdr, 0);
        var len = BitConverter.ToUInt32(hdr, 4);
        var payload = Array.Empty<byte>();
        if (len > 0)
        {
            if (len > 4 * 1024 * 1024) throw new IOException($"Sahara: 包长度异常 {len}");
            payload = new byte[len];
            var p = dev.ReadExact(payload, (int)len);
            if (p < (int)len) throw new IOException($"Sahara: 负载读取不全（{p}/{len}）");
        }
        return (cmd, len, payload);
    }

    private static void SendPacket(WinUsbDevice dev, uint cmd, byte[] payload)
    {
        var hdr = new byte[8];
        WriteU32(hdr, 0, cmd);
        WriteU32(hdr, 4, (uint)payload.Length);
        dev.Write(hdr);
        if (payload.Length > 0) dev.Write(payload);
    }

    private static void WriteU32(byte[] b, int off, uint v) => BitConverter.GetBytes(v).CopyTo(b, off);
}
