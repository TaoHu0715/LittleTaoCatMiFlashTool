using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RomExtractor.Services;

static void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException($"App update assertion failed: {label}");
}

Check(AppUpdateService.CompareVersions("0.0.6Beta", "0.0.1") > 0, "newer numeric release is newer than old stable");
Check(AppUpdateService.CompareVersions("0.0.6", "0.0.6Beta") > 0, "stable version supersedes prerelease");
Check(AppUpdateService.CompareVersions("v1.2.0", "1.10.0") < 0, "numeric version parts are not compared lexically");
Check(AppUpdateService.CompareVersions("0.0.6-beta.2", "0.0.6-beta.1") > 0, "prerelease suffixes compare");
Check(AppUpdateService.CompareVersions("0.0.6-beta.10", "0.0.6-beta.2") > 0, "numeric prerelease identifiers compare numerically");
Check(AppUpdateService.GetInstallerAssetName("v0.0.6Beta", "x64") ==
      "LittleTaoCatMiFlashTool_Setup_v0.0.6Beta_x64.exe", "x64 installer asset name");
Check(AppUpdateService.GetInstallerAssetName("v0.0.6Beta", "arm64") ==
      "LittleTaoCatMiFlashTool_Setup_v0.0.6Beta_arm64.exe", "ARM64 installer asset name");

using var key = RSA.Create(2048);
var request = new CertificateRequest(
    "CN=Updater Test Certificate",
    key,
    HashAlgorithmName.SHA256,
    RSASignaturePadding.Pkcs1);
using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
var certificateBytes = certificate.Export(X509ContentType.Cert);
var manifestBytes = Encoding.UTF8.GetBytes(new string('A', 64) + "  Setup.exe\r\n");
var signature = key.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var signatureBytes = Encoding.UTF8.GetBytes(
    $"SignerThumbprint={certificate.Thumbprint}\r\nSignature={Convert.ToBase64String(signature)}\r\n");
var hashes = AppUpdateService.VerifySignedManifest(
    manifestBytes, signatureBytes, certificateBytes, certificate.Thumbprint);
Check(hashes.TryGetValue("Setup.exe", out var expected) && expected == new string('A', 64),
    "manifest signature authenticates installer hash");

var alteredManifest = Encoding.UTF8.GetBytes(new string('B', 64) + "  Setup.exe\r\n");
var rejected = false;
try
{
    AppUpdateService.VerifySignedManifest(
        alteredManifest, signatureBytes, certificateBytes, certificate.Thumbprint);
}
catch (CryptographicException) { rejected = true; }
Check(rejected, "tampered manifest rejected");

rejected = false;
try
{
    AppUpdateService.VerifySignedManifest(manifestBytes, signatureBytes, certificateBytes, new string('0', 40));
}
catch (CryptographicException) { rejected = true; }
Check(rejected, "certificate thumbprint pin enforced");

Console.WriteLine("PASS release version ordering, architecture asset naming, and signed-manifest tamper rejection.");

