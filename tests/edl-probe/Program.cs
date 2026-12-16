using System.Buffers.Binary;
using RomExtractor.Services.Edl;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
    checks++;
}

void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidDataException) { Check(true, message); return; }
    throw new InvalidOperationException("FAIL: " + message);
}

static void U32(byte[] data, int offset, uint value) =>
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset, 4), value);
static void U64(byte[] data, int offset, ulong value) =>
    BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset, 8), value);
static byte[] Packet(uint command, int length)
{
    var data = new byte[length];
    U32(data, 0, command);
    U32(data, 4, (uint)length);
    return data;
}

var read32 = Packet(3, 20);
U32(read32, 8, 13);
U32(read32, 12, 0x123456);
U32(read32, 16, 0x4000);
Check(EdlProbeProtocol.ParseReadRequest(read32) == (0x123456L, 0x4000),
    "32-bit read ignores image ID and reads offset/length from bytes 12/16");
var read64 = Packet(18, 32);
U64(read64, 8, 13);
U64(read64, 16, 0x123456789);
U64(read64, 24, 0x8000);
Check(EdlProbeProtocol.ParseReadRequest(read64) == (0x123456789L, 0x8000),
    "64-bit read keeps offsets above uint32");
U64(read64, 24, (ulong)int.MaxValue + 1);
Reject(() => EdlProbeProtocol.ParseReadRequest(read64), "oversized read length is rejected");
U64(read64, 24, 0x8000);
U64(read64, 16, (ulong)long.MaxValue + 1);
Reject(() => EdlProbeProtocol.ParseReadRequest(read64), "oversized read offset is rejected");
Reject(() => EdlProbeProtocol.ParseReadRequest(read32[..16]), "truncated read packet is rejected");
var invalidRead = read32.ToArray();
U32(invalidRead, 4, 24);
Reject(() => EdlProbeProtocol.ParseReadRequest(invalidRead), "declared read length must match its frame");
Reject(() => EdlProbeProtocol.ParseReadRequest(Packet(1, 48)), "hello cannot be misread as a file read");

var buffer = new List<byte>(read32[..3]);
Check(!EdlProbeProtocol.TryTakeSaharaPacket(buffer, out _) && buffer.Count == 3,
    "a fragmented command is buffered without consumption");
buffer.AddRange(read32[3..10]);
Check(!EdlProbeProtocol.TryTakeSaharaPacket(buffer, out _) && buffer.Count == 10,
    "a fragmented body waits for the declared packet size");
var done = Packet(6, 12);
buffer.AddRange(read32[10..]);
buffer.AddRange(done);
Check(EdlProbeProtocol.TryTakeSaharaPacket(buffer, out var first) && first.SequenceEqual(read32),
    "a coalesced receive yields exactly the first frame");
Check(EdlProbeProtocol.TryTakeSaharaPacket(buffer, out var second) && second.SequenceEqual(done) && buffer.Count == 0,
    "the next coalesced frame is retained intact");
var invalidFrame = Packet(3, 8);
U32(invalidFrame, 4, 7);
Reject(() => EdlProbeProtocol.TryTakeSaharaPacket(new List<byte>(invalidFrame), out _),
    "frame lengths smaller than the header are rejected");
U32(invalidFrame, 4, 1_048_577);
Reject(() => EdlProbeProtocol.TryTakeSaharaPacket(new List<byte>(invalidFrame), out _),
    "unbounded frame lengths cannot cause unbounded buffering");

Check(!EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value=\"ACK\"/>"),
    "ACK is not accepted before the complete XML frame arrives");
Check(EdlProbeProtocol.HasFirehoseCommandResponse("banner<data><response rawmode='false' value='ACK'/></data>"),
    "complete ACK accepts single quotes and arbitrary attribute order");
Check(EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value=\"NAK\" /></data>"),
    "a complete NAK still confirms the XML firehose protocol");
Check(!EdlProbeProtocol.HasFirehoseCommandResponse("<data><log value=\"ACK\"/></data>"),
    "a log mentioning ACK does not confirm firehose");
Check(!EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value='ACK'></data>"),
    "malformed XML cannot confirm firehose");
Check(EdlProbeProtocol.HasFirehoseCommandResponse("<data><log value='boot'/></data><data><response value='ACK'/></data>"),
    "multiple XML frames can precede the complete response");
Check(!EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value='ACK' rawmode='true'/></data>"),
    "an ACK starting a raw transfer does not confirm XML command mode");
Check(EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value='ACK' rawmode='0'/></data>"),
    "numeric false rawmode confirms XML command mode");
Check(!EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value='ACK'/></data><data><response value='ACK' rawmode='1'/></data>"),
    "a later raw-transfer response overrides an earlier command-mode response");
Check(EdlProbeProtocol.HasFirehoseCommandResponse("<data><response value='ACK' rawmode='true'/></data><data><response value='ACK' rawmode='false'/></data>"),
    "a final command-mode response confirms the end of a raw transfer");

