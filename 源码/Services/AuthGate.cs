using System.Security.Cryptography;
using System.Text;

namespace RomExtractor.Services;

/// <summary>
/// 启动密码验证：防止未授权使用。验证逻辑混淆分散，配合 Obfuscar 提高逆向门槛。
/// 密码以哈希常量形式存储，源码里不记录明文。
/// ⚠️ 还原必须是纯计算：早期版本在初始化与 Deobf 各 XOR 一次且 Obf 原地改数组，
/// 导致第一次 Verify 把密钥段改坏（必失败）、第二次恰好改回（必成功）的交替 bug（实证）。
/// </summary>
internal static class AuthGate
{
    // 启动密码的 SHA256 拆 4 段、每段与对应魔数异或后的密文常量（运行时异或还原，绝不改写自身）
    private static readonly byte[] _p1 = { 0xB2, 0x9A, 0x50, 0xEE, 0x6E, 0x74, 0x17, 0x64 };
    private static readonly byte[] _p2 = { 0xFC, 0xA3, 0x3A, 0x68, 0x40, 0x42, 0x75, 0xFF };
    private static readonly byte[] _p3 = { 0x34, 0xD4, 0xB0, 0x49, 0x72, 0x01, 0xE2, 0x61 };
    private static readonly byte[] _p4 = { 0x6D, 0x18, 0x00, 0xF1, 0x1F, 0x7D, 0xE0, 0x63 };
    private static readonly byte[] _keys = { 0x42, 0x9F, 0x1D, 0x5C };

    /// <summary>还原期望 hash：纯计算，不动任何字段状态（幂等，可重复调用）。</summary>
    private static byte[] ExpectedHash()
    {
        var full = new byte[32];
        var segs = new[] { _p1, _p2, _p3, _p4 };
        for (var s = 0; s < 4; s++)
            for (var i = 0; i < 8; i++)
                full[s * 8 + i] = (byte)(segs[s][i] ^ _keys[s]);
        return full;
    }

