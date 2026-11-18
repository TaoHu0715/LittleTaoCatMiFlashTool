namespace RomExtractor.Models;

/// <summary>logcat 页「只看进程」列表的一项：应用（带中文显示名）或系统进程。
/// 放 Models 而不是页面内部类：x:Bind 的 x:DataType 需要公开可访问的类型。</summary>
public sealed class ProcEntry
{
    public ProcEntry(string name, string displayName, bool isApp, string extra)
    {
        Name = name;
        DisplayName = displayName;
        IsApp = isApp;
        Extra = extra;
    }

    /// <summary>解析目标：应用为包名，进程为进程名。也是去重的键。</summary>
    public string Name { get; }

    /// <summary>列表主文本：应用显示中文名，进程显示进程名。</summary>
    public string DisplayName { get; }

    public bool IsApp { get; }

    /// <summary>应用为「运行中」或空；进程为 PID 列表。</summary>
    public string Extra { get; }

    public bool IsRunning => IsApp && Extra.Length > 0;

    /// <summary>列表左侧小图标：运行中的应用用实心圆，未运行用空心圆，系统进程用方块。</summary>
    public string Icon => IsApp ? (IsRunning ? "\uE73E" : "\uE739") : "\uE7C4";

    /// <summary>列表右侧次要文本：应用显示包名，进程显示「pid ...」。</summary>
    public string Subtitle => IsApp
        ? (IsRunning ? $"运行中 · {Name}" : Name)
        : $"pid {Extra}";

    public override string ToString() => IsApp ? (DisplayName == Name ? Name : $"{DisplayName} ({Name})") : Name;
}
