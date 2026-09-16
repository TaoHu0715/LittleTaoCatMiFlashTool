using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace RomExtractor.Services;

/// <summary>代理类型。</summary>
public enum ProxyType
{
    None,
    Http,
    Socks5
}

/// <summary>代理设置。</summary>
public sealed class ProxySettings : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnProp([CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    private ProxyType _type = ProxyType.None;
    /// <summary>代理类型</summary>
    public ProxyType Type
    {
        get => _type;
        set { _type = value; OnProp(); OnProp(nameof(IsEnabled)); }
    }

    private string _address = "";
    /// <summary>代理地址</summary>
    public string Address
    {
        get => _address;
        set { _address = value; OnProp(); }
    }

    private int _port = 1080;
    /// <summary>代理端口</summary>
    public int Port
    {
        get => _port;
        set { _port = value; OnProp(); }
    }

    private string _username = "";
    /// <summary>用户名（可选）</summary>
    public string Username
    {
        get => _username;
        set { _username = value; OnProp(); }
    }

    private string _password = "";
    /// <summary>密码（可选）</summary>
    public string Password
    {
        get => _password;
        set { _password = value; OnProp(); }
    }

    /// <summary>是否启用代理</summary>
    public bool IsEnabled => Type != ProxyType.None;

    /// <summary>获取代理描述文本</summary>
    public string GetDescription()
    {
        if (!IsEnabled) return "不使用代理";
        var auth = !string.IsNullOrEmpty(Username) ? $" ({Username}:***@)" : "";
        return $"{Type} {Address}:{Port}{auth}";
    }

    /// <summary>保存到设置文件。</summary>
    public void Save()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RomExtractor", "proxy_settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var json = System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch { }
    }

    /// <summary>从设置文件加载。</summary>
    public static ProxySettings Load()
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RomExtractor", "proxy_settings.json");
            if (!File.Exists(path)) return new ProxySettings();
            var json = File.ReadAllText(path);
            return System.Text.Json.JsonSerializer.Deserialize<ProxySettings>(json) ?? new ProxySettings();
        }
        catch
        {
            return new ProxySettings();
        }
    }
}
