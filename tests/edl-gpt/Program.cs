using System.Buffers.Binary;
using System.Text;
using RomExtractor.Services.Edl;

var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
    checks++;
}

static uint Crc32(ReadOnlySpan<byte> data)
{
    var value = uint.MaxValue;
    foreach (var b in data)
    {
        value ^= b;
        for (var i = 0; i < 8; i++)
            value = (value >> 1) ^ (0xEDB88320u & (0u - (value & 1)));
    }
    return ~value;
}

static void U32(Span<byte> data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(offset, 4), value);
static void U64(Span<byte> data, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(offset, 8), value);

static void HeaderChecksum(byte[] data, int sectorSize)
{
    var header = data.AsSpan(sectorSize, 92);
    U32(header, 16, 0);
    U32(header, 16, Crc32(header));
}

static void Checksums(byte[] data, int sectorSize)
{
    var header = data.AsSpan(sectorSize, 92);
    var entryLba = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(72, 8));
    var count = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(80, 4));
    var entrySize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(84, 4));
    U32(header, 88, Crc32(data.AsSpan((int)entryLba * sectorSize, checked((int)(count * entrySize)))));
    HeaderChecksum(data, sectorSize);
}

static byte[] Gpt(int size, uint count = 128, uint entrySize = 128, ulong entryLba = 2)
{
    var entrySectors = (count * entrySize + (uint)size - 1) / (uint)size;
    var primarySectors = checked((int)entryLba + (int)entrySectors);
    var data = new byte[checked(primarySectors * size)];
    var header = data.AsSpan(size, 92);
    "EFI PART"u8.CopyTo(header);
    U32(header, 8, 0x10000);
    U32(header, 12, 92);
    U64(header, 24, 1);
    U64(header, 32, 999999);
    U64(header, 40, (ulong)primarySectors);
    U64(header, 48, 999999 - entrySectors - 1);
    U64(header, 72, entryLba);
    U32(header, 80, count);
    U32(header, 84, entrySize);
    var entry = data.AsSpan(checked((int)entryLba * size), (int)entrySize);
    new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7").TryWriteBytes(entry);
    U64(entry, 32, 2048);
    U64(entry, 40, 4095);
    Encoding.Unicode.GetBytes("boot_a").CopyTo(entry.Slice(56));
    Checksums(data, size);
    return data;
}

static void BackupChecksum(byte[] header)
{
    U32(header, 16, 0);
    U32(header, 16, Crc32(header.AsSpan(0, (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4)))));
}

static byte[] BackupHeader(byte[] primary, int sectorSize, ulong? entryLba = null)
{
    var header = primary.AsSpan(sectorSize, sectorSize).ToArray();
    var backupLba = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32, 8));
    var count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80, 4));
    var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84, 4));
    var entrySectors = ((ulong)count * size + (ulong)sectorSize - 1) / (ulong)sectorSize;
    U64(header, 24, backupLba);
    U64(header, 32, 1);
    U64(header, 72, entryLba ?? backupLba - entrySectors);
    BackupChecksum(header);
    return header;
}

void Reject(byte[] data, int hint, string message)
{
    try { EdlGptGeometry.Parse(data, hint); }
    catch (InvalidDataException) { Check(true, message); return; }
    throw new InvalidOperationException("FAIL: " + message);
}

void RejectBackup(byte[] primary, byte[] backup, string message)
{
    try { EdlGptGeometry.GetBackupRegion(primary, backup); }
    catch (InvalidDataException) { Check(true, message); return; }
    throw new InvalidOperationException("FAIL: " + message);
}

var emmc = EdlGptGeometry.Parse(Gpt(512), 4096)!;
Check(emmc.SectorSize == 512, "512-byte GPT is detected despite a 4096-byte hint");
Check(emmc.PrimarySectors == 34 && emmc.BackupSectors == 33, "512-byte GPT tables use 34/33 sectors instead of 6/5");
Check(emmc.BackupStartSector == 999967, "512-byte backup location follows array size");
Check(emmc.Partitions.Count == 1 && emmc.Partitions[0].SizeBytes == 1048576, "512-byte partition capacity is not multiplied by eight");
Check(emmc.Partitions[0].FirstLba == 2048 && emmc.Partitions[0].LastLba == 4095, "partition start and inclusive end are retained");
Check(emmc.Partitions[0].Name == "boot_a", "partition label is decoded from UTF-16");
Check(emmc.Partitions[0].TypeGuid == "EBD0A0A2-B9E5-4433-87C0-68B6B72699C7", "partition GUID byte order is preserved");

var ufs = EdlGptGeometry.Parse(Gpt(4096), 512)!;
Check(ufs.SectorSize == 4096, "4096-byte GPT is detected despite a 512-byte hint");
Check(ufs.PrimarySectors == 6 && ufs.BackupSectors == 5, "standard UFS GPT retains its 6/5-sector geometry");
Check(ufs.Partitions[0].SizeBytes == 8388608 && ufs.Partitions[0].NumSectors == 2048, "UFS partition capacity uses the detected logical block size");

