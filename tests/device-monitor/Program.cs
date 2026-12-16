using System.Reflection;
using RomExtractor.Services;

var count = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    count++;
    Console.WriteLine("PASS " + message);
}

void SetField(string name, object value) => typeof(DeviceMonitor)
    .GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, value);
T GetField<T>(string name) => (T)typeof(DeviceMonitor)
    .GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
async Task Probe()
{
    var task = (Task<bool>)typeof(DeviceMonitor)
        .GetMethod("DetectAndNotifyAsync", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [])!;
    await task;
    DeviceMonitor.StopDeviceWatch();
}

void Reset()
{
    DeviceMonitor.StopDeviceWatch();
    DeviceMonitor.SetDetection([], null, null);
    FakeDeviceState.Pnp.Clear();
    FakeDeviceState.PnpFails = false;
    FakeDeviceState.AdbOutput.Clear();
    FakeDeviceState.FastbootOutput.Clear();
    FakeDeviceState.Commands.Clear();
    FakeDeviceState.UiLogs.Clear();
    SetField("_startupScanPending", false);
    SetField("_emptyProbeAttempts", 0);
    SetField("_emptyPnpSnapshots", 0);
    SetField("_probeSnapshotSig", "initial");
    SetField("_lastSig", "initial");
    SetField("_pendingLogged", false);
    SetField("_lastProtocolProbeUtc", DateTime.MinValue);
    SetField("_wirelessSeenUtc", DateTime.MinValue);
    SetField("_authStreak", 0);
}

