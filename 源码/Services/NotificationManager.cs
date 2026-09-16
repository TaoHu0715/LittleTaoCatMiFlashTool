using Microsoft.UI.Xaml;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace RomExtractor.Services;

/// <summary>系统通知管理器。</summary>
public static class NotificationManager
{
    private static bool _isEnabled = true;
    /// <summary>是否启用通知</summary>
    public static bool IsEnabled
    {
        get => _isEnabled;
        set { _isEnabled = value; SaveSettings(); }
    }

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "notification_settings.json");

    /// <summary>保存设置。</summary>
    private static void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, System.Text.Json.JsonSerializer.Serialize(new { IsEnabled }));
        }
        catch { }
    }

    /// <summary>加载设置。</summary>
    public static void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var json = File.ReadAllText(SettingsPath);
            var data = System.Text.Json.JsonSerializer.Deserialize<NotificationSettings>(json);
            if (data is not null) _isEnabled = data.IsEnabled;
        }
        catch { }
    }

    private sealed record NotificationSettings(bool IsEnabled);

    /// <summary>显示 Toast 通知。</summary>
    public static void ShowNotification(string title, string message, string? imageUrl = null)
    {
        if (!_isEnabled) return;

        try
        {
            var toastXml = CreateToastXml(title, message, imageUrl);
            var toast = new ToastNotification(toastXml);
            toast.ExpirationTime = DateTimeOffset.Now.AddSeconds(10);
            ToastNotificationManager.CreateToastNotifier("RomExtractor").Show(toast);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"通知发送失败: {ex.Message}");
        }
    }

    /// <summary>创建 Toast XML。</summary>
    private static XmlDocument CreateToastXml(string title, string message, string? imageUrl = null)
    {
        var imageElement = "";
        if (!string.IsNullOrEmpty(imageUrl))
        {
            imageElement = $"<image src='{imageUrl}' placement='appLogoOverride' hint-crop='circle'/>";
        }

        var xml = $@"
        <toast>
            <visual>
                <binding template='ToastGeneric'>
                    <text>{EscapeXml(title)}</text>
                    <text>{EscapeXml(message)}</text>
                    {imageElement}
                </binding>
            </visual>
            <audio src='ms-winsoundevent:Notification.Default'/>
        </toast>";

        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    private static string EscapeXml(string text)
    {
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }

    /// <summary>下载完成通知。</summary>
    public static void NotifyDownloadComplete(string fileName, string? hashStatus = null)
    {
        var message = string.IsNullOrEmpty(hashStatus)
            ? $"文件 {fileName} 下载完成"
            : $"文件 {fileName} 下载完成 ({hashStatus})";
        ShowNotification("下载完成", message);
    }

    /// <summary>下载失败通知。</summary>
    public static void NotifyDownloadFailed(string fileName, string? error = null)
    {
        var message = string.IsNullOrEmpty(error)
            ? $"文件 {fileName} 下载失败"
            : $"文件 {fileName} 下载失败: {error}";
        ShowNotification("下载失败", message);
    }

    /// <summary>校验失败通知。</summary>
    public static void NotifyHashVerificationFailed(string fileName)
    {
        ShowNotification("校验失败", $"文件 {fileName} 校验失败，请重新下载");
    }

    /// <summary>打开通知设置。</summary>
    public static async void OpenSettings(Window window)
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:notifications"));
        }
        catch
        {
            // 打开系统设置失败时不做处理
        }
    }
}
