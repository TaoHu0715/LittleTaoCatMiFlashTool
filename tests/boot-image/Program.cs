using System.Buffers.Binary;
using RomExtractor.Services;

var checks = 0;
var scratch = Path.Combine(Path.GetTempPath(), "boot_image_test_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);

void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + label);
    checks++;
    Console.WriteLine("PASS: " + label);
}

void Put32(byte[] image, int offset, uint value) =>
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);

int Aligned(uint size, int page) => checked((int)(((ulong)size + (uint)page - 1) / (uint)page * (uint)page));

byte[] Modern(uint version, uint kernel = 23, uint ramdisk = 19, uint signature = 0)
{
    var image = new byte[4096 + Aligned(kernel, 4096) + Aligned(ramdisk, 4096) + Aligned(signature, 4096)];
    "ANDROID!"u8.CopyTo(image);
    Put32(image, 8, kernel);
    Put32(image, 12, ramdisk);
    Put32(image, 16, 13u << 25);
    Put32(image, 20, version == 3 ? 1580u : 1584u);
    Put32(image, 40, version);
    if (version == 4) Put32(image, 1580, signature);
    return image;
}

byte[] Legacy(uint version, uint page = 2048)
{
    var image = new byte[checked((int)(page * (version == 0 ? 4 : version == 1 ? 5 : 6)))];
    "ANDROID!"u8.CopyTo(image);
    Put32(image, 8, 23);
    Put32(image, 16, 19);
    Put32(image, 24, 17);
    Put32(image, 36, page);
    Put32(image, 40, version);
    Put32(image, 44, 11u << 25);
    if (version != 0)
    {
        Put32(image, 1632, 13);
        BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(1636), 4 * page);
        Put32(image, 1644, version == 1 ? 1648u : 1660u);
    }
    if (version == 2) Put32(image, 1648, 11);
    return image;
}

byte[] Vendor(uint version, int page = 4096)
{
    var headerSize = version == 3 ? 2112u : 2128u;
    var image = new byte[Aligned(headerSize, page) + page * (version == 3 ? 2 : 4)];
    "VNDRBOOT"u8.CopyTo(image);
    Put32(image, 8, version);
    Put32(image, 12, (uint)page);
    Put32(image, 24, 23);
    Put32(image, 2096, headerSize);
    Put32(image, 2100, 19);
    if (version == 4)
    {
        Put32(image, 2112, 108);
        Put32(image, 2116, 1);
        Put32(image, 2120, 108);
        Put32(image, 2124, 17);
    }
    return image;
}

BootImageProbe.Info? Verify(string name, byte[] image, string? expected, uint? version = null)
{
    var path = Path.Combine(scratch, name);
    File.WriteAllBytes(path, image);
    var info = BootImageProbe.Probe(path);
    Check(info?.Kind == expected, name + " probe kind");
    var detected = AndroidTools.DetectPartition(path);
    var partition = expected is "boot" or "init_boot" or "vendor_boot" ? expected : null;
    Check(detected?.Partition == partition, name + " partition detection agrees");
    if (version.HasValue) Check(info?.HeaderVersion == version, name + " header version");
    return info;
}

