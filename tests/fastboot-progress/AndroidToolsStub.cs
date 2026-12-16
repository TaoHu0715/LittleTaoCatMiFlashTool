namespace RomExtractor.Services;

internal static class AndroidTools
{
    public static string? ToolPath(string executable) =>
        throw new InvalidOperationException("Device tool resolution is forbidden in this offline suite.");
}