var extended = EdlGptGeometry.Parse(Gpt(4096, 256, 256))!;
Check(extended.PrimarySectors == 18 && extended.BackupSectors == 17, "larger GPT arrays compute primary and backup lengths dynamically");
Check(extended.BackupStartSector == 999983, "larger backup arrays are placed immediately before their header");
var shifted = EdlGptGeometry.Parse(Gpt(512, 128, 128, 3))!;
Check(shifted.PrimarySectors == 35 && shifted.Partitions[0].SizeBytes == 1048576, "partition arrays need not begin at LBA2");
Check(EdlGptGeometry.Parse(new byte[8192]) is null, "a LUN without a GPT is distinguishable from a damaged GPT");
Check(EdlGptGeometry.Parse("EFI PART"u8.ToArray()) is null, "a stray GPT signature at byte zero is not a primary disk GPT");

var corruptHeader = Gpt(4096);
corruptHeader[4096 + 32] ^= 1;
Reject(corruptHeader, 4096, "header CRC damage cannot produce trusted geometry");
var corruptEntries = Gpt(4096);
corruptEntries[8192 + 56] ^= 1;
Reject(corruptEntries, 4096, "partition array CRC damage cannot produce trusted geometry");
Reject(Gpt(4096)[..12000], 4096, "truncated arrays are rejected rather than returning partial partitions");
var reversed = Gpt(4096);
U64(reversed.AsSpan(8192), 40, 100);
Checksums(reversed, 4096);
Reject(reversed, 4096, "reversed partition LBAs cannot create negative capacities");
var outside = Gpt(4096);
U64(outside.AsSpan(8192), 40, 1000000);
Checksums(outside, 4096);
Reject(outside, 4096, "partition end outside the usable range is rejected");
var partlyStale = Gpt(4096);
var secondEntry = partlyStale.AsSpan(8192 + 128, 128);
new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7").TryWriteBytes(secondEntry);
U64(secondEntry, 32, 5000);
U64(secondEntry, 40, 5999);
var thirdEntry = partlyStale.AsSpan(8192 + 256, 128);
new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7").TryWriteBytes(thirdEntry);
U64(thirdEntry, 32, 1000000);
U64(thirdEntry, 40, 1001000);
Checksums(partlyStale, 4096);
Reject(partlyStale, 4096, "strict GPT parsing rejects any out-of-range entry");
var filtered = EdlGptGeometry.Parse(partlyStale, 4096, skipInvalidEntries: true)!;
Check(filtered.Partitions.Count == 2 && filtered.Partitions.Any(p => p.FirstLba == 2048)
    && filtered.Partitions.Any(p => p.FirstLba == 5000),
    "EDL recovery mode can skip isolated stale entries without losing valid partitions");
var overlap = Gpt(4096);
overlap.AsSpan(8192, 128).CopyTo(overlap.AsSpan(8192 + 128, 128));
Checksums(overlap, 4096);
Reject(overlap, 4096, "overlapping partitions are rejected");
var unsigned = Gpt(4096);
U64(unsigned.AsSpan(8192), 32, ulong.MaxValue);
Checksums(unsigned, 4096);
Reject(unsigned, 4096, "unsigned LBA overflow is rejected");

var largeArray = Gpt(4096, 4096);
var first128 = largeArray[..(128 * 4096)];
Check(EdlGptGeometry.GetRequiredPrimaryBytes(first128) == largeArray.LongLength, "header-only inspection requests enough bytes for arrays larger than the initial read");
Reject(first128, 4096, "a valid large GPT cannot be silently reduced to its initially read entries");
Check(EdlGptGeometry.Parse(largeArray)!.Partitions[0].SizeBytes == 8388608, "the full larger GPT parses after the requested extra bytes are read");
Check(EdlGptGeometry.GetRequiredPrimaryBytes(Gpt(512)[..1024], 4096) == 34 * 512, "header-only inspection detects 512-byte geometry under an incorrect hint");
Check(EdlGptGeometry.GetRequiredPrimaryBytes(new byte[8192]) is null, "header-only inspection distinguishes a LUN without GPT");
try
{
    EdlGptGeometry.GetRequiredPrimaryBytes(corruptHeader);
    throw new InvalidOperationException("FAIL: header-only inspection must validate CRC");
}
catch (InvalidDataException) { Check(true, "header-only inspection validates header CRC before requesting another read"); }