try
{
    foreach (var version in new uint[] { 0, 1, 2 })
    {
        var info = Verify($"legacy_v{version}.img", Legacy(version), "boot", version);
        Check(info?.KernelSize == 23 && info.RamdiskSize == 19, $"v{version} legacy sizes");
        Check(BootImageProbe.AndroidMajorFromOsVersion(info!.OsVersion) == 11, $"v{version} legacy OS offset");
    }
    var v2 = Legacy(2);
    Put32(v2, 44, 2);
    Verify("legacy_os_version_2.img", v2, "boot", 2);
    foreach (var version in new uint[] { 3, 4 })
    {
        var info = Verify($"modern_v{version}.img", Modern(version), "boot", version);
        Check(info?.KernelSize == 23 && info.RamdiskSize == 19, $"v{version} modern sizes");
        Check(BootImageProbe.AndroidMajorFromOsVersion(info!.OsVersion) == 13, $"v{version} modern OS offset");
        Verify($"modern_v{version}_no_ramdisk.img", Modern(version, ramdisk: 0), "boot", version);
    }
    Verify("init_boot.img", Modern(4), "boot", 4);
    Verify("init_boot_backup.bin", Legacy(2), "boot", 2);
    Verify("vendor_boot.img", Modern(3), "boot", 3);
    var init = Verify("boot.img", Modern(4, kernel: 0), "init_boot", 4);
    Check(init?.KernelSize == 0 && init.RamdiskSize == 19, "init_boot has ramdisk without kernel");
    Verify("renamed_no_extension", Modern(4, kernel: 0), "init_boot", 4);
    Verify("signed_v4.img", Modern(4, signature: 29), "boot", 4);
    Verify("minimal_payload.img", Modern(4, kernel: 1, ramdisk: 0)[..4097], "boot", 4);

    foreach (var version in new uint[] { 3, 4 })
        Verify($"vendor_v{version}.img", Vendor(version), "vendor_boot", version);
    Verify("vendor_page_2048.img", Vendor(4, 2048), "vendor_boot", 4);
    Verify("boot_vendor_contents.img", Vendor(4), "vendor_boot", 4);

    Verify("boot_empty.img", [], null);
    Verify("boot_wrong_magic.img", new byte[16384], null);
    Verify("init_boot_short.img", Modern(4)[..48], null);
    Verify("boot_short_header.img", Modern(4)[..1583], null);
    Verify("boot_kernel_truncated.img", Modern(4, ramdisk: 0)[..4118], null);
    Verify("boot_ramdisk_truncated.img", Modern(4)[..8210], null);
    Verify("boot_signature_truncated.img", Modern(4, signature: 29)[..12316], null);
    Verify("init_boot_ramdisk_truncated.img", Modern(4, kernel: 0)[..4114], null);
    Verify("empty_v4.img", Modern(4, kernel: 0, ramdisk: 0), null);
    Verify("init_boot_v3_no_kernel.img", Modern(3, kernel: 0), null);
    Verify("boot_future_version.img", Modern(5), null);

    var malformed = Modern(4);
    Put32(malformed, 40, uint.MaxValue);
    Verify("boot_unknown_version.img", malformed, null);
    malformed = Modern(4);
    Put32(malformed, 20, 0);
    Verify("boot_bad_header_size.img", malformed, null);
    malformed = Modern(4);
    Put32(malformed, 8, uint.MaxValue);
    Verify("boot_oversized_kernel.img", malformed, null);
    malformed = Modern(4, kernel: 0);
    Put32(malformed, 12, uint.MaxValue);
    Verify("init_boot_oversized_ramdisk.img", malformed, null);

    foreach (var page in new uint[] { 0, 512, 4095, uint.MaxValue })
    {
        malformed = Legacy(0);
        Put32(malformed, 36, page);
        Verify($"boot_invalid_page_{page}.img", malformed, null);
    }
    malformed = Legacy(2);
    Put32(malformed, 1644, 1632);
    Verify("boot_v2_wrong_header_size.img", malformed, null);
    malformed = Legacy(1);
    BinaryPrimitives.WriteUInt64LittleEndian(malformed.AsSpan(1636), 0);
    Verify("boot_invalid_recovery_dtbo_offset.img", malformed, null);
    Verify("boot_legacy_dtb_truncated.img", Legacy(2)[..10250], null);
    malformed = Legacy(0);
    Put32(malformed, 8, 0);
    Verify("boot_legacy_no_kernel.img", malformed, null);

    malformed = Vendor(4);
    Put32(malformed, 8, 2);
    Verify("vendor_boot_bad_version.img", malformed, null);
    Verify("vendor_boot_short_header.img", Vendor(4)[..2127], null);
    malformed = Vendor(4);
    Put32(malformed, 2096, 2112);
    Verify("vendor_boot_bad_header_size.img", malformed, null);
    malformed = Vendor(4);
    Put32(malformed, 2112, 107);
    Verify("vendor_boot_bad_table_size.img", malformed, null);
    malformed = Vendor(4);
    Put32(malformed, 2112, 100);
    Put32(malformed, 2120, 100);
    Verify("vendor_boot_bad_entry_size.img", malformed, null);
    Verify("vendor_boot_ramdisk_truncated.img", Vendor(4)[..4118], null);
    Verify("vendor_boot_config_truncated.img", Vendor(4)[..16400], null);

    var sparse = new byte[16];
    Put32(sparse, 0, 0xED26FF3A);
    Verify("boot_sparse.img", sparse, "sparse");
    var elf = new byte[16];
    new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }.CopyTo(elf, 0);
    Verify("boot_elf.img", elf, "elf-kernel");
    var missing = Path.Combine(scratch, "missing_init_boot.img");
    Check(BootImageProbe.Probe(missing) is null && AndroidTools.DetectPartition(missing) is null, "missing image is unknown regardless of name");
    MagiskApkChecks.Run(scratch, args);
    Console.WriteLine($"ALL {checks} CHECKS PASSED. Offline only; no adb, fastboot, patching or flashing.");
}
finally
{
    Directory.Delete(scratch, recursive: true);
}
