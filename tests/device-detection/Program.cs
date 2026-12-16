using RomExtractor.Services;

static void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

Check(DeviceProbePolicy.Classify("USB\\VID_2717&PID_50DF\\ABC", "USB Composite Device") is null,
    "generic Xiaomi USB device must not be treated as ADB");
Check(DeviceProbePolicy.Classify("USB\\VID_1234&PID_5678\\ABC", "Android Composite Device") is null,
    "generic Android composite device must not be treated as ADB");
Check(DeviceProbePolicy.Classify("USB\\VID_1234&PID_5678\\ABC", "Android Composite ADB Interface") == "ADB",
    "explicit ADB interface must be recognized");
Check(DeviceProbePolicy.Classify("USB\\VID_1234&PID_5678\\ABC", "Android Bootloader Interface") == "Fastboot",
    "explicit bootloader interface must be recognized");
Check(DeviceProbePolicy.Classify("USB\\VID_05C6&PID_9008\\ABC", "USB Device") == "9008",
    "Qualcomm EDL must remain serial-only");
Check(DeviceProbePolicy.Classify("USB\\VID_0E8D&PID_2000\\ABC", "USB Device") == "MTK",
    "MediaTek BROM must remain serial-only");

Check(DeviceProbePolicy.ProtocolForMode("ADB") == DeviceProbeProtocols.Adb,
    "ADB mode must permit only adb");
Check(DeviceProbePolicy.ProtocolForMode("Fastboot") == DeviceProbeProtocols.Fastboot,
    "Fastboot mode must permit only fastboot");
Check(DeviceProbePolicy.ProtocolForMode("9008") == DeviceProbeProtocols.None,
    "EDL must not permit adb/fastboot");

var signature = DeviceProbePolicy.SnapshotSignature(new[]
{
    ("b", "Fastboot"),
    ("ignored", "9008"),
    ("a", "ADB")
});
Check(signature == "a=ADB|b=Fastboot", "snapshot signature must include only protocol interfaces");
Check(DeviceProbePolicy.ShouldRetryEmpty(0), "first empty probe must retry");
Check(!DeviceProbePolicy.ShouldRetryEmpty(DeviceProbePolicy.MaxEmptyProbeAttempts),
    "empty probe retry budget must eventually stop");
Check(DeviceProbePolicy.ShouldRunFollowUpProbe(false), "unstable first pass must run the +2.5s follow-up probe");
Check(!DeviceProbePolicy.ShouldRunFollowUpProbe(true), "stable first pass must skip the +2.5s follow-up probe");

Console.WriteLine("PASS device probe policy: generic USB is ignored, protocol gates are independent, EDL/MTK bypass CLI, and retry budget is bounded.");
