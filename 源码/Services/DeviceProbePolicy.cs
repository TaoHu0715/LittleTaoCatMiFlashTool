namespace RomExtractor.Services;

[Flags]
public enum DeviceProbeProtocols
{
    None = 0,
    Adb = 1,
    Fastboot = 2,
    Both = Adb | Fastboot
}

public static class DeviceProbePolicy
{
    public const int MaxEmptyProbeAttempts = 5;
    public static readonly TimeSpan EmptyProbeRecoveryInterval = TimeSpan.FromSeconds(5);

    public static string? Classify(string pnp, string name, IEnumerable<string>? compatibleIds = null)
    {
        var upper = pnp.ToUpperInvariant();
        var nameLower = name.ToLowerInvariant();

        if (nameLower.Contains("9008") || nameLower.Contains("qdloader")
            || upper.Contains("VID_05C6&PID_9008") || upper.Contains("VID_05C6&PID_9006")
            || upper.Contains("VID_05C6&PID_900E"))
            return "9008";

        if (nameLower.Contains("mediatek usb port") || nameLower.Contains("mtk usb port")
            || nameLower.Contains("vcom") || nameLower.Contains("preloader") || nameLower.Contains("brom")
            || upper.Contains("VID_0E8D&PID_0003") || upper.Contains("VID_0E8D&PID_0023")
            || upper.Contains("VID_0E8D&PID_2000"))
            return "MTK";

        if (nameLower.Contains("fastboot") || nameLower.Contains("bootloader"))
            return "Fastboot";

        if (compatibleIds?.Any(id => string.Equals(id, @"USB\Class_FF&SubClass_42&Prot_01",
                StringComparison.OrdinalIgnoreCase)) == true)
            return "ADB";

        if (nameLower.Contains("mtp") || nameLower.Contains("ptp") || nameLower.Contains("audio")
            || nameLower.Contains("charging") || nameLower.Contains("mass storage"))
            return null;

        if (nameLower.Contains("adb"))
            return "ADB";

        if (upper.Contains("VID_18D1&PID_D00D") || upper.Contains("VID_18D1&PID_4EE0")
            || upper.Contains("VID_2717&PID_FF40") || upper.Contains("VID_2A70&PID_FF40"))
            return "Fastboot";

        if (upper.Contains("VID_18D1&PID_D001") || upper.Contains("VID_18D1&PID_D002")
            || upper.Contains("VID_2717&PID_FF48") || upper.Contains("VID_2717&PID_FF49")
            || upper.Contains("VID_2A70&PID_FF48") || upper.Contains("VID_2A70&PID_FF49"))
            return "ADB";

        return null;
    }

    public static DeviceProbeProtocols ProtocolForMode(string mode) => mode switch
    {
        "ADB" => DeviceProbeProtocols.Adb,
        "Fastboot" => DeviceProbeProtocols.Fastboot,
        _ => DeviceProbeProtocols.None
    };

    public static string SnapshotSignature(IEnumerable<(string Serial, string Mode)> devices) =>
        string.Join("|", devices
            .Where(d => ProtocolForMode(d.Mode) != DeviceProbeProtocols.None)
            .Select(d => $"{d.Serial}={d.Mode}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase));

    public static bool ShouldRetryEmpty(int attempts) => attempts < MaxEmptyProbeAttempts;

    public static bool ShouldProbe(DeviceProbeProtocols protocols, int emptyAttempts,
        DateTime lastProbeUtc, DateTime nowUtc) =>
        protocols != DeviceProbeProtocols.None
        && (emptyAttempts < MaxEmptyProbeAttempts || nowUtc - lastProbeUtc >= EmptyProbeRecoveryInterval);

    public static bool IsWirelessSerial(string serial) => serial.Contains(':')
        || serial.Contains("_adb-tls", StringComparison.OrdinalIgnoreCase);

    /// <summary>插线防抖后的 +2.5s 延迟复查是否值得跑：首轮已拿到稳定设备（非空且无未授权/离线）
    /// 时是纯白跑；未稳定（空结果/过渡态/异常）才立即复查。空结果与授权等待各自还有 3 秒
    /// 限次复查兜底，这里只决定要不要多插一轮更快的复查。</summary>
    public static bool ShouldRunFollowUpProbe(bool firstPassStable) => !firstPassStable;
}
