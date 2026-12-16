#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ReleaseDirectory,
    [int]$ExpectedDotNetMajor = 0
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ReleaseDirectory = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$report = [System.Collections.Generic.List[object]]::new()

function Get-PeMachine([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw ('Not a PE file: ' + $Path) }
        $stream.Position = 0x3C
        $offset = $reader.ReadInt32()
        if ($offset -lt 0x40 -or $offset -gt ($stream.Length - 6)) { throw ('Invalid PE offset: ' + $Path) }
        $stream.Position = $offset
        if ($reader.ReadUInt32() -ne 0x4550) { throw ('Invalid PE signature: ' + $Path) }
        return $reader.ReadUInt16()
    } finally { $reader.Dispose(); $stream.Dispose() }
}

function Assert-Pe([string]$Directory, [string]$Relative, [int]$Expected) {
    $actual = Get-PeMachine (Join-Path $Directory $Relative)
    if ($actual -ne $Expected) { throw ('Wrong machine type: ' + $Directory + '/' + $Relative + ' = ' + ('{0:X4}' -f $actual)) }
    $report.Add([pscustomobject]@{ File = $Directory + '/' + $Relative; Machine = ('{0:X4}' -f $actual) })
}

function Get-Hashes([string]$Directory) {
    $map = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Recurse) {
        $relative = $file.FullName.Substring($Directory.Length + 1)
        if ($file.Extension -eq '.pdb' -or $file.Name -eq 'Mapping.txt') { throw ('Private build artifact in payload: ' + $file.FullName) }
        $map[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    return $map
}

$issPath = Join-Path $ReleaseDirectory 'setup.iss'
$iss = Get-Content -LiteralPath $issPath -Raw -Encoding UTF8
foreach ($required in @('ArchitecturesAllowed=x64os arm64', 'ArchitecturesInstallIn64BitMode=x64os arm64', 'MinVersion=10.0.17763', 'if IsArm64 and (GetWindowsVersion < $0A0055F0) then')) {
    if (-not $iss.Contains($required)) { throw ('Installer architecture or OS guard missing: ' + $required) }
}
$sources = [regex]::Matches($iss, '(?m)^Source: "([^"]+)"; ([^\r\n]+)')
if ($sources.Count -ne 3) { throw 'Expected exactly three installer file groups.' }
$stageRoot = Join-Path $ReleaseDirectory 'installer-payload'
foreach ($group in @('common', 'x64', 'arm64')) {
    $expectedSource = Join-Path (Join-Path $stageRoot $group) '*'
    $entry = @($sources | Where-Object { $_.Groups[1].Value -eq $expectedSource })
    if ($entry.Count -ne 1) { throw ('Missing or ambiguous installer source: ' + $group) }
    $settings = $entry[0].Groups[2].Value
    if ($group -eq 'common' -and $settings.Contains('Check:')) { throw 'Common payload must be unconditional.' }
    if ($group -eq 'x64' -and $settings -notmatch 'Check: not IsArm64\s*$') { throw 'x64 selection is not exclusive.' }
    if ($group -eq 'arm64' -and $settings -notmatch 'Check: IsArm64\s*$') { throw 'ARM64 selection is not exclusive.' }
}

$common = Get-Hashes (Join-Path $stageRoot 'common')
$coreFiles = @('RomExtractor.exe', 'RomExtractor.dll', 'coreclr.dll', 'clrjit.dll', 'hostfxr.dll', 'hostpolicy.dll', 'Microsoft.ui.xaml.dll', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll')
foreach ($architecture in @('x64', 'arm64')) {
    $folder = if ($architecture -eq 'x64') { 'app' } else { 'app-arm64' }
    $directory = Join-Path $ReleaseDirectory $folder
    $machine = if ($architecture -eq 'x64') { 0x8664 } else { 0xAA64 }
    foreach ($file in $coreFiles) { Assert-Pe $directory $file $machine }
    if ($ExpectedDotNetMajor -gt 0) {
        $runtimeOptions = (Get-Content -LiteralPath (Join-Path $directory 'RomExtractor.runtimeconfig.json') -Raw | ConvertFrom-Json).runtimeOptions
        $runtime = @($runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App')
        if ($runtimeOptions.tfm -ne "net$ExpectedDotNetMajor.0" -or $runtime.Count -ne 1 -or
            ([version]$runtime[0].version).Major -ne $ExpectedDotNetMajor -or
            (Get-Item -LiteralPath (Join-Path $directory 'coreclr.dll')).VersionInfo.FileMajorPart -ne $ExpectedDotNetMajor) {
            throw ('Unexpected or missing self-contained .NET runtime: ' + $folder)
        }
        Write-Output ('PASS: ' + $architecture + ' contains .NET ' + $runtime[0].version)
    }
    Assert-Pe $directory ('runtimes\win-' + $architecture + '\native\WebView2Loader.dll') $machine
    Assert-Pe $directory 'tools\platform-tools\libusb-1.0.dll' 0x8664
    if ($architecture -eq 'arm64') {
        Assert-Pe $directory 'tools\native\arm64\libusb-1.0.dll' 0xAA64
        $provenance = Get-Content -LiteralPath (Join-Path $directory 'tools\native\arm64\source.json') -Raw | ConvertFrom-Json
        if ((Get-FileHash -LiteralPath (Join-Path $directory 'tools\native\arm64\libusb-1.0.dll')).Hash -ne $provenance.fileSha256) { throw 'ARM64 libusb does not match official binary provenance.' }
        if (Test-Path -LiteralPath (Join-Path $directory 'runtimes\win-x64\native\WebView2Loader.dll')) { throw 'ARM64 WebView2 contains the build host loader.' }
    } elseif (Test-Path -LiteralPath (Join-Path $directory 'tools\native\arm64\libusb-1.0.dll')) { throw 'ARM64 process library leaked into x64 payload.' }
    $expected = Get-Hashes $directory
    $selected = @{} + $common
    $specific = Get-Hashes (Join-Path $stageRoot $architecture)
    foreach ($relative in $specific.Keys) {
        if ($selected.ContainsKey($relative)) { throw ('Overlapping installer destination: ' + $relative) }
        $selected[$relative] = $specific[$relative]
    }
    if ($expected.Count -ne $selected.Count) { throw ('Installer selection count mismatch: ' + $architecture) }
    foreach ($relative in $expected.Keys) {
        if (-not $selected.ContainsKey($relative) -or $selected[$relative] -ne $expected[$relative]) { throw ('Installer selection hash mismatch: ' + $architecture + '/' + $relative) }
    }
    Write-Output ('PASS: ' + $architecture + ' PE machines and ' + $selected.Count + ' selected installer files match the full payload.')
}
[IO.File]::WriteAllText((Join-Path $ReleaseDirectory 'architecture-validation.json'), ($report | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
Write-Output 'ARCHITECTURE_VALIDATION=PASS'
