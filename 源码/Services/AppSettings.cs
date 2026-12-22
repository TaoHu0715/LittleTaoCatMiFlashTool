using System.Text.Json;

namespace RomExtractor.Services;

/// <summary>
/// 应用设置持久化。
///
/// 注意：本程序以 unpackaged 方式运行（WindowsPackageType=None），
/// 此时 Windows.Storage.ApplicationData.Current 会直接抛异常，
/// 原来那 7 处调用又被 catch { } 吞掉，导致「主题」「日志保留天数」其实从来没保存成功过。
/// 因此统一落到 %AppData%\RomExtractor\settings.json，与本程序其它数据目录保持一致。
/// </summary>
public static class AppSettings
{
    public const int DefaultLogRetentionDays = 30;
    public const string DefaultTheme = "default";

    private const string KeyLogRetentionDays = "LogRetentionDays";
    private const string KeyTheme = "Theme";

    private static readonly object _lock = new();
    private static Dictionary<string, JsonElement>? _cache;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "settings.json");

    private static Dictionary<string, JsonElement> Load()
    {
        if (_cache is not null) return _cache;
        try
        {
            if (File.Exists(FilePath))
                _cache = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(FilePath));
        }
        catch { }
        return _cache ??= new Dictionary<string, JsonElement>();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // 原子写：半写的 settings.json 会让全部设置丢失（Load 失败回退空字典）
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Load()));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { }
    }

    /// <summary>读取字符串设置，不存在返回 null（用于区分「未设置」和「设置为默认值」）。</summary>
    public static string? GetString(string key)
    {
        lock (_lock)
            return Load().TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
    }

    public static int GetInt(string key, int fallback)
    {
        lock (_lock)
        {
            if (!Load().TryGetValue(key, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var m)) return m;
            return fallback;
        }
    }

    public static bool GetBool(string key, bool fallback = false)
    {
        lock (_lock)
        {
            if (!Load().TryGetValue(key, out var value)) return fallback;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
                _ => fallback
            };
        }
    }

    public static void Set(string key, string? value)
    {
        lock (_lock)
        {
            var d = Load();
            if (value is null) d.Remove(key);
            else d[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    public static void Set(string key, int value)
    {
        lock (_lock)
        {
            Load()[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    public static void Set(string key, bool value)
    {
        lock (_lock)
        {
            Load()[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
    }

    /// <summary>日志保留天数（9999 = 永久保留）。</summary>
    public static int LogRetentionDays
    {
        get => GetInt(KeyLogRetentionDays, DefaultLogRetentionDays);
        set => Set(KeyLogRetentionDays, value);
    }

    /// <summary>主题：default / light / dark。</summary>
    public static string Theme
    {
        get => GetString(KeyTheme) ?? DefaultTheme;
        set => Set(KeyTheme, value);
    }
}