var excessiveCount = Gpt(4096);
U32(excessiveCount.AsSpan(4096), 80, uint.MaxValue);
HeaderChecksum(excessiveCount, 4096);
Reject(excessiveCount, 4096, "unbounded entry counts cannot overflow array calculations");
var excessiveEntrySize = Gpt(4096);
U32(excessiveEntrySize.AsSpan(4096), 84, uint.MaxValue);
HeaderChecksum(excessiveEntrySize, 4096);
Reject(excessiveEntrySize, 4096, "unbounded entry sizes are rejected before array arithmetic");
var hugeDevice = Gpt(4096);
U64(hugeDevice.AsSpan(4096), 32, (ulong)long.MaxValue);
HeaderChecksum(hugeDevice, 4096);
Reject(hugeDevice, 4096, "logical device capacity cannot overflow supported byte offsets");
var shortHeader = new byte[4096 + 8];
"EFI PART"u8.CopyTo(shortHeader.AsSpan(4096));
Reject(shortHeader, 4096, "a truncated GPT header cannot be read past its input buffer");
Check(EdlGptGeometry.Parse(Gpt(512), 123)!.SectorSize == 512, "an invalid sector-size hint cannot suppress a valid GPT");

var primary512 = Gpt(512);
Check(EdlGptGeometry.GetBackupRegion(primary512, BackupHeader(primary512, 512), 4096) == (999967L, 33L),
    "paired backup headers retain 512-byte geometry despite a 4096-byte hint");
var primary4096 = Gpt(4096);
Check(EdlGptGeometry.GetBackupRegion(primary4096, BackupHeader(primary4096, 4096), 512) == (999995L, 5L),
    "paired backup headers retain 4096-byte geometry despite a 512-byte hint");
var noncontiguous = Gpt(4096, 256, 256);
U64(noncontiguous.AsSpan(4096), 48, 999900);
HeaderChecksum(noncontiguous, 4096);
var noncontiguousBackup = BackupHeader(noncontiguous, 4096, 999972);
Check(EdlGptGeometry.GetBackupRegion(noncontiguous, noncontiguousBackup) == (999972L, 28L),
    "backup regions start at the actual array LBA and include a gap before the header");
var backupTemplate = BackupHeader(primary4096, 4096);
RejectBackup(primary4096, backupTemplate[..91], "truncated backup headers cannot produce a writable region");
var badBackupCrc = backupTemplate.ToArray();
badBackupCrc[32] ^= 1;
RejectBackup(primary4096, badBackupCrc, "backup header CRC is checked before pairing metadata");
var badBackupSignature = backupTemplate.ToArray();
badBackupSignature[0] ^= 1;
BackupChecksum(badBackupSignature);
RejectBackup(primary4096, badBackupSignature, "a valid CRC cannot hide an invalid backup GPT signature");
foreach (var (offset, value, description) in new (int, ulong, string)[]
{
    (24, 999998, "backup CurrentLBA must match the primary AlternateLBA"),
    (32, 2, "backup AlternateLBA must point to the primary header"),
    (40, 7, "backup first usable LBA must match the primary header"),
    (48, 999990, "backup last usable LBA must match the primary header"),
    (72, 999994, "backup arrays cannot overlap the usable partition range"),
    (72, 999999, "backup arrays cannot begin at their own header"),
    (72, 999997, "backup arrays cannot extend beyond their own header"),
    (72, 1000001, "backup arrays cannot begin beyond their own header"),
    (72, ulong.MaxValue, "unsigned backup LBA overflow is rejected"),
})
{
    var changed = backupTemplate.ToArray();
    U64(changed, offset, value);
    BackupChecksum(changed);
    RejectBackup(primary4096, changed, description);
}
var differentDisk = backupTemplate.ToArray();
differentDisk[56] ^= 1;
BackupChecksum(differentDisk);
RejectBackup(primary4096, differentDisk, "backup headers from a different disk GUID are rejected");
foreach (var (offset, value, description) in new (int, uint, string)[]
{
    (80, 64, "backup partition entry counts must match the primary header"),
    (84, 256, "backup partition entry sizes must match the primary header"),
    (88, 0, "backup declared entry CRC must match the verified primary array"),
})
{
    var changed = backupTemplate.ToArray();
    U32(changed, offset, value);
    BackupChecksum(changed);
    RejectBackup(primary4096, changed, description);
}
RejectBackup(corruptHeader, backupTemplate, "backup pairing also verifies the primary header CRC");
RejectBackup(corruptEntries, backupTemplate, "backup pairing also verifies the primary entry array CRC");
RejectBackup(new byte[8192], backupTemplate, "a backup header alone cannot create a disk geometry");
var maximumSpan = Gpt(4096);
U64(maximumSpan.AsSpan(4096), 32, (ulong)long.MaxValue);
HeaderChecksum(maximumSpan, 4096);
RejectBackup(maximumSpan, BackupHeader(maximumSpan, 4096),
    "backup region byte-offset overflow is rejected before returning a range");

Console.WriteLine($"ALL {checks} CHECKS PASSED. Synthetic GPT bytes only; no COM or device commands.");
