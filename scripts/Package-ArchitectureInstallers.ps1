#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ReleaseDirectory,
    [string]$OutputDirectory,
    [int]$ExpectedDotNetMajor = 0
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ReleaseDirectory = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $ReleaseDirectory 'installers-split' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
if (-not (Test-Path -LiteralPath $iscc)) { throw 'Inno Setup compiler missing.' }
$cert = Get-ChildItem Cert:\CurrentUser\My,Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq '2CF5DF9D6700EC9E0676F82E25560F4157946FDF' -and $_.HasPrivateKey } | Select-Object -First 1
if (-not $cert) { throw 'Existing release signing certificate unavailable.' }

# Reuse only complete, unchanged release payloads; do not rebuild or re-obfuscate.
foreach ($folder in @('app', 'app-arm64')) {
    $directory = Join-Path $ReleaseDirectory $folder
    $manifest = Get-Content -LiteralPath (Join-Path $ReleaseDirectory ($folder + '-sha256.txt'))
    $files = @(Get-ChildItem -LiteralPath $directory -File -Recurse)
    if ($files.Count -ne $manifest.Count) { throw ('Payload file count differs from release manifest: ' + $folder) }
    $seen = @{}
    foreach ($line in $manifest) {
        if ($line -notmatch '^([A-Fa-f0-9]{64})  (.+)$') { throw 'Invalid release manifest.' }
        $hash = $Matches[1]
        $name = $Matches[2]
        if (-not $name.StartsWith($folder + '/')) { throw 'Unexpected manifest path prefix.' }
        $relative = $name.Substring($folder.Length + 1)
        $path = [IO.Path]::GetFullPath((Join-Path $directory $relative))
        if (-not $path.StartsWith($directory + '\', [StringComparison]::OrdinalIgnoreCase) -or $seen.ContainsKey($path)) { throw 'Unsafe or duplicate release manifest entry.' }
        $seen[$path] = $true
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hash) { throw ('Release payload was modified: ' + $name) }
    }
}
& (Join-Path $PSScriptRoot 'Test-ArchitecturePackage.ps1') -ReleaseDirectory $ReleaseDirectory -ExpectedDotNetMajor $ExpectedDotNetMajor

$template = Get-Content -LiteralPath (Join-Path $ReleaseDirectory 'setup.iss') -Raw -Encoding UTF8
$baseMatch = [regex]::Match($template, '(?m)^OutputBaseFilename=(.+)_x64_ARM64\r?$')
if (-not $baseMatch.Success) { throw 'Universal installer template name missing.' }
$baseName = $baseMatch.Groups[1].Value.Trim()
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
foreach ($architecture in @('x64', 'arm64')) {
    if (Test-Path -LiteralPath (Join-Path $OutputDirectory ($baseName + '_' + $architecture + '.exe'))) { throw ('Installer already exists: ' + $architecture) }
}

$report = [System.Collections.Generic.List[object]]::new()
foreach ($architecture in @('x64', 'arm64')) {
    $allowed = if ($architecture -eq 'x64') { 'x64os' } else { 'arm64' }
    $minimum = if ($architecture -eq 'x64') { '10.0.17763' } else { '10.0.22000' }
    $other = if ($architecture -eq 'x64') { 'arm64' } else { 'x64' }
    $stage = Join-Path $ReleaseDirectory 'installer-payload'
    $excludedSource = Join-Path (Join-Path $stage $other) '*'
    $iss = $template.Replace('OutputBaseFilename=' + $baseName + '_x64_ARM64', 'OutputBaseFilename=' + $baseName + '_' + $architecture)
    $iss = [regex]::Replace($iss, '(?m)^OutputDir=[^\r\n]+', ('OutputDir=' + $OutputDirectory))
    $iss = $iss.Replace('ArchitecturesAllowed=x64os arm64', 'ArchitecturesAllowed=' + $allowed)
    $iss = $iss.Replace('ArchitecturesInstallIn64BitMode=x64os arm64', 'ArchitecturesInstallIn64BitMode=' + $allowed)
    $iss = $iss.Replace('MinVersion=10.0.17763', 'MinVersion=' + $minimum)
    $iss = [regex]::Replace($iss, '(?m)^Source: "([^"]+)"; [^\r\n]+(?:\r?\n)?', [System.Text.RegularExpressions.MatchEvaluator]{
        param($match)
        if ($match.Groups[1].Value -eq $excludedSource) { return '' }
        return [regex]::Replace($match.Value, '; Check: (?:not )?IsArm64', '')
    })
    $sources = [regex]::Matches($iss, '(?m)^Source: "([^"]+)"; ([^\r\n]+)')
    if ($sources.Count -ne 2) { throw 'Split installer must have exactly common plus one architecture.' }
    foreach ($group in @('common', $architecture)) {
        $expected = Join-Path (Join-Path $stage $group) '*'
        $entry = @($sources | Where-Object { $_.Groups[1].Value -eq $expected })
        if ($entry.Count -ne 1 -or $entry[0].Groups[2].Value.Contains('Check:')) { throw ('Wrong split installer file selection: ' + $architecture) }
    }
    $issPath = Join-Path $OutputDirectory ('setup-' + $architecture + '.iss')
    [IO.File]::WriteAllText($issPath, $iss, [Text.UTF8Encoding]::new($true))
    $logPath = Join-Path $OutputDirectory ('iscc-' + $architecture + '.log')
    Write-Output ('Compiling installer: ' + $architecture)
    & $iscc $issPath *> $logPath
    if ($LASTEXITCODE -ne 0) { Get-Content -LiteralPath $logPath -Tail 20 | Out-Host; throw ('Installer compilation failed: ' + $architecture) }
    $installer = Join-Path $OutputDirectory ($baseName + '_' + $architecture + '.exe')
    if (-not (Test-Path -LiteralPath $installer)) { throw ('Installer missing: ' + $architecture) }
    $signed = Set-AuthenticodeSignature -LiteralPath $installer -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com' -ErrorAction SilentlyContinue
    if ($signed.Status -ne 'Valid') { $signed = Set-AuthenticodeSignature -LiteralPath $installer -Certificate $cert -HashAlgorithm SHA256 }
    $signature = Get-AuthenticodeSignature -LiteralPath $installer
    if ($signature.Status -ne 'Valid') { throw ('Installer signature invalid: ' + $architecture) }
    $report.Add([pscustomobject]@{
        Architecture = $architecture
        File = [IO.Path]::GetFileName($installer)
        Bytes = (Get-Item -LiteralPath $installer).Length
        AllowedArchitectures = $allowed
        MinimumWindowsVersion = $minimum
        SHA256 = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
        Signature = [string]$signature.Status
        PayloadSource = $ReleaseDirectory
    })
    Write-Output ('SIGNED_INSTALLER=' + $installer)
}
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'split-installers.json'), ($report | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
$checksums = @($report | ForEach-Object { $_.SHA256 + '  ' + $_.File })
[IO.File]::WriteAllLines((Join-Path $OutputDirectory 'SHA256SUMS.txt'), [string[]]$checksums, [Text.UTF8Encoding]::new($false))
Write-Output ('OUTPUT_DIRECTORY=' + $OutputDirectory)
$report | Format-Table Architecture,File,Bytes,Signature -AutoSize
