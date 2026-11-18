param(
    [string]$Pfx = '',
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Files
)

# Pfx: path to the code-signing certificate (PFX, empty password).
# Files: files to sign, passed by Inno Setup SignTool.
# Kept ASCII-only on purpose: this file has no BOM, and non-ASCII text in a
# BOM-less .ps1 is decoded with the system ANSI code page, which corrupts paths.

if ([string]::IsNullOrWhiteSpace($Pfx)) {
    $Pfx = Join-Path $PSScriptRoot 'cert.pfx'
}
$Pfx = [System.IO.Path]::GetFullPath($Pfx)

if (-not (Test-Path -LiteralPath $Pfx)) {
    [Console]::Error.WriteLine("cert not found: $Pfx")
    exit 1
}

try {
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($Pfx, '')
} catch {
    [Console]::Error.WriteLine("cert load failed: $($_.Exception.Message)")
    exit 1
}

$failed = 0
foreach ($f in $Files) {
    if ([string]::IsNullOrWhiteSpace($f)) { continue }
    if ($f.StartsWith('/')) { continue }
    if (-not (Test-Path -LiteralPath $f)) {
        [Console]::Error.WriteLine("file not found: $f")
        $failed++
        continue
    }
    try {
        # timestamp first; on network failure fall back to no timestamp.
        # RFC3161 timestamp only matters for verification AFTER cert expiry (2031);
        # a transient digicent/timestamp outage must not break the build.
        $r = Set-AuthenticodeSignature -LiteralPath $f -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com' -ErrorAction SilentlyContinue
        if ($r.Status -ne 'Valid') {
            $r = Set-AuthenticodeSignature -LiteralPath $f -Certificate $cert -HashAlgorithm SHA256 -ErrorAction Stop
        }
        if ($r.Status -ne 'Valid') {
            [Console]::Error.WriteLine("sign failed: $f -> $($r.Status) $($r.StatusMessage)")
            $failed++
        } else {
            [Console]::Out.WriteLine("signed: $f")
        }
    } catch {
        [Console]::Error.WriteLine("sign error: $f -> $($_.Exception.Message)")
        $failed++
    }
}

exit $failed
