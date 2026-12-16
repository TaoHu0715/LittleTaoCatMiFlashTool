using System.Buffers.Binary;
using System.Text;
using RomExtractor.Services;

static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException(message);
}

static void WriteImage(string path, uint kernelSize, uint ramdiskSize)
{
    var header = new byte[4096];
    Encoding.ASCII.GetBytes("ANDROID!").CopyTo(header, 0);
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), kernelSize);
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), ramdiskSize);
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 1584);
    BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), 4);
    using var file = File.Create(path);
    file.Write(header);
    file.SetLength(4096L + ((kernelSize + 4095L) / 4096 * 4096)
        + ((ramdiskSize + 4095L) / 4096 * 4096));
}

var both = new HashSet<string> { "boot", "init_boot", "vendor_boot" };
Check(RootImageSelection.PickParts(both, "magisk").SequenceEqual(["init_boot"]),
    "Magisk should select init_boot when the package contains it.");
Check(RootImageSelection.PickParts(both, "kernelsu").SequenceEqual(["init_boot"]),
    "KernelSU should select init_boot when the package contains it.");
Check(RootImageSelection.PickParts(new HashSet<string> { "boot" }, "sukisu")
    .SequenceEqual(["boot"]), "Fall back to the available boot image.");
Check(RootImageSelection.PickParts(both, "apatch").SequenceEqual(["boot"]),
    "APatch must select boot even when the package contains init_boot.");
Check(RootImageSelection.PickParts(new HashSet<string> { "init_boot" }, "apatch").Count == 0,
    "APatch must not fall back to init_boot.");
Check(RootImageSelection.PickParts(new HashSet<string> { "vendor_boot" }, "magisk").Count == 0,
    "Unsupported partitions must not be selected.");

var root = Path.Combine(Path.GetTempPath(), "taocat-root-image-selection-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var boot = Path.Combine(root, "boot.img");
    var initBoot = Path.Combine(root, "init_boot.img");
    WriteImage(initBoot, 0, 4096);
    Check(RootImageSelection.SelectExtractedImage(root, ["boot"]) is null,
        "A stale unselected init_boot must not stand in for a missing boot extraction.");
    WriteImage(boot, 4096, 4096);
    Check(RootImageSelection.SelectExtractedImage(root, ["boot"]) == boot,
        "The selected boot image must win over a stale init_boot.");
    Check(RootImageSelection.SelectExtractedImage(root, ["init_boot", "boot"]) == initBoot,
        "Selected partition order must be preserved.");
    Check(RootImageSelection.SelectExtractedImage(root, ["vendor_boot"]) is null,
        "Unselected supported images must not be scanned as a fallback.");

    Check(RootImageSelection.ResolveTarget(boot, "magisk").Partition == "boot",
        "A v4 image containing a kernel is boot.");
    Check(RootImageSelection.ResolveTarget(initBoot, "kernelsu").Partition == "init_boot",
        "A v4 ramdisk-only image is init_boot.");
    Check(RootImageSelection.ResolveTarget(boot, "apatch").Partition == "boot",
        "APatch should accept a valid boot image containing a kernel.");
    Check(RootImageSelection.ValidatePatchedImage(boot, "magisk", "boot").Partition == "boot",
        "A boot patch must keep the boot partition.");
    Check(RootImageSelection.ValidatePatchedImage(initBoot, "magisk", "init_boot").Partition == "init_boot",
        "An init_boot patch must keep the init_boot partition.");
    Reject(() => RootImageSelection.ValidatePatchedImage(initBoot, "magisk", "boot"),
        "A boot input must not produce an init_boot image for flashing.");
    Reject(() => RootImageSelection.ValidatePatchedImage(boot, "magisk", "init_boot"),
        "An init_boot input must not produce a boot image for flashing.");
    Reject(() => RootImageSelection.ResolveTarget(initBoot, "apatch"),
        "APatch must reject a kernel-free init_boot image.");

    var wrongBootName = Path.Combine(root, "init_boot_renamed.img");
    var wrongInitBootName = Path.Combine(root, "boot_renamed.img");
    File.Copy(boot, wrongBootName);
    File.Copy(initBoot, wrongInitBootName);
    Check(RootImageSelection.ResolveTarget(wrongBootName, "magisk").Partition == "boot",
        "The filename must not change a boot image into init_boot.");
    Check(RootImageSelection.ResolveTarget(wrongInitBootName, "magisk").Partition == "init_boot",
        "The filename must not change init_boot into boot.");

    var unsupported = Path.Combine(root, "vendor_boot.img");
    File.WriteAllBytes(unsupported, Encoding.ASCII.GetBytes("VNDRBOOT" + new string('\0', 4088)));
    Reject(() => RootImageSelection.ResolveTarget(unsupported, "magisk"),
        "Unsupported vendor_boot images must be rejected.");
    var unknown = Path.Combine(root, "unknown.img");
    File.WriteAllBytes(unknown, new byte[4096]);
    Reject(() => RootImageSelection.ResolveTarget(unknown, "magisk"),
        "Unknown data must not be guessed as init_boot.");
    Reject(() => RootImageSelection.ValidatePatchedImage(unknown, "magisk", "boot"),
        "A corrupt patch output must not be accepted for flashing.");
    Reject(() => RootImageSelection.ResolveTarget(Path.Combine(root, "missing.img"), "magisk"),
        "Missing images must not be guessed as init_boot.");
}
finally
{
    Directory.Delete(root, true);
}

Console.WriteLine("PASS Root image selection respects package partitions, provider constraints, selected extraction results, and image content.");
