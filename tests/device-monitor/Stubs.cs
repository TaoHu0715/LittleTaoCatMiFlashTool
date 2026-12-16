namespace System.Management
{
    public sealed class WqlEventQuery
    {
        public WqlEventQuery(string query) { }
    }
    public sealed class ManagementEventWatcher : IDisposable
    {
        public ManagementEventWatcher(WqlEventQuery query) { }
        public event Action<object?, object?>? EventArrived { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
    public sealed class ManagementObjectSearcher : IDisposable
    {
        public ManagementObjectSearcher(string query) { }
        public IEnumerable<ManagementObject> Get() => FakeDeviceState.PnpFails
            ? throw new InvalidOperationException("Simulated WMI failure") : FakeDeviceState.Pnp;
        public void Dispose() { }
    }
    public sealed class ManagementObject(Dictionary<string, object?> properties)
    {
        public object? this[string name] => properties.GetValueOrDefault(name);
    }
}

public static class FakeDeviceState
{
    public static List<System.Management.ManagementObject> Pnp = [];
    public static bool PnpFails;
    public static List<string> AdbOutput = [];
    public static List<string> FastbootOutput = [];
    public static List<string> Commands = [];
    public static List<string> UiLogs = [];
    public static void SetPnp(string id, string name, params string[] compatibleIds) => Pnp =
    [new(new() { ["PNPDeviceID"] = id, ["Name"] = name, ["CompatibleID"] = compatibleIds })];
}

namespace RomExtractor
{
    public static class MainWindow
    {
        public static string? SelectedSerial { get; set; }
        public static FakeLogView? GlobalLogs { get; } = new();
    }
    public sealed class FakeLogView
    {
        public void Log(string level, string text) => FakeDeviceState.UiLogs.Add(text);
    }
}

namespace RomExtractor.Services
{
    internal static class UsbCmNotify
    {
        public static bool TryRegister(Action onChange) => true;
        public static void Unregister() { }
    }
    public static class AndroidTools
    {
        public static string? ToolPath(string name) => name;
        public static Task<List<string>> RunToolLines(string exe, string args,
            CancellationToken ct = default, TimeSpan? timeout = null, bool logCmd = true)
        {
            FakeDeviceState.Commands.Add(exe + " " + args);
            return Task.FromResult((exe == "adb.exe" ? FakeDeviceState.AdbOutput : FakeDeviceState.FastbootOutput).ToList());
        }
    }
    public static class EncryptedLogger
    {
        public static void Log(string level, string category, string text) { }
    }
}