    /// <summary>验证输入密码。返回 true=通过，false=拒绝。</summary>
    public static bool Verify(string input)
    {
        if (string.IsNullOrEmpty(input)) return false;
        try
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            var expected = ExpectedHash();
            if (hash.Length != expected.Length) return false;
            // 常量时间比较防时序侧信道（本地场景意义有限，保持习惯）
            int diff = 0;
            for (int i = 0; i < hash.Length; i++) diff |= hash[i] ^ expected[i];
            return diff == 0;
        }
        catch { return false; }
    }

    // ═══ 解锁码机制（ECDSA P-256）：App 只带公钥——能「验证」解锁码但没有私钥就永远「生成」
    //     不了它。私钥只存在于作者的解锁脚本里（不随安装包分发）。解锁码 = 对本机机器码的
    //     签名，绑定单机：复制到别的机器验证必失败。这就是「密码防不住逆向、签名防得住」
    //     的关键：可验证性 ≠ 可生成性 ═══
    private const string PubKeyX = "uzm0QbS9KEqTDO+TfS4OnGDT/GfaNYJ1RL1UJH5lzsI";
    private const string PubKeyY = "JVjR7mBq1mhjDgbp3mvIh6emQoHMUWOpXSWp1p7MTqo";

    /// <summary>本机机器码：MachineGuid + 主机名的 SHA256 前 16 字节（32 位 hex 大写，无分隔符）。
    /// 规范化输入后直接以 UTF-8 字节做签名验证对象——解锁脚本必须对同一规范串签名。</summary>
    public static string GetMachineCode()
    {
        try
        {
            var guid = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", "") as string ?? "";
            var raw = $"{guid}|{Environment.MachineName}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash, 0, 16);
        }
        catch { return "00000000000000000000000000000000"; }
    }

    private static byte[] B64Pad(string s)
    {
        var pad = (4 - s.Length % 4) % 4;
        return Convert.FromBase64String(s + new string('=', pad));
    }

    /// <summary>校验解锁码：对「机器码|请求码」规范串的 ECDSA-SHA256 签名验证（请求码须与
    /// 本次锁定标记里存储的随机挑战一致）。任何格式/空白差异直接失败。</summary>
    public static bool VerifyUnlockCode(string machineCode, string nonce, string unlockCode)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(machineCode) || string.IsNullOrWhiteSpace(nonce)
                || string.IsNullOrWhiteSpace(unlockCode)) return false;
            // 机器码规范化：仅保留 hex 大写（兼容带横杠/小写的粘贴）；请求码仅保留 hex
            var mc = new string(machineCode.Trim().Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
            var nc = new string(nonce.Trim().Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
            if (mc.Length < 16 || nc.Length < 8) return false;
            // 解锁码规范化：去掉全部空白后 base64 解码
            var sigB64 = new string(unlockCode.Trim().Where(c => !char.IsWhiteSpace(c)).ToArray());
            var data = Encoding.UTF8.GetBytes($"{mc}|{nc}");
            using var ec = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = { X = B64Pad(PubKeyX), Y = B64Pad(PubKeyY) }
            });
            return ec.VerifyData(data, B64Pad(sigB64), HashAlgorithmName.SHA256);
        }
        catch { return false; }
    }

    // ═══ 锁定标记：分散存储于多处（文件 + 注册表），任一处存在即为锁定状态。
    //     已核实 HKCU\Software\LittleTaoCatMiFlashTool 键为锁专属（AppSettings 走 settings.json） ═══
    private const string LockMark = "LCK1";

    private static (string Kind, string Path)[] LockMarks =>
    [
        ("file", System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RomExtractor", ".syslock")),
        ("reg", @"Software\LittleTaoCatMiFlashTool\SysState"),
        ("file", System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CoreUI", "CtfState.db")),
        ("reg", @"Software\Classes\.lstc"),
        ("reg", @"Software\Policies\Microsoft\Windows\EdgeUI\CachedUIState"),
    ];

    /// <summary>是否处于锁定状态（任一标记存在即锁）。</summary>
    public static bool IsLocked()
    {
        foreach (var (kind, path) in LockMarks)
        {
            try
            {
                if (kind == "file") { if (File.Exists(path)) return true; }
                else if (Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path) is not null) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>本次锁定的随机请求码（挑战值）：SetLocked 时随机生成并写进标记。
    /// 解锁码 = 对「机器码|请求码」的签名 → 每次锁定签发的码互不相同、解锁即消费，
    /// 旧码在新一轮锁定后全部作废（防一次性泄露的码终身复用）。</summary>
    public static string GetRequestNonce()
    {
        foreach (var (kind, path) in LockMarks)
        {
            try
            {
                if (kind == "file")
                {
                    if (File.Exists(path))
                    {
                        var t = File.ReadAllText(path);
                        var i = t.IndexOf('|');
                        if (i >= 0 && i < t.Length - 1) return t[(i + 1)..].Trim();
                    }
                }
                else
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path);
                    var v = k?.GetValue(string.Empty) as string;
                    if (!string.IsNullOrEmpty(v))
                    {
                        var i = v.IndexOf('|');
                        if (i >= 0 && i < v.Length - 1) return v[(i + 1)..].Trim();
                    }
                }
            }
            catch { }
        }
        return "";
    }

    /// <summary>写入全部锁定标记（5 次全错触发）。每次生成新的随机请求码；
    /// 尽力而为，任一处成功即可生效。</summary>
    public static void SetLocked()
    {
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
        foreach (var (kind, path) in LockMarks)
        {
            try
            {
                if (kind == "file")
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, $"{LockMark}|{nonce}");
                    File.SetAttributes(path, File.GetAttributes(path) | System.IO.FileAttributes.Hidden);
                }
                else
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path);
                    k?.SetValue(string.Empty, $"{LockMark}|{nonce}");
                }
            }
            catch { }
        }
    }

    /// <summary>解除锁定：清空全部标记。卸载流程必须调用此方法确保重装后不残留锁。</summary>
    public static void Unlock()
    {
        foreach (var (kind, path) in LockMarks)
        {
            try
            {
                if (kind == "file") File.Delete(path);
                else Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            }
            catch { }
        }
    }
}
