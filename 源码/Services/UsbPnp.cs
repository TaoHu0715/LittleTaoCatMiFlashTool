using Microsoft.Win32;

namespace RomExtractor.Services;

/// <summary>
/// 基于 Windows 设备管理器同源数据（注册表 PNP 设备树）的 USB 插拔感知。
/// 零外部依赖：仅用 Win10+ 自带的 System dll/.NET Registry。
/// 用于在 USB 设备插拔瞬间触发 adb/fastboot 重新探测，替代盲目轮询。
/// 相关键（设备管理器正是读取这份树）：
///   HKLM\SYSTEM\CurrentControlSet\Enum\USB       — 所有 USB 设备实例（VID_xxxx&PID_xxxx）
///   HKLM\SYSTEM\CurrentControlSet\Enum\USBSTOR   — 大容量存储（部分手机 MTP 挂载）
/// </summary>
public static class UsbPnp
{
    /// <summary>生成当前 USB 设备树签名。设备插拔/模式切换（重新枚举）时签名变化。失败返回 null。</summary>
    public static string? GetUsbTreeSignature()
    {
        try
        {
            var sb = new System.Text.StringBuilder(2048);
            using (var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
            {
                if (usb is not null) Collect(usb, sb, depth: 2);
            }
            using (var stor = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USBSTOR"))
            {
                if (stor is not null) Collect(stor, sb, depth: 2);
            }
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>递归收集子键名进签名。depth 2 覆盖 USB → VID_xxxx&PID_xxxx → 设备实例 GUID 两层，
    /// 这样同型号手机「重插」也会因实例 GUID 变化而检测到（仅一级时签名不变，导致插上手机不刷新）。</summary>
    private static void Collect(RegistryKey key, System.Text.StringBuilder sb, int depth)
    {
        try
        {
            if (depth <= 0 || key is null) return;
            var names = key.GetSubKeyNames();
            System.Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            foreach (var n in names)
            {
                sb.Append(n).Append(';');
                using var sub = key.OpenSubKey(n);
                if (sub is not null) Collect(sub, sb, depth - 1);
            }
        }
        catch
        {
            // 忽略无权限/不存在的分支
        }
    }

    /// <summary>USB 树是否有「Android 相关」设备存在（ADB/Fastboot/基带/存储等接口）。返回 true 表示当前插着疑似安卓设备。</summary>
    public static bool HasAndroidUsb()
    {
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb is not null)
            {
                foreach (var n in usb.GetSubKeyNames())
                {
                    if (n.Contains("VID_18D1", StringComparison.OrdinalIgnoreCase)  // Google/AOSP ADB & Fastboot
                        || n.Contains("VID_2717", StringComparison.OrdinalIgnoreCase) // 小米
                        || n.Contains("VID_2A70", StringComparison.OrdinalIgnoreCase) // 小米备用
                        || n.Contains("VID_0BB4", StringComparison.OrdinalIgnoreCase) // HTC 系（部分米系 bootloader）
                        || n.Contains("VID_05C6", StringComparison.OrdinalIgnoreCase) // Qualcomm (ADB/9008/Fastboot)
                        || n.Contains("VID_0FCE", StringComparison.OrdinalIgnoreCase) // Sony
                        || n.Contains("VID_04E8", StringComparison.OrdinalIgnoreCase) // Samsung
                        || n.Contains("VID_22D9", StringComparison.OrdinalIgnoreCase) // OPPO
                        || n.Contains("VID_2AE5", StringComparison.OrdinalIgnoreCase) // OnePlus
                        || n.Contains("VID_2345", StringComparison.OrdinalIgnoreCase) // 一加备用
                        || n.Contains("VID_1D6B", StringComparison.OrdinalIgnoreCase)) // Linux Foundation (ADB/Fastboot)
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>USB 树是否有 Fastboot/Bootloader 模式设备（VID + fastboot 接口）。</summary>
    public static bool HasFastbootUsb()
    {
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usb is not null)
            {
                foreach (var n in usb.GetSubKeyNames())
                {
                    if ((n.Contains("VID_18D1", StringComparison.OrdinalIgnoreCase)  // Google Fastboot
                        || n.Contains("VID_2717", StringComparison.OrdinalIgnoreCase) // 小米
                        || n.Contains("VID_2A70", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("VID_05C6", StringComparison.OrdinalIgnoreCase) // Qualcomm
                        || n.Contains("VID_2AE5", StringComparison.OrdinalIgnoreCase)) // OnePlus
                        && n.Contains("PID_", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>轮询节流器：记录上一次跑命令的时间戳，配合 USB 签名判断是否真的需要刷新。</summary>
    public readonly struct RefreshGate
    {
        private readonly long _lastRunMs;
        private readonly string _lastSig;

        public RefreshGate(long lastRunMs, string? lastSig)
        {
            _lastRunMs = lastRunMs;
            _lastSig = lastSig ?? "";
        }

        public long LastRunMs => _lastRunMs;
        public string LastSig => _lastSig;
    }
}
