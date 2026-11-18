using System.Runtime.InteropServices;

namespace RomExtractor.Services;

/// <summary>
/// 原生 fastboot USB 通道：绕过 fastboot.exe 直接说 fastboot 协议。
/// 动机：fastboot.exe（platform-tools 36.0.0）传输过程对外完全沉默（二进制格式串与
/// AOSP 源码三重核对无百分比/速度输出），想要真进度只能自己发包——download 阶段
/// 分块写 USB 时进度/速度/剩余时间全是真实数据。
///
/// libusb-1.0.dll 随包已有（platform-tools 同目录，scrcpy/adb 在用），P/Invoke 直调不加依赖。
/// 设备独占：open + claim interface 后与外部 fastboot.exe 互斥（同一时刻只允许一方持有）。
/// 线程模型：一个实例绑定一台设备，方法非线程安全（调用方串行使用）。
/// </summary>
public sealed class FastbootUsbDevice : IDisposable
{
    private const string Lib = "libusb-1.0.dll";
    private const int VendorGoogle = 0x18D1;
    private const int ProductFastboot = 0x4EE0;
    private const int BulkTimeoutMs = 10_000;
    private const uint EndpointDirIn = 0x80u;

#pragma warning disable CS0649 // 由 libusb 填充的字段
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DeviceDescriptor
    {
        public byte bLength, bDescriptorType;
        public ushort bcdUSB;
        public byte bDeviceClass, bDeviceSubClass, bDeviceProtocol, bMaxPacketSize0;
        public ushort idVendor, idProduct, bcdDevice;
        public byte iManufacturer, iProduct, iSerialNumber, bNumConfigurations;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EndpointDescriptor
    {
        public byte bLength, bDescriptorType, bEndpointAddress, bmAttributes;
        public ushort wMaxPacketSize;
        public byte bInterval, bRefresh, bSynchAddress;
        public IntPtr extra;
        public int extra_length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceDescriptor
    {
        public byte bLength, bDescriptorType, bInterfaceNumber, bAlternateSetting, bNumEndpoints;
        public byte bInterfaceClass, bInterfaceSubClass, bInterfaceProtocol, iInterface;
        public IntPtr endpoint;
        public IntPtr extra;
        public int extra_length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UsbInterface
    {
        public IntPtr altsetting;
        public int num_altsetting;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConfigDescriptor
    {
        public byte bLength, bDescriptorType;
        public ushort wTotalLength;
        public byte bNumInterfaces, bConfigurationValue, iConfiguration, bmAttributes, MaxPower;
        public IntPtr @interface;
        public IntPtr extra;
        public int extra_length;
    }
#pragma warning restore CS0649

    // ---- libusb-1.0 C API ----
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_init(IntPtr ctx);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void libusb_exit(IntPtr ctx);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_get_device_list(IntPtr ctx, out IntPtr list);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void libusb_free_device_list(IntPtr list, int unref);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_get_device_descriptor(IntPtr dev, out DeviceDescriptor desc);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_open(IntPtr dev, out IntPtr handle);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void libusb_close(IntPtr handle);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_get_active_config_descriptor(IntPtr dev, out IntPtr config);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern void libusb_free_config_descriptor(IntPtr config);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_claim_interface(IntPtr handle, int iface);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_release_interface(IntPtr handle, int iface);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_bulk_transfer(IntPtr handle, byte endpoint, byte[] data, int length, out int transferred, int timeout);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_kernel_driver_active(IntPtr handle, int iface);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] private static extern int libusb_detach_kernel_driver(IntPtr handle, int iface);

    private static int _initCount;
    private static readonly object InitGate = new();

    public string Serial { get; }
    public string ProductName { get; }

    private IntPtr _handle;
    private int _iface = -1;
    private byte _epOut, _epIn;

    private FastbootUsbDevice(string serial, string productName, IntPtr handle, int iface, byte epOut, byte epIn)
    {
        Serial = serial;
        ProductName = productName;
        _handle = handle;
        _iface = iface;
        _epOut = epOut;
        _epIn = epIn;
    }

    /// <summary>fastboot 设备是否在线（USB 枚举可见 18D1:4EE0）。不改任何设备状态。</summary>
    public static bool IsPresent()
    {
        lock (InitGate) EnsureInit();
        return EnumerateFastboot().Count > 0;
    }

    /// <summary>打开第一台 fastboot 设备并完成接口声明。返回 null = 没有设备/驱动占用。</summary>
    public static FastbootUsbDevice? OpenFirst(out string error)
    {
        lock (InitGate) EnsureInit();
        error = "";
        var found = EnumerateFastboot();
        if (found.Count == 0) { error = "未枚举到 fastboot USB 设备（18D1:4EE0）"; return null; }

        var (dev, serial) = found[0];
        if (libusb_open(dev, out var handle) != 0)
        {
            error = "libusb_open 失败（Windows 驱动非 WinUSB？装 Google USB 驱动后重试）";
            return null;
        }

        try
        {
            // 端点发现：遍历活动配置的接口，找「双 bulk 端点」的 vendor-specific 接口
            if (libusb_get_active_config_descriptor(dev, out var cfgPtr) != 0)
            {
                error = "读取活动配置失败";
                return null;
            }
            var cfg = Marshal.PtrToStructure<ConfigDescriptor>(cfgPtr);
            var ifacePtr = cfg.@interface;
            for (var i = 0; i < cfg.bNumInterfaces; i++)
            {
                var iface = Marshal.PtrToStructure<UsbInterface>(ifacePtr);
                var alt = Marshal.PtrToStructure<InterfaceDescriptor>(iface.altsetting);
                if (alt.bNumEndpoints >= 2)
                {
                    var ep0 = Marshal.PtrToStructure<EndpointDescriptor>(alt.endpoint);
                    var ep1 = Marshal.PtrToStructure<EndpointDescriptor>(IntPtr.Add(alt.endpoint, Marshal.SizeOf<EndpointDescriptor>()));
                    var outAddr = new[] { ep0, ep1 }.FirstOrDefault(e => (e.bEndpointAddress & EndpointDirIn) == 0).bEndpointAddress;
                    var inAddr = new[] { ep0, ep1 }.FirstOrDefault(e => (e.bEndpointAddress & EndpointDirIn) != 0).bEndpointAddress;
                    if (outAddr != 0 && inAddr != 0)
                    {
                        if (libusb_claim_interface(handle, alt.bInterfaceNumber) != 0)
                        {
                            error = "claim interface 失败（驱动占用？关闭其它 fastboot 工具后重试）";
                            return null;
                        }
                        return new FastbootUsbDevice(serial, "", handle, alt.bInterfaceNumber, outAddr, inAddr);
                    }
                }
                ifacePtr = IntPtr.Add(ifacePtr, Marshal.SizeOf<UsbInterface>());
            }
            error = "配置描述符里没有找到双 bulk 端点的接口";
            return null;
        }
        catch
        {
            try { libusb_close(handle); } catch { }
            throw;
        }
    }

    /// <summary>getvar 握手（Phase 1 验证点）。返回设备应答值；FAIL 抛异常。</summary>
    public string GetVar(string name)
    {
        var resp = Command($"getvar:{name}");
        return resp;
    }

    /// <summary>发送一条 fastboot 命令并读取应答（OKAY/FAIL/INFO/TEXT）。
    /// INFO 行累积到返回值里（INFO 多行时以最后一行 OKAY/FAIL 的 payload 为准）。</summary>
    public string Command(string cmd)
    {
        var payload = System.Text.Encoding.ASCII.GetBytes(cmd);
        var rc = libusb_bulk_transfer(_handle, _epOut, payload, payload.Length, out var sent, BulkTimeoutMs);
        if (rc != 0 || sent != payload.Length)
            throw new IOException($"bulk out 失败（rc={rc}, sent={sent}/{payload.Length}）——设备可能掉出 fastboot");

        var sb = new System.Text.StringBuilder();
        var buf = new byte[512];
        // INFO 包可能多行：循环读直到 OKAY/FAIL
        for (var round = 0; round < 32; round++)
        {
            rc = libusb_bulk_transfer(_handle, (byte)(_epIn | 0x80), buf, buf.Length, out var got, BulkTimeoutMs);
            if (rc != 0 || got < 4)
                throw new IOException($"bulk in 失败（rc={rc}, got={got}）");
            var type = System.Text.Encoding.ASCII.GetString(buf, 0, 4);
            var text = System.Text.Encoding.ASCII.GetString(buf, 4, got - 4).TrimEnd('\0');
            if (type == "INFO") { sb.AppendLine("INFO " + text); continue; }
            if (type == "OKAY") { sb.Append(text); return sb.ToString(); }
            if (type == "FAIL") throw new IOException($"FAIL: {text}");
            if (type == "TEXT") { sb.AppendLine(text); continue; }
            throw new IOException($"未知应答类型: {type}");
        }
        throw new IOException("INFO 包过多，未等到终结应答");
    }

    // ---- 内部 ----

    private static void EnsureInit()
    {
        if (_initCount > 0) return;
        // libusb-1.0.dll 在 tools\platform-tools\ 下（不在应用根目录）：先按全路径预加载，
        // 后续 DllImport 按名解析就能命中已加载模块；否则按名查找会失败
        try
        {
            var p = Path.Combine(AppContext.BaseDirectory, "tools", "platform-tools", "libusb-1.0.dll");
            if (File.Exists(p)) System.Runtime.InteropServices.NativeLibrary.TryLoad(p, out _);
        }
        catch { }
        if (libusb_init(IntPtr.Zero) != 0) throw new IOException("libusb_init 失败");
        _initCount++;
    }

    /// <summary>枚举全部 USB 设备里 18D1:4EE0 的（device 指针 + 序列号）。
    /// 返回后设备列表已释放——指针仅在回调内使用，open 之后再长期持有。</summary>
    private static List<(IntPtr Dev, string Serial)> EnumerateFastboot()
    {
        var result = new List<(IntPtr, string)>();
        if (libusb_get_device_list(IntPtr.Zero, out var list) < 0) return result;
        try
        {
            var i = 0;
            IntPtr devPtr;
            var slot = Marshal.SizeOf<IntPtr>();
            while (true)
            {
                devPtr = Marshal.ReadIntPtr(list, i * slot);
                if (devPtr == IntPtr.Zero) break;
                i++;
                if (libusb_get_device_descriptor(devPtr, out var desc) != 0) continue;
                if (desc.idVendor != VendorGoogle || desc.idProduct != ProductFastboot) continue;

                // open 之后才能读序列号字符串描述符；读完即关（真正打开在 OpenFirst）
                if (libusb_open(devPtr, out var h) != 0) { result.Add((devPtr, "")); continue; }
                var serial = ReadSerial(h, desc.iSerialNumber);
                libusb_close(h);
                result.Add((devPtr, serial));
            }
        }
        finally
        {
            libusb_free_device_list(list, 1);
        }
        return result;
    }

    private static string ReadSerial(IntPtr handle, byte index)
    {
        if (index == 0) return "";
        var buf = new byte[128];
        return libusb_get_string_descriptor_ascii(handle, index, buf, buf.Length) > 0
            ? System.Text.Encoding.ASCII.GetString(buf).TrimEnd('\0').Trim()
            : "";
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int libusb_get_string_descriptor_ascii(IntPtr handle, byte index, byte[] data, int length);

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        if (_iface >= 0) { try { libusb_release_interface(_handle, _iface); } catch { } }
        try { libusb_close(_handle); } catch { }
        _handle = IntPtr.Zero;
        GC.SuppressFinalize(this);
    }
}
