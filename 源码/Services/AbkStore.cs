using System.Security.Cryptography;
using System.Text;

namespace RomExtractor.Services;

/// <summary>ABK GitHub PAT 本地存储（DPAPI 当前用户加密）。</summary>
public static class AbkStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RomExtractor.ABK.v1");

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RomExtractor", "abk.dat");

    public static string? Token { get; private set; }

    public static string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var b64 = File.ReadAllText(FilePath).Trim();
            var dec = ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.CurrentUser);
            Token = Encoding.UTF8.GetString(dec);
            return Token;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(string token)
    {
        var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, Convert.ToBase64String(enc));
        Token = token;
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
        }
        catch { }
        Token = null;
    }
}
