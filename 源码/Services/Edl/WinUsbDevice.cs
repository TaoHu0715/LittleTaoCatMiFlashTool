using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RomExtractor.Services.Edl;

/// <summary>
/// WinUSB 原生 P/Invoke 封装（setupapi + winusb）。
/// 用于枚举高通 9008（EDL）设备并做 bulk / control 传输。
/// </summary>
internal static class WinUsbNative
{
    public static readonly Guid GUID_DEVINTERFACE_USB_DEVICE =
        new("A5DCBF10-6530-11D2-901F-00C04FB951ED");

    public const uint DIGCF_PRESENT = 0x02;
    public const uint DIGCF_DEVICEINTERFACE = 0x10;

    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x01;
    public const uint FILE_SHARE_WRITE = 0x02;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct USB_INTERFACE_DESCRIPTOR
    {
        public byte bLength;
        public byte bDescriptorType;
        public byte bInterfaceNumber;
        public byte bAlternateSetting;
        public byte bNumEndpoints;
        public byte bInterfaceClass;
        public byte bInterfaceSubClass;
        public byte bInterfaceProtocol;
        public byte iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINUSB_PIPE_INFORMATION
    {
        public int PipeType;   // 0=Control,1=Iso,2=Bulk,3=Interrupt
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct WINUSB_SETUP_PACKET
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    // WinUsb_SetPipePolicy 的 policy 常量
    public const uint PIPE_TRANSFER_TIMEOUT = 0x03;   // ULONG 毫秒
    public const uint AUTO_CLEAR_STALL = 0x02;         // BOOLEAN
    public const uint RAW_IO = 0x07;                   // BOOLEAN
    public const uint RESET_PIPE_ON_RESUME = 0x09;     // BOOLEAN
    public const uint IGNORE_SHORT_PACKETS = 0x05;     // BOOLEAN

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_Free(IntPtr interfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_QueryInterfaceSettings(IntPtr interfaceHandle, byte altSetting,
        out USB_INTERFACE_DESCRIPTOR descriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_QueryPipe(IntPtr interfaceHandle, byte altSetting, byte pipeIndex,
        out WINUSB_PIPE_INFORMATION pipeInfo);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_WritePipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer,
        uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ReadPipe(IntPtr interfaceHandle, byte pipeId, byte[] buffer,
        uint bufferLength, out uint lengthTransferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_SetPipePolicy(IntPtr interfaceHandle, byte pipeId, uint policyType,
        uint valueLength, ref uint value);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ResetPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_AbortPipe(IntPtr interfaceHandle, byte pipeId);

    [DllImport("winusb.dll", SetLastError = true)]
    public static extern bool WinUsb_ControlTransfer(IntPtr interfaceHandle, WINUSB_SETUP_PACKET setupPacket,
        byte[] buffer, uint bufferLength, out uint lengthTransferred, IntPtr overlapped);
}

/// <summary>一台 9008（EDL）设备（WinUSB bulk 或 QDLoader 串口）。</summary>
public sealed class EdlDeviceInfo
{
    public string Path { get; init; } = "";
    public ushort Vid { get; init; }
    public ushort Pid { get; init; }
    /// <summary>串口设备时非空（qcusbser/qcdloader 驱动下的 COM 口）。</summary>
    public string? ComPort { get; init; }
    public bool IsSerial => !string.IsNullOrEmpty(ComPort);
    public string Display => IsSerial
        ? $"★ 串口 {ComPort}（QDLoader 驱动，推荐）"
        : $"USB bulk VID_{Vid:X4} PID_{Pid:X4}（需 WinUSB 驱动）";
}

/// <summary>WinUSB 设备句柄封装：打开 9008、发现 bulk 端点、读写。</summary>
public sealed class WinUsbDevice : IDisposable
{
    private SafeFileHandle? _deviceHandle;
    private IntPtr _winUsbHandle = IntPtr.Zero;
    private byte _bulkIn = 0;
    private byte _bulkOut = 0;
    private bool _opened;

    public bool IsOpen => _opened;

    /// <summary>枚举当前在 9008/EDL 模式的设备（VID 05C6，PID 9008/9006/900E/901D）。</summary>
    public static List<EdlDeviceInfo> EnumerateEdlDevices()
    {
        var result = new List<EdlDeviceInfo>();
        var guid = WinUsbNative.GUID_DEVINTERFACE_USB_DEVICE;
        var hDev = WinUsbNative.SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero,
            WinUsbNative.DIGCF_PRESENT | WinUsbNative.DIGCF_DEVICEINTERFACE);
        if (hDev == IntPtr.Zero || hDev == new IntPtr(-1)) return result;

        try
        {
            var did = new WinUsbNative.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<WinUsbNative.SP_DEVICE_INTERFACE_DATA>()
            };
            for (uint i = 0; WinUsbNative.SetupDiEnumDeviceInterfaces(hDev, IntPtr.Zero, ref guid, i, ref did); i++)
            {
                WinUsbNative.SetupDiGetDeviceInterfaceDetail(hDev, ref did, IntPtr.Zero, 0, out var required, IntPtr.Zero);
                if (required == 0) continue;

                var buffer = Marshal.AllocHGlobal((int)required);
                try
                {
                    // cbSize：x64 为 8，x86 为 6（DWORD + WCHAR[1] 含填充）
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!WinUsbNative.SetupDiGetDeviceInterfaceDetail(hDev, ref did, buffer, required, out _, IntPtr.Zero))
                        continue;

                    var path = Marshal.PtrToStringUni(buffer + 4) ?? "";
                    if (TryParseVidPid(path, out var vid, out var pid) && IsEdl(vid, pid))
                        result.Add(new EdlDeviceInfo { Path = path, Vid = vid, Pid = pid });
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        finally { WinUsbNative.SetupDiDestroyDeviceInfoList(hDev); }

        return result;
    }

    private static bool IsEdl(ushort vid, ushort pid)
    {
        // 高通 9008 家族：VID 05C6，PIDs: 9008(主)、9006(旧)、900E(副)、901D
        if (vid != 0x05C6) return false;
        return pid is 0x9008 or 0x9006 or 0x900E or 0x901D;
    }

    private static bool TryParseVidPid(string path, out ushort vid, out ushort pid)
    {
        vid = pid = 0;
        var lower = path.ToLowerInvariant();
        var vi = lower.IndexOf("vid_", StringComparison.Ordinal);
        var pi = lower.IndexOf("pid_", StringComparison.Ordinal);
        if (vi < 0 || pi < 0) return false;
        return ushort.TryParse(lower.Substring(vi + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out vid)
            && ushort.TryParse(lower.Substring(pi + 4, 4), System.Globalization.NumberStyles.HexNumber, null, out pid);
    }

    /// <summary>打开设备并发现 bulk 端点。</summary>
    public void Open(string devicePath)
    {
        _deviceHandle = WinUsbNative.CreateFile(devicePath,
            WinUsbNative.GENERIC_READ | WinUsbNative.GENERIC_WRITE,
            WinUsbNative.FILE_SHARE_READ | WinUsbNative.FILE_SHARE_WRITE,
            IntPtr.Zero, WinUsbNative.OPEN_EXISTING, 0, IntPtr.Zero);

        if (_deviceHandle.IsInvalid)
            throw new IOException($"无法打开 9008 设备（{Marshal.GetLastWin32Error()}）。请确认已安装 WinUSB 驱动。");

        if (!WinUsbNative.WinUsb_Initialize(_deviceHandle, out _winUsbHandle) || _winUsbHandle == IntPtr.Zero)
            throw new IOException($"WinUsb_Initialize 失败（{Marshal.GetLastWin32Error()}）。设备可能未绑定 WinUSB 驱动。");

        DiscoverEndpoints();
        _opened = true;
    }

    private void DiscoverEndpoints()
    {
        if (!WinUsbNative.WinUsb_QueryInterfaceSettings(_winUsbHandle, 0, out var iface))
            throw new IOException($"WinUsb_QueryInterfaceSettings 失败（{Marshal.GetLastWin32Error()}）。");

        for (byte i = 0; i < iface.bNumEndpoints; i++)
        {
            if (!WinUsbNative.WinUsb_QueryPipe(_winUsbHandle, 0, i, out var pipe)) continue;
            if (pipe.PipeType != 2) continue; // 只取 Bulk
            var isIn = (pipe.PipeId & 0x80) != 0;
            if (isIn) _bulkIn = pipe.PipeId; else _bulkOut = pipe.PipeId;
        }

        if (_bulkIn == 0 || _bulkOut == 0)
            throw new IOException("未找到 bulk 端点（设备可能不是 9008 或驱动异常）。");

        // 读写超时（毫秒）+ 自动清 stall
        var timeout = 5000u;
        try { WinUsbNative.WinUsb_SetPipePolicy(_winUsbHandle, _bulkIn, WinUsbNative.PIPE_TRANSFER_TIMEOUT, 4, ref timeout); } catch { }
        try { WinUsbNative.WinUsb_SetPipePolicy(_winUsbHandle, _bulkOut, WinUsbNative.PIPE_TRANSFER_TIMEOUT, 4, ref timeout); } catch { }
        var trueVal = 1u;
        try { WinUsbNative.WinUsb_SetPipePolicy(_winUsbHandle, _bulkIn, WinUsbNative.AUTO_CLEAR_STALL, 1, ref trueVal); } catch { }
        try { WinUsbNative.WinUsb_SetPipePolicy(_winUsbHandle, _bulkOut, WinUsbNative.AUTO_CLEAR_STALL, 1, ref trueVal); } catch { }
    }

    /// <summary>写入全部字节（循环直到写完或超时）。</summary>
    public void Write(byte[] data, int offset, int length, int timeoutMs = 10000)
    {
        var written = 0;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (written < length)
        {
            var chunk = Math.Min(length - written, 1 << 20);
            var buf = new byte[chunk];
            Array.Copy(data, offset + written, buf, 0, chunk);
            if (!WinUsbNative.WinUsb_WritePipe(_winUsbHandle, _bulkOut, buf, (uint)chunk, out var transferred, IntPtr.Zero))
                throw new IOException($"WinUsb_WritePipe 失败（{Marshal.GetLastWin32Error()}）。");
            if (transferred == 0) throw new IOException("写入 0 字节（管道错误）。");
            written += (int)transferred;
            if (Environment.TickCount64 > deadline) throw new TimeoutException("写入超时。");
        }
    }

    public void Write(byte[] data) => Write(data, 0, data.Length);

    /// <summary>读取到 buffer，返回实际读取字节数（>=1）。</summary>
    public int Read(byte[] buffer, int timeoutMs = 5000)
    {
        if (!WinUsbNative.WinUsb_ReadPipe(_winUsbHandle, _bulkIn, buffer, (uint)buffer.Length, out var transferred, IntPtr.Zero))
            throw new IOException($"WinUsb_ReadPipe 失败（{Marshal.GetLastWin32Error()}）。");
        return (int)transferred;
    }

    /// <summary>尽量读满 length 字节。</summary>
    public int ReadExact(byte[] buffer, int length, int timeoutMs = 5000)
    {
        var got = 0;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (got < length)
        {
            var tmp = new byte[length - got];
            var n = Read(tmp, timeoutMs);
            if (n <= 0) break;
            Array.Copy(tmp, 0, buffer, got, n);
            got += n;
            if (Environment.TickCount64 > deadline) break;
        }
        return got;
    }

    public void Dispose()
    {
        _opened = false;
        if (_winUsbHandle != IntPtr.Zero)
        {
            try { WinUsbNative.WinUsb_Free(_winUsbHandle); } catch { }
            _winUsbHandle = IntPtr.Zero;
        }
        try { _deviceHandle?.Dispose(); } catch { }
        _deviceHandle = null;
    }
}
