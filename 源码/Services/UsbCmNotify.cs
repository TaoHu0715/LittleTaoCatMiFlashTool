using System.Runtime.InteropServices;

namespace RomExtractor.Services;

/// <summary>
/// CfgMgr32 内核级 USB 设备插拔通知：插线/拔线事件即时送达（WMI WITHIN 1 是内部 1 秒轮询，
/// 事件最多迟 1 秒）。注册失败时调用方回落 WMI watcher，感知路径不会降级为零。
/// 原生回调线程不能阻塞（会拖慢通知管线），这里只把轻量 Action 丢回托管线程池；
/// 去重/防抖/探测门控全部沿用 DeviceMonitor.OnUsbChange 现有管线。
/// ABI 依据 Windows SDK cmnotify.h/usbiodef.h 核实：DEVICEINTERFACE=0、ARRIVAL=0、
/// REMOVAL=1、联合体最大成员 DeviceInstance.InstanceId[MAX_DEVICE_ID_LEN=200] → sizeof=416。
/// </summary>
internal static class UsbCmNotify
{
    // GUID_DEVINTERFACE_USB_DEVICE：所有 USB 设备接口的到达/移除都会通知
    private static readonly Guid UsbDeviceInterface = new("A5DCBF5C-BC5A-4610-B390-B38AEBB79DDF");

    private const uint CmNotifyFilterSize = 416; // 16 字节头 + 400 字节联合体；cbSize 必须是真实结构体大小
    private const uint CmNotifyFilterTypeDeviceInterface = 0;
    private const uint CrSuccess = 0;

    // 回调委托必须静态保活：CM_Register_Notification 保存的是裸函数指针，
    // 委托被 GC 回收后下次插拔直接崩进程（原生侧无托管栈帧可恢复）
    private static UsbCmCallback? s_callback;
    private static Action? s_onChange;
    private static IntPtr s_handle;
    private static readonly object s_gate = new();

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint UsbCmCallback(IntPtr notify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize);

    [DllImport("cfgmgr32.dll", SetLastError = false)]
    private static extern uint CM_Register_Notification(byte[] filter, IntPtr context, UsbCmCallback callback, out IntPtr notifyHandle);

    [DllImport("cfgmgr32.dll", SetLastError = false)]
    private static extern uint CM_Unregister_Notification(IntPtr notifyHandle);

    /// <summary>注册 USB 设备接口插拔通知；返回 false = 注册失败（调用方回落 WMI 轮询）。</summary>
    public static bool TryRegister(Action onChange)
    {
        lock (s_gate)
        {
            if (s_handle != IntPtr.Zero) return true;

            // 手工构造 CM_NOTIFY_FILTER 字节布局：只用 DeviceInterface 成员，但结构体要按
            // 联合体完整大小分配并如实填 cbSize，短了会被 CR_INVALID_DATA 拒掉。
            // Guid.ToByteArray() 的字节序就是 Win32 GUID 的内存布局（Data1/2/3 小端 + Data4 原样）
            var filter = new byte[CmNotifyFilterSize];
            WriteU32(filter, 0, CmNotifyFilterSize);                // cbSize
            WriteU32(filter, 4, 0);                                 // Flags = 0（按 GUID 精确过滤）
            WriteU32(filter, 8, CmNotifyFilterTypeDeviceInterface); // FilterType
            WriteU32(filter, 12, 0);                                // Reserved
            UsbDeviceInterface.ToByteArray().CopyTo(filter, 16);    // u.DeviceInterface.ClassGuid

            s_onChange = onChange;
            s_callback = (n, ctx, action, data, size) =>
            {
                // 到达与移除统一交给同一条 OnUsbChange 管线（与 WMI watcher 行为一致）
                var handler = s_onChange;
                if (handler is not null) _ = Task.Run(() => { try { handler(); } catch { } });
                return CrSuccess; // ERROR_SUCCESS：继续接收后续通知
            };

            var cr = CM_Register_Notification(filter, IntPtr.Zero, s_callback, out var handle);
            if (cr != CrSuccess)
            {
                s_callback = null;
                s_onChange = null;
                return false;
            }
            s_handle = handle;
            return true;
        }
    }

    public static void Unregister()
    {
        lock (s_gate)
        {
            if (s_handle == IntPtr.Zero) return;
            try { CM_Unregister_Notification(s_handle); } catch { }
            s_handle = IntPtr.Zero;
            s_callback = null;
            s_onChange = null;
        }
    }

    private static void WriteU32(byte[] buf, int offset, uint value)
    {
        buf[offset] = (byte)value;
        buf[offset + 1] = (byte)(value >> 8);
        buf[offset + 2] = (byte)(value >> 16);
        buf[offset + 3] = (byte)(value >> 24);
    }
}
