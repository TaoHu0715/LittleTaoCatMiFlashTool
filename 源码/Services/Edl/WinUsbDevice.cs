namespace RomExtractor.Services.Edl;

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

