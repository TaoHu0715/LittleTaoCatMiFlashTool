using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RomExtractor.Services.Edl;

public static class EdlStorageInfoParser
{
    public static EdlStorageInfo Parse(string text)
    {
        text = WebUtility.HtmlDecode(text);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(text, @"\{[^{}]*\}"))
        {
            try
            {
                using var json = JsonDocument.Parse(match.Value);
                foreach (var property in json.RootElement.EnumerateObject())
                    values[property.Name] = property.Value.ToString();
            }
            catch (JsonException) { }
        }
        string Value(string key)
        {
            if (values.TryGetValue(key, out var value)) return value;
            var match = Regex.Match(text, $@"(?<![A-Za-z0-9_])""?{Regex.Escape(key)}""?\s*[:=]\s*""([^""]+)""", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }
        long Number(string key) => ParseNumber(Value(key));
        static string NormalizeType(string value) => value.Trim().ToLowerInvariant() switch
        {
            "ufs" => "UFS",
            "emmc" => "eMMC",
            _ => value.Trim()
        };

        string type = "", vendor = "", model = "", serial = "";
        var banner = Regex.Match(text, @"INFO:\s*(ufs|emmc)\s*:\s*([^""<\r\n]+)", RegexOptions.IgnoreCase);
        if (banner.Success)
        {
            type = NormalizeType(banner.Groups[1].Value);
            var parts = Regex.Split(banner.Groups[2].Value.Trim(), @"\s+");
            vendor = parts[0];
            if (parts.Length > 1) model = string.Join(" ", parts.Skip(1));
        }
        var reportedType = Value("mem_type");
        if (reportedType.Length == 0) reportedType = Value("storage_type");
        if (reportedType.Length > 0) type = NormalizeType(reportedType);
        if (model.Length == 0) model = Value("prod_name");
        var inquiry = Regex.Match(text, @"Inquiry Command Output:\s*([A-Za-z0-9]+)\s+([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase);
        if (inquiry.Success)
        {
            if (vendor.Length == 0) vendor = inquiry.Groups[1].Value;
            if (model.Length == 0) model = inquiry.Groups[2].Value;
        }
        var serialMatch = Regex.Match(text, @"Chip serial num \(([^)]+)\)", RegexOptions.IgnoreCase);
        if (serialMatch.Success) serial = serialMatch.Groups[1].Value.Trim();
        else if (Number("serial_num") is > 0 and var serialNumber) serial = $"0x{serialNumber:X}";

        var blockSize = Number("block_size");
        if (blockSize == 0) blockSize = Number("SECTOR_SIZE_IN_BYTES");
        if (blockSize == 0)
        {
            var size = Regex.Match(text, @"Logical Block Size:\s*(0x[0-9a-f]+|\d+)", RegexOptions.IgnoreCase);
            if (size.Success) blockSize = ParseNumber(size.Groups[1].Value);
        }
        var sectorSize = blockSize is >= 512 and <= 65536 && (blockSize & (blockSize - 1)) == 0
            ? (int)blockSize : 0;
        var blocks = Number("total_blocks");
        if (blocks == 0)
        {
            var count = Regex.Match(text, @"Logical Block Count:\s*(0x[0-9a-f]+|\d+)", RegexOptions.IgnoreCase);
            if (count.Success) blocks = ParseNumber(count.Groups[1].Value);
        }
        long total = 0;
        if (blocks > 0 && sectorSize > 0 && blocks <= long.MaxValue / sectorSize) total = blocks * sectorSize;
        var physical = Number("num_physical");
        return new EdlStorageInfo(type.Length > 0 ? type : "未知", vendor, model, total, serial,
            physical is > 0 and <= int.MaxValue ? (int)physical : 0, sectorSize);
    }

    private static long ParseNumber(string text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) && hex >= 0 ? hex : 0;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : 0;
    }
}