var ufs = EdlStorageInfoParser.Parse("{\"storage_info\":{\"total_blocks\":1000,\"block_size\":4096,\"num_physical\":6,\"mem_type\":\"ufs\",\"prod_name\":\"KLUD\",\"serial_num\":1234}}");
Check(ufs.SectorSize == 4096 && ufs.TotalBytes == 4_096_000, "UFS capacity uses its reported 4096-byte blocks");
Check(ufs.Type == "UFS" && ufs.Model == "KLUD" && ufs.PhysicalPartitions == 6 && ufs.Serial == "0x4D2",
    "nested storage metadata retains type, model, LUN count, and serial");
var ufs512 = EdlStorageInfoParser.Parse("{\"total_blocks\":\"1000\",\"block_size\":\"512\",\"mem_type\":\"UFS\"}");
Check(ufs512.SectorSize == 512 && ufs512.TotalBytes == 512_000, "UFS is not assumed to use 4096-byte blocks");
var emmc = EdlStorageInfoParser.Parse("{\"total_blocks\":1024,\"block_size\":512,\"mem_type\":\"emmc\"}");
Check(emmc.Type == "eMMC" && emmc.TotalBytes == 524_288 && emmc.SectorSize == 512,
    "eMMC capacity uses 512-byte logical blocks");
var attrs = EdlStorageInfoParser.Parse("<log block_size=\"512\" total_blocks=\"0x100\" storage_type=\"emmc\"/>");
Check(attrs.SectorSize == 512 && attrs.TotalBytes == 131_072 && attrs.Type == "eMMC",
    "XML attributes and hexadecimal counts are recognized");
var escaped = EdlStorageInfoParser.Parse("<log value=\"{&quot;block_size&quot;:4096,&quot;total_blocks&quot;:2000}\"/>");
Check(escaped.SectorSize == 4096 && escaped.TotalBytes == 8_192_000, "HTML-escaped JSON log payloads are decoded");
var textInfo = EdlStorageInfoParser.Parse("INFO: ufs: SAMSUNG KLUD\nLogical Block Size: 0x1000\nLogical Block Count: 0x10000\nChip serial num (123ABC)");
Check(textInfo.SectorSize == 4096 && textInfo.TotalBytes == 268_435_456,
    "text block size and count support hexadecimal values");
Check(textInfo.Vendor == "SAMSUNG" && textInfo.Model == "KLUD" && textInfo.Serial == "123ABC",
    "boot banner metadata is retained");
var decimalText = EdlStorageInfoParser.Parse("Logical Block Size: 512\nLogical Block Count: 1000");
Check(decimalText.SectorSize == 512 && decimalText.TotalBytes == 512_000,
    "text capacity also supports decimal values");
foreach (var badSize in new[] { 0, 513, 131072 })
{
    var unknown = EdlStorageInfoParser.Parse($"{{\"total_blocks\":1000,\"block_size\":{badSize}}}");
    Check(unknown.SectorSize == 0 && unknown.TotalBytes == 0, $"invalid block size {badSize} leaves capacity unknown");
}
var missingSize = EdlStorageInfoParser.Parse("Logical Block Count: 1000");
Check(missingSize.SectorSize == 0 && missingSize.TotalBytes == 0,
    "a block count alone is never multiplied by an assumed 4096");
var overflow = EdlStorageInfoParser.Parse("{\"total_blocks\":9223372036854775807,\"block_size\":4096}");
Check(overflow.SectorSize == 4096 && overflow.TotalBytes == 0, "overflowing capacity cannot become negative or wrapped");
var capability = EdlStorageInfoParser.Parse("<log value=\"INFO: Supported Functions: ufs emmc nop\"/>");
Check(capability.Type == "未知", "supported function names are not mistaken for the detected memory type");
var alternateSize = EdlStorageInfoParser.Parse("<data SECTOR_SIZE_IN_BYTES=\"512\" total_blocks=\"1000\"/>");
Check(alternateSize.SectorSize == 512 && alternateSize.TotalBytes == 512_000,
    "the standard sector-size XML attribute is recognized");

using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try
    {
        EdlSerialProbe.ProbeConnection("NO_SERIAL_PORT_SHOULD_BE_OPENED", null, _ => { }, cancelled.Token);
        throw new InvalidOperationException("FAIL: a cancelled probe must not try to open a serial port");
    }
    catch (OperationCanceledException e)
    {
        Check(e.CancellationToken == cancelled.Token,
            "an already cancelled probe exits before constructing or opening a serial port");
    }
}

Console.WriteLine($"{checks} EDL probe checks passed. No serial port was opened.");

namespace RomExtractor.Services.Edl
{
    public record EdlStorageInfo(string Type, string Vendor, string Model, long TotalBytes,
        string Serial, int PhysicalPartitions, int SectorSize = 0);
}
