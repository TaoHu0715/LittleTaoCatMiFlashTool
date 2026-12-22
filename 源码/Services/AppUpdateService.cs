using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>Checks signed GitHub Releases and downloads the matching installer.</summary>
public static class AppUpdateService
{
    public const string Owner = "TaoHu0715";
    public const string Repository = "LittleTaoCatMiFlashTool";
    public const string PublisherThumbprint = "2CF5DF9D6700EC9E0676F82E25560F4157946FDF";

    private const string ApiRoot = "https://api.github.com/repos/" + Owner + "/" + Repository;
    private const long MaxInstallerBytes = 512L * 1024 * 1024;
    private static readonly HttpClient Client = CreateClient();
    private static readonly Regex VersionPattern = new(
        @"\Av?(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?<pre>[-.]?[A-Za-z][0-9A-Za-z.-]*)?\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ManifestLinePattern = new(
        @"\A([A-Fa-f0-9]{64})  ([^\\/:*?""<>|]+)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SignaturePattern = new(
        @"\ASignerThumbprint=([A-Fa-f0-9]{40})\r?\nSignature=([A-Za-z0-9+/=]+)\r?\n?\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { UseProxy = true };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LittleTaoCatMiFlashTool-Updater");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    public sealed record UpdateInfo(
        string Version,
        string TagName,
        string ReleaseUrl,
        string ReleaseNotes,
        bool IsPrerelease,
        string InstallerName,
        Uri InstallerUrl);

