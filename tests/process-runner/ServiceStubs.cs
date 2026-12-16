namespace RomExtractor.Services;

internal static class AndroidTools
{
    public static string? KmiFromUname(string uname) => uname.StartsWith("6.6.", StringComparison.Ordinal)
        ? "android15-6.6" : null;
}