try
{
    Reset();
    await Probe();
    Check(FakeDeviceState.Commands.Count == 0, "idle monitor does not run adb or fastboot");

    FakeDeviceState.SetPnp(@"USB\VID_2717&PID_50DF\RECEIVER", "USB Composite Device");
    await Probe();
    Check(FakeDeviceState.Commands.Count == 0, "ordinary Xiaomi USB receiver does not run device commands");

    FakeDeviceState.SetPnp(@"USB\VID_05C6&PID_9008\EDL1234", "Qualcomm QDLoader 9008 (COM7)");
    await Probe();
    Check(FakeDeviceState.Commands.Count == 0, "EDL interface never launches adb or fastboot");
    Check(DeviceMonitor.Devices.SequenceEqual([("COM7", "9008")]), "EDL is published directly by its COM port");

    Reset();
    FakeDeviceState.SetPnp(@"USB\VID_7777&PID_8888\CUSTOM123", "Custom USB Device",
        @"USB\Class_ff&SubClass_42&Prot_01");
    for (var i = 0; i < DeviceProbePolicy.MaxEmptyProbeAttempts; i++) await Probe();
    Check(FakeDeviceState.Commands.Count == 5, "explicit ADB interface receives five initial empty probes");
    Check(FakeDeviceState.Commands.All(c => c == "adb.exe devices"), "custom ADB compatible ID gates probes to adb only");
    await Probe();
    Check(FakeDeviceState.Commands.Count == 5, "recovery probes respect their cooldown");
    DeviceMonitor.SetDetection([("manuallyFound", "ADB")], null, null);
    await Probe();
    Check(DeviceMonitor.Devices.SequenceEqual([("manuallyFound", "ADB")]),
        "a skipped cooldown probe does not publish a false empty device list");
    FakeDeviceState.AdbOutput = ["List of devices attached", "realSerial\tdevice"];
    SetField("_lastProtocolProbeUtc", DateTime.UtcNow - DeviceProbePolicy.EmptyProbeRecoveryInterval);
    await Probe();
    Check(FakeDeviceState.Commands.Count == 6, "same PnP snapshot resumes detection after its retry budget is exhausted");
    Check(DeviceMonitor.Devices.SequenceEqual([("realSerial", "ADB")]), "late-ready ADB device is published without manual detection");
    Check(GetField<int>("_emptyProbeAttempts") == 0, "successful recovery restores the fast-probe budget");
    Check(!FakeDeviceState.UiLogs.Any(l => l.Contains("[检测]")), "automatic detection does not spam command-count UI logs");

    Reset();
    FakeDeviceState.SetPnp(@"USB\VID_1234&PID_5678\SERIAL", "Android ADB Interface");
    FakeDeviceState.AdbOutput = ["phone\tunauthorized"];
    await Probe();
    await Probe();
    Check(GetField<int>("_authStreak") == 2, "unchanged unauthorized state continues scheduling quick rechecks");
    FakeDeviceState.AdbOutput = ["phone\tdevice"];
    await Probe();
    Check(DeviceMonitor.Devices.SequenceEqual([("phone", "ADB")]), "authorization approval is detected without USB reinsertion");

    FakeDeviceState.AdbOutput = [];
    await Probe();
    Check(DeviceMonitor.Devices.Count == 0, "a real empty adb response removes the unavailable device");
    FakeDeviceState.AdbOutput = ["phone\tdevice"];
    await Probe();
    Check(DeviceMonitor.Devices.SequenceEqual([("phone", "ADB")]),
        "the same device reappears after a temporary empty response instead of being hidden by stale signature caching");

    FakeDeviceState.SetPnp(@"USB\VID_05C6&PID_9008\EDL1234", "Qualcomm QDLoader 9008 (COM7)");
    var beforeEdl = FakeDeviceState.Commands.Count;
    await Probe();
    Check(FakeDeviceState.Commands.Count == beforeEdl, "switching from ADB to EDL does not run device commands");
    FakeDeviceState.SetPnp(@"USB\VID_1234&PID_5678\SERIAL", "Android ADB Interface");
    await Probe();
    Check(DeviceMonitor.Devices.SequenceEqual([("phone", "ADB")]),
        "returning from EDL republishes the same original ADB serial");

    Reset();
    FakeDeviceState.SetPnp(@"USB\VID_18D1&PID_D00D\BOOT1234", "Android Bootloader Interface");
    FakeDeviceState.FastbootOutput = ["BOOT1234\tfastboot"];
    await Probe();
    Check(FakeDeviceState.Commands.SequenceEqual(["fastboot.exe devices"]), "bootloader interface only runs fastboot detection");

    foreach (var disconnectedMode in new[] { "ADB", "Fastboot", "9008" })
    {
        Reset();
        DeviceMonitor.SetDetection([("cachedPhone", disconnectedMode)], null, null);
        await Probe();
        Check(DeviceMonitor.Devices.Count == 1, disconnectedMode + " survives one empty PnP snapshot");
        await Probe();
        Check(DeviceMonitor.Devices.Count == 0, disconnectedMode + " is removed after two empty PnP snapshots without a USB event");
        Check(FakeDeviceState.Commands.Count == 0, disconnectedMode + " disconnection confirmation runs no device commands");
    }

    Reset();
    DeviceMonitor.SetDetection([("COM7", "9008")], null, null);
    typeof(DeviceMonitor).GetMethod("OnUsbChange", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, []);
    var usbEventDeadline = DateTime.UtcNow.AddSeconds(5);
    while (DeviceMonitor.Devices.Count > 0 && DateTime.UtcNow < usbEventDeadline)
        await Task.Delay(25);
    DeviceMonitor.StopDeviceWatch();
    Check(DeviceMonitor.Devices.Count == 0, "EDL unplug event and its follow-up confirm disconnection");
    Check(FakeDeviceState.Commands.Count == 0, "EDL unplug event never launches adb or fastboot");

    Reset();
    SetField("_startupScanPending", true);
    FakeDeviceState.SetPnp(@"USB\VID_05C6&PID_9008\EDL1234", "Qualcomm QDLoader 9008 (COM7)");
    await Probe();
    Check(!GetField<bool>("_startupScanPending"), "a connected EDL device consumes the initial startup scan");
    FakeDeviceState.Pnp.Clear();
    for (var i = 0; i < 3; i++) await Probe();
    Check(DeviceMonitor.Devices.Count == 0, "EDL present at startup is removed after unplugging");
    Check(FakeDeviceState.Commands.Count == 0, "EDL unplugging never triggers a delayed startup adb scan");

    Reset();
    DeviceMonitor.SetDetection([("phone", "ADB")], null, null);
    await Probe();
    FakeDeviceState.SetPnp(@"USB\VID_1234&PID_5678\SERIAL", "Android ADB Interface");
    FakeDeviceState.AdbOutput = ["phone\tdevice"];
    await Probe();
    Check(GetField<int>("_emptyPnpSnapshots") == 0, "a restored interface resets disconnection confirmation");
    FakeDeviceState.Pnp.Clear();
    var beforeDisconnect = FakeDeviceState.Commands.Count;
    await Probe();
    Check(DeviceMonitor.Devices.Count == 1, "a new single empty snapshot after recovery does not disconnect the phone");
    FakeDeviceState.PnpFails = true;
    await Probe();
    Check(DeviceMonitor.Devices.Count == 1, "a failed WMI query does not count as an empty PnP snapshot");
    FakeDeviceState.PnpFails = false;
    await Probe();
    Check(DeviceMonitor.Devices.Count == 1, "WMI failure breaks consecutive empty snapshot confirmation");
    await Probe();
    Check(DeviceMonitor.Devices.Count == 0, "two successful empty snapshots after WMI recovers confirm disconnection");
    Check(FakeDeviceState.Commands.Count == beforeDisconnect, "PnP disconnection recovery never falls back to protocol commands");

    Reset();
    SetField("_startupScanPending", true);
    FakeDeviceState.AdbOutput = ["192.168.1.2:5555\tdevice"];
    await Probe();
    Check(DeviceMonitor.Devices.Count == 1, "startup scan discovers a wireless device");
    DeviceMonitor.SetDetection([], null, null);
    await Probe();
    Check(DeviceMonitor.Devices.SequenceEqual([("192.168.1.2:5555", "ADB")]),
        "wireless recovery republishes the same device after an external cache clear");

    Reset();
    DeviceMonitor.SetDetection([("adb-phone._adb-tls-connect._tcp", "ADB")], null, null);
    Check(GetField<DateTime>("_wirelessSeenUtc") > DateTime.UtcNow.AddSeconds(-5), "mDNS wireless serial refreshes the recovery window");
    DeviceMonitor.SetDetection([("adb-phone._adb-tls-connect._tcp", "离线")], null, null);
    Check(DeviceMonitor.Devices.Count == 0, "offline mDNS wireless residue is removed");

    Console.WriteLine($"ALL {count} CHECKS PASSED. Fake WMI and tool responses only; no device commands ran.");
}
finally
{
    DeviceMonitor.StopDeviceWatch();
}
