using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

public static class EdlPowerResponse
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline;

    private static readonly Regex TargetExecution = new(
        """^[ \t]*(?:\d{1,2}:\d{2}:\d{2}:[ \t]*)?(?:INFO:[ \t]*)?TARGET SAID:[ \t]*(['"])INFO:[ \t]*(?:Will issue reset/power off\b[^'"\r\n]*|bsp_target_reset\(\)(?:[ \t]+[0-9]+)?)\1[ \t]*\r?$""", Options);
    private static readonly Regex Failure = new(
        @"\bNAK\b|\bError\s*:|\bwrite\s+failed\b|\bFunction\s+failed\b|\b(?:timeout|TimeoutException)\b|\btimed\s+out\b|工具超时|工具进程输出未能完整排空|工具输出未读取完整", Options);
    private static readonly Regex ExitCode = new(@"工具退出码\s*=\s*(?<code>[+-]?\d+)", Options);
    private static readonly Regex XmlFrames = new(
        @"^[ \t]*(?:<\?xml\b[^?]*\?>\s*)?<data\b[^>]*>[\s\S]*?</data\s*>[ \t]*\r?$", Options);

    public static bool IsConfirmed(string output, bool allowXmlAck = false)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        // A target-side execution report remains valid if resetting then drops USB.
        if (TargetExecution.IsMatch(output)) return true;
        if (Failure.IsMatch(output)) return false;
        foreach (Match exit in ExitCode.Matches(output))
            if (!long.TryParse(exit.Groups["code"].Value, NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var code) || code != 0) return false;
        if (EdlToolOutput.HasCompletionMarker(output)) return true;
        if (!allowXmlAck) return false;

        foreach (Match frame in XmlFrames.Matches(output))
        {
            try
            {
                var data = XElement.Parse(frame.Value.Trim());
                if (data.Elements().Any(e => e.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase)
                    && e.Attributes().Any(a => a.Name.LocalName.Equals("value", StringComparison.OrdinalIgnoreCase)
                        && a.Value.Equals("ACK", StringComparison.OrdinalIgnoreCase)))) return true;
            }
            catch (System.Xml.XmlException) { }
        }
        return false;
    }
}
