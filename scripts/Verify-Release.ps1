#Requires -Version 5.1
[CmdletBinding()]
param([string]$ReleaseDirectory = $PSScriptRoot)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ReleaseDirectory = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$expectedThumbprint = '2CF5DF9D6700EC9E0676F82E25560F4157946FDF'
$setupPath = Join-Path $ReleaseDirectory 'setup.iss'
$certificatePath = Join-Path $ReleaseDirectory 'cert.cer'
$manifestPath = Join-Path $ReleaseDirectory 'SHA256SUMS.txt'
$signaturePath = Join-Path $ReleaseDirectory 'SHA256SUMS.txt.sig'

foreach ($path in @($setupPath, $certificatePath, $manifestPath, $signaturePath)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Required release verification file is missing: $([IO.Path]::GetFileName($path))" }
}

$setupText = [IO.File]::ReadAllText($setupPath, [Text.Encoding]::UTF8)
$versionMatch = [regex]::Match($setupText, '(?m)^AppVersion=([0-9A-Za-z.-]+)\r?$')
if (-not $versionMatch.Success) { throw 'Installer version is missing or invalid.' }
$releaseVersion = $versionMatch.Groups[1].Value

$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
if ($certificate.Thumbprint -ne $expectedThumbprint) { throw 'Release certificate thumbprint does not match the pinned publisher.' }
$signatureText = [IO.File]::ReadAllText($signaturePath, [Text.Encoding]::UTF8)
$signatureMatch = [regex]::Match($signatureText, '(?s)\ASignerThumbprint=([A-Fa-f0-9]{40})\r?\nSignature=([A-Za-z0-9+/=]+)\r?\n?\z')
if (-not $signatureMatch.Success -or $signatureMatch.Groups[1].Value.ToUpperInvariant() -ne $expectedThumbprint) {
    throw 'Checksum manifest signature metadata is invalid.'
}

$manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
$signatureBytes = [Convert]::FromBase64String($signatureMatch.Groups[2].Value)
$rsaVerifier = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPublicKey($certificate)
if (-not $rsaVerifier) { throw 'Release verification certificate does not contain an RSA public key.' }
try {
    if (-not $rsaVerifier.VerifyData(
        $manifestBytes,
        $signatureBytes,
        [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)) {
        throw 'Checksum manifest digital signature is invalid.'
    }
} finally {
    $rsaVerifier.Dispose()
}

$manifestText = [Text.Encoding]::UTF8.GetString($manifestBytes)
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$verified = [Collections.Generic.List[string]]::new()
foreach ($line in ($manifestText -split '\r?\n' | Where-Object { $_.Length -gt 0 })) {
    if ($line -notmatch '^([A-Fa-f0-9]{64})  ([^\\/:*?"<>|]+)$') { throw "Invalid checksum manifest entry: $line" }
    $expectedHash = $Matches[1].ToUpperInvariant()
    $fileName = $Matches[2]
    if ($fileName -eq '.' -or $fileName -eq '..' -or -not $seen.Add($fileName)) { throw "Unsafe or duplicate checksum entry: $fileName" }
    $filePath = Join-Path $ReleaseDirectory $fileName
    if (-not (Test-Path -LiteralPath $filePath -PathType Leaf)) { throw "Release asset is missing: $fileName" }
    $actualHash = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash
    if ($actualHash -ne $expectedHash) { throw "SHA-256 mismatch: $fileName" }

    if ([IO.Path]::GetExtension($fileName) -eq '.exe') {
        $authenticode = Get-AuthenticodeSignature -LiteralPath $filePath
        if (-not $authenticode.SignerCertificate -or $authenticode.SignerCertificate.Thumbprint -ne $expectedThumbprint) {
            throw "Installer is not signed by the pinned publisher: $fileName"
        }
        if ($authenticode.Status -in @('NotSigned', 'HashMismatch', 'NotSupported')) {
            throw "Installer Authenticode signature is invalid: $fileName ($($authenticode.Status))"
        }
    }
    $verified.Add($fileName)
}

foreach ($requiredAsset in @(
    'cert.cer',
    'Verify-Release.ps1',
    "LittleTaoCatMiFlashTool_Setup_v${releaseVersion}_x64.exe",
    "LittleTaoCatMiFlashTool_Setup_v${releaseVersion}_arm64.exe",
    "LittleTaoCatMiFlashTool_Portable_v${releaseVersion}_x64.zip",
    "LittleTaoCatMiFlashTool_Portable_v${releaseVersion}_arm64.zip"
)) {
    if (-not $seen.Contains($requiredAsset)) { throw "Required release asset is not covered by the signed manifest: $requiredAsset" }
}

Write-Output 'SIGNATURE=VALID'
Write-Output ('SHA256_ASSETS_VERIFIED=' + $verified.Count)
$verified | ForEach-Object { Write-Output ('VERIFIED=' + $_) }