    private sealed class ReleaseDto
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("draft")] public bool Draft { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
        [JsonPropertyName("body")] public string Body { get; set; } = "";
        [JsonPropertyName("assets")] public List<AssetDto> Assets { get; set; } = new();
    }

    private sealed class AssetDto
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("browser_download_url")] public string Url { get; set; } = "";
    }

    public static async Task<UpdateInfo?> CheckAsync(
        string currentVersion,
        string architecture,
        CancellationToken cancellationToken = default)
    {
        if (architecture is not ("x64" or "arm64"))
            throw new PlatformNotSupportedException($"不支持在线更新的系统架构：{architecture}");

        using var response = await Client.GetAsync(
            ApiRoot + "/releases?per_page=100",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var releases = await JsonSerializer.DeserializeAsync<List<ReleaseDto>>(
            stream, cancellationToken: cancellationToken).ConfigureAwait(false) ?? new();

        var candidates = new List<(ReleaseDto Release, string Version, string InstallerName, Uri InstallerUrl)>();
        foreach (var release in releases)
        {
            if (release.Draft || !TryNormalizeVersion(release.TagName, out var version)) continue;
            var installerName = GetInstallerAssetName(release.TagName, architecture);
            var asset = release.Assets.FirstOrDefault(a =>
                a.Name.Equals(installerName, StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(a.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);
            if (asset is null || !Uri.TryCreate(asset.Url, UriKind.Absolute, out var installerUri)) continue;

            // New releases must carry the signed manifest and public certificate used to authenticate it.
            if (!HasSecureAsset(release, "SHA256SUMS.txt") ||
                !HasSecureAsset(release, "SHA256SUMS.txt.sig") ||
                !HasSecureAsset(release, "cert.cer")) continue;
            candidates.Add((release, version, installerName, installerUri));
        }

        var newest = candidates
            .OrderByDescending(c => c.Version, Comparer<string>.Create(CompareVersions))
            .FirstOrDefault();
        if (newest.Release is null) throw new InvalidDataException("GitHub Releases 中没有找到带完整签名校验附件的安装包。");
        if (CompareVersions(newest.Version, currentVersion) <= 0) return null;
        if (!Uri.TryCreate(newest.Release.HtmlUrl, UriKind.Absolute, out var releaseUrl) ||
            releaseUrl.Scheme != Uri.UriSchemeHttps ||
            !releaseUrl.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHub Release 页面地址无效。");

        return new UpdateInfo(
            newest.Version,
            newest.Release.TagName,
            releaseUrl.AbsoluteUri,
            newest.Release.Body ?? "",
            newest.Release.Prerelease,
            newest.InstallerName,
            newest.InstallerUrl);
    }

    public static string GetInstallerAssetName(string tagName, string architecture)
    {
        if (architecture is not ("x64" or "arm64"))
            throw new PlatformNotSupportedException($"不支持的系统架构：{architecture}");
        if (!TryNormalizeVersion(tagName, out var version))
            throw new FormatException($"Release 版本号无效：{tagName}");
        return $"LittleTaoCatMiFlashTool_Setup_v{version}_{architecture}.exe";
    }

    /// <summary>Downloads only after validating the signed manifest, then verifies the installer hash.</summary>
    public static async Task<string> DownloadAndVerifyInstallerAsync(
        UpdateInfo update,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var releaseApi = $"{ApiRoot}/releases/tags/{Uri.EscapeDataString(update.TagName)}";
        using var apiResponse = await Client.GetAsync(releaseApi, cancellationToken).ConfigureAwait(false);
        apiResponse.EnsureSuccessStatusCode();
        await using var apiStream = await apiResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var release = await JsonSerializer.DeserializeAsync<ReleaseDto>(
            apiStream, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub Release 信息为空。");
        if (!release.TagName.Equals(update.TagName, StringComparison.Ordinal))
            throw new InvalidDataException("GitHub 返回的 Release 版本与待更新版本不一致。");

        var manifest = GetSecureAssetUrl(release, "SHA256SUMS.txt");
        var signature = GetSecureAssetUrl(release, "SHA256SUMS.txt.sig");
        var certificate = GetSecureAssetUrl(release, "cert.cer");
        var manifestBytes = await GetSmallAssetAsync(manifest, 2 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        var signatureBytes = await GetSmallAssetAsync(signature, 16 * 1024, cancellationToken).ConfigureAwait(false);
        var certificateBytes = await GetSmallAssetAsync(certificate, 64 * 1024, cancellationToken).ConfigureAwait(false);
        var hashes = VerifySignedManifest(manifestBytes, signatureBytes, certificateBytes, PublisherThumbprint);
        if (!hashes.TryGetValue(update.InstallerName, out var expectedHash))
            throw new InvalidDataException("安装包未包含在已签名的 SHA-256 清单中。");

        var installerUrl = GetSecureAssetUrl(release, update.InstallerName);
        if (installerUrl != update.InstallerUrl)
            throw new InvalidDataException("安装包下载地址与刚才检查的 Release 不一致，请重新检查更新。");

        var updateDirectory = Path.Combine(Path.GetTempPath(), "LittleTaoCatMiFlashTool", "Updates");
        Directory.CreateDirectory(updateDirectory);
        var destination = Path.Combine(updateDirectory, update.InstallerName);
        var partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, installerUrl);
            using var response = await Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var length = response.Content.Headers.ContentLength;
            if (length is > MaxInstallerBytes)
                throw new InvalidDataException("安装包体积超过安全上限。");

            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                long received = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    received += read;
                    if (received > MaxInstallerBytes)
                        throw new InvalidDataException("安装包体积超过安全上限。");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (length is > 0) progress?.Report(Math.Min(100, received * 100d / length.Value));
                }
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (length is > 0 && received != length.Value)
                    throw new EndOfStreamException($"安装包下载不完整：收到 {received} / {length.Value} 字节。");
            }

            byte[] hashBytes;
            await using (var hashStream = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                hashBytes = await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false);
            var actualHash = Convert.ToHexString(hashBytes);
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(actualHash), Convert.FromHexString(expectedHash)))
                throw new InvalidDataException("安装包 SHA-256 校验失败，已拒绝运行该文件。");

            File.Move(partial, destination, overwrite: true);
            progress?.Report(100);
            return destination;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }
        }
    }

    public static IReadOnlyDictionary<string, string> VerifySignedManifest(
        byte[] manifestBytes,
        byte[] signatureBytes,
        byte[] certificateBytes,
        string expectedThumbprint)
    {
        using var certificate = new X509Certificate2(certificateBytes);
        var pinned = NormalizeThumbprint(expectedThumbprint);
        if (!certificate.Thumbprint.Equals(pinned, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Release 证书指纹与应用内置的发布者指纹不匹配。");

        var signatureText = Encoding.UTF8.GetString(signatureBytes);
        var signatureMatch = SignaturePattern.Match(signatureText);
        if (!signatureMatch.Success ||
            !signatureMatch.Groups[1].Value.Equals(pinned, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("SHA-256 清单签名格式或发布者指纹无效。");

        using var rsa = certificate.GetRSAPublicKey()
            ?? throw new CryptographicException("发布证书不包含 RSA 公钥。");
        var signature = Convert.FromBase64String(signatureMatch.Groups[2].Value);
        if (!rsa.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException("SHA-256 清单签名验证失败。");

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in Encoding.UTF8.GetString(manifestBytes).Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            var match = ManifestLinePattern.Match(line);
            if (!match.Success || !hashes.TryAdd(match.Groups[2].Value, match.Groups[1].Value.ToUpperInvariant()))
                throw new InvalidDataException("SHA-256 清单存在格式错误或重复文件名。");
        }
        if (hashes.Count == 0) throw new InvalidDataException("SHA-256 清单为空。");
        return hashes;
    }

    public static int CompareVersions(string left, string right)
    {
        if (!TryParseVersion(left, out var a)) throw new FormatException($"版本号无效：{left}");
        if (!TryParseVersion(right, out var b)) throw new FormatException($"版本号无效：{right}");
        var numberCompare = a.Major.CompareTo(b.Major);
        if (numberCompare == 0) numberCompare = a.Minor.CompareTo(b.Minor);
        if (numberCompare == 0) numberCompare = a.Patch.CompareTo(b.Patch);
        if (numberCompare != 0) return numberCompare;
        if (a.Prerelease.Length == 0 || b.Prerelease.Length == 0)
            return a.Prerelease.Length == b.Prerelease.Length ? 0 : a.Prerelease.Length == 0 ? 1 : -1;
        return ComparePrerelease(a.Prerelease, b.Prerelease);
    }

    private static bool TryNormalizeVersion(string tagName, out string version)
    {
        version = tagName.Trim();
        if (version.StartsWith('v') || version.StartsWith('V')) version = version[1..];
        return TryParseVersion(version, out _);
    }

    private static bool TryParseVersion(string value, out (int Major, int Minor, int Patch, string Prerelease) parsed)
    {
        parsed = default;
        var match = VersionPattern.Match(value.Trim());
        if (!match.Success ||
            !int.TryParse(match.Groups["major"].Value, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, out var patch)) return false;
        var prerelease = match.Groups["pre"].Value.TrimStart('-', '.');
        parsed = (major, minor, patch, prerelease);
        return true;
    }

    private static bool HasSecureAsset(ReleaseDto release, string name)
        => release.Assets.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                  Uri.TryCreate(a.Url, UriKind.Absolute, out var uri) &&
                                  uri.Scheme == Uri.UriSchemeHttps);

    private static Uri GetSecureAssetUrl(ReleaseDto release, string name)
    {
        var asset = release.Assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (asset is null || !Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException($"Release 缺少安全的下载附件：{name}");
        return uri;
    }

    private static async Task<byte[]> GetSmallAssetAsync(Uri uri, int maxBytes, CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
            throw new InvalidDataException($"发布校验附件过大：{uri.Segments.Last()}");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream(Math.Min(maxBytes, 16 * 1024));
        var buffer = new byte[8192];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maxBytes)
                throw new InvalidDataException("发布校验附件超过安全大小。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static int ComparePrerelease(string left, string right)
    {
        var a = left.Split(new[] { '.', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var b = right.Split(new[] { '.', '-' }, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var aNumeric = ulong.TryParse(a[i], out var aNumber);
            var bNumeric = ulong.TryParse(b[i], out var bNumber);
            var compare = aNumeric && bNumeric
                ? aNumber.CompareTo(bNumber)
                : aNumeric != bNumeric
                    ? (aNumeric ? -1 : 1)
                    : StringComparer.OrdinalIgnoreCase.Compare(a[i], b[i]);
            if (compare != 0) return compare;
        }
        return a.Length.CompareTo(b.Length);
    }

    private static string NormalizeThumbprint(string thumbprint)
        => new string(thumbprint.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
}
