namespace RomExtractor.Services;

internal static class RootImageSelection
{
    internal static List<string> PickParts(ISet<string> available, string provider)
    {
        if (provider == "apatch")
            return available.Contains("boot") ? ["boot"] : [];

        if (available.Contains("init_boot")) return ["init_boot"];
        if (available.Contains("boot")) return ["boot"];
        return [];
    }

    internal static string? SelectExtractedImage(string outputDir, IReadOnlyList<string> selectedParts)
    {
        foreach (var part in selectedParts)
        {
            if (part is not ("boot" or "init_boot")) continue;
            var path = Path.Combine(outputDir, part + ".img");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    internal static (string Partition, string Reason) ResolveTarget(string path, string provider)
    {
        var info = BootImageProbe.Probe(path);
        if (info is null || info.Kind is not ("boot" or "init_boot"))
            throw new InvalidDataException("无法识别有效的 boot / init_boot 镜像，已停止修补和刷入。");
        if (provider == "apatch" && (info.Kind != "boot" || info.KernelSize <= 0))
            throw new InvalidDataException("APatch 需要包含内核的 boot 镜像，不能使用 init_boot 镜像。");

        return (info.Kind, $"镜像头 v{info.HeaderVersion}，kernel_size={info.KernelSize}，ramdisk_size={info.RamdiskSize}");
    }

    internal static (string Partition, string Reason) ValidatePatchedImage(
        string path, string provider, string expectedPartition)
    {
        var result = ResolveTarget(path, provider);
        if (result.Partition != expectedPartition)
            throw new InvalidDataException(
                $"输入镜像分区为 {expectedPartition}，修补产物分区为 {result.Partition}，分区不符，已停止刷入。");
        return result;
    }
}
