using System.Globalization;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

public static class AdbReadbackFiles
{
    public static string CreateFileName(string serial, string partitionName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = serial + "_" + partitionName + ".img";
        // Wireless serials contain ':', which Windows otherwise interprets as an NTFS stream.
        return new string(name.Select(c => char.IsControl(c) || invalid.Contains(c)
            || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray());
    }

    public static bool TryValidatePull(string localPath, IEnumerable<string> output, out string error)
    {
        var lines = output.ToList();
        error = "";
        var failure = lines.FirstOrDefault(l => Regex.IsMatch(l,
            @"^\s*(?:adb(?:\.exe)?:\s*)?(?:error:|failed\b)", RegexOptions.IgnoreCase));
        if (failure is not null)
        {
            error = failure;
            return false;
        }
        if (!lines.Any(l => Regex.IsMatch(l, @"\b[1-9]\d* files? pulled\b", RegexOptions.IgnoreCase)))
        {
            error = "adb 未确认镜像已拉取。";
            return false;
        }
        try
        {
            var name = Path.GetFileName(localPath);
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(':'))
            {
                error = "本地镜像文件名包含非法字符。";
                return false;
            }
            var file = new FileInfo(localPath);
            if (!file.Exists || file.Length <= 0)
            {
                error = "本地镜像不存在或大小为 0，未确认保存成功。";
                return false;
            }
            foreach (var line in lines)
            {
                var size = Regex.Match(line, @"\((\d+) bytes in\b", RegexOptions.IgnoreCase);
                if (size.Success && (!long.TryParse(size.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var bytes) || file.Length != bytes))
                {
                    error = $"本地镜像大小（{file.Length} 字节）与 adb 报告的传输大小不一致。";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = $"无法验证本地镜像：{ex.Message}";
            return false;
        }
    }
}
