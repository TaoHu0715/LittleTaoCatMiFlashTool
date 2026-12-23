param([Parameter(Mandatory=$true)][string]$Workspace, [switch]$UniversalInstaller, [switch]$HideEdlFlashing, [string]$DotNetPath)
$ErrorActionPreference = 'Stop'
$Workspace = (Resolve-Path -LiteralPath $Workspace).Path
$sourceRoot = Join-Path $Workspace ([string][char]0x6E90 + [char]0x7801)
. (Join-Path $PSScriptRoot 'scripts\Resolve-DotNetSdk.ps1')
$dotnet = Resolve-TaoCatDotNetSdk -RepositoryRoot $Workspace -DotNetPath $DotNetPath
$iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
if (-not (Test-Path -LiteralPath $iscc)) { throw ('Required build tool missing: ' + $iscc) }
$cert = Get-ChildItem Cert:\CurrentUser\My,Cert:\LocalMachine\My | Where-Object { $_.Thumbprint -eq '2CF5DF9D6700EC9E0676F82E25560F4157946FDF' -and $_.HasPrivateKey } | Select-Object -First 1
if (-not $cert) { throw 'Existing release signing certificate unavailable.' }
# Keep the certificate used for Authenticode and manifest signing in one place.
# The certificate-store view can expose an ephemeral CNG handle, so load the
# repository PFX for the manifest signature when it is available.
$signingPfx = Join-Path $Workspace 'signing\cert.pfx'
$manifestSigningCert = $cert
if (Test-Path -LiteralPath $signingPfx) {
    try {
        $manifestSigningCert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($signingPfx)
    } catch { $manifestSigningCert = $cert }
}
$projectPath = Join-Path $sourceRoot 'RomExtractor.csproj'
$projectArgument = Join-Path ([string][char]0x6E90 + [char]0x7801) 'RomExtractor.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw -Encoding UTF8
$iss = Get-Content -LiteralPath (Join-Path $sourceRoot 'setup.iss') -Raw -Encoding UTF8
$versionMatch = [regex]::Match($iss, '(?m)^AppVersion=([0-9A-Za-z.-]+)\r?$')
$version = $versionMatch.Groups[1].Value
if (-not $versionMatch.Success -or $version -ne $project.SelectSingleNode('/Project/PropertyGroup/InformationalVersion').InnerText) {
    throw 'AppVersion and InformationalVersion must match.'
}
$installerBase = 'LittleTaoCatMiFlashTool_Setup_v' + $version
if (-not $iss.Contains('OutputBaseFilename=' + $installerBase + '_x64_ARM64')) {
    throw 'Installer filename version does not match AppVersion.'
}
if ($HideEdlFlashing) {
    $iss = $iss.Replace('AppName=Little Tao Cat Mi Flash Tool', 'AppName=Little Tao Cat Mi Flash Tool (隐藏9008版)')
    $iss = [regex]::Replace($iss, '(?m)^AppId=.*$', 'AppId={{D4F08C4A-4E1B-42A2-8A45-3D5BB9D7E0A6}}')
    $iss = $iss.Replace('DefaultDirName={localappdata}\LittleTaoCatMiFlashTool', 'DefaultDirName={localappdata}\LittleTaoCatMiFlashTool_NoEDL')
    $iss = $iss.Replace('Name: "{autoprograms}\Little Tao Cat Mi Flash Tool";', 'Name: "{autoprograms}\Little Tao Cat Mi Flash Tool (隐藏9008版)";')
    $iss = $iss.Replace('Name: "{autodesktop}\Little Tao Cat Mi Flash Tool";', 'Name: "{autodesktop}\Little Tao Cat Mi Flash Tool (隐藏9008版)";')
    $iss = $iss.Replace('Description: "运行 LittleTaoCatMiFlashTool";', 'Description: "运行 LittleTaoCatMiFlashTool（隐藏9008版）";')
}

function Invoke-BuildDotNet([string[]]$Arguments) {
    Push-Location -LiteralPath $Workspace
    try {
        & $dotnet @Arguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw ('dotnet failed: ' + ($Arguments -join ' ')) }
    } finally {
        Pop-Location
    }
}

Invoke-BuildDotNet @('tool', 'restore')
$stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
$releasePrefix = if ($HideEdlFlashing) { 'release_winui3_noedl_' } else { 'release_winui3_' }
$releaseRoot = Join-Path $Workspace ($releasePrefix + $stamp)
if (Test-Path -LiteralPath $releaseRoot) { throw 'Release path already exists.' }
New-Item -ItemType Directory -Path $releaseRoot | Out-Null

function Get-PayloadManifest([string]$Directory) {
    $manifest = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Directory -File -Recurse) {
        $relative = $file.FullName.Substring($Directory.Length + 1)
        $manifest[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
    return $manifest
}

function Publish-Architecture([string]$Architecture, [string]$Platform, [string]$PayloadName) {
    $rid = 'win-' + $Architecture
    $publish = Join-Path $releaseRoot ('publish\' + $Architecture)
    $buildOutput = (Join-Path $releaseRoot ('build\' + $Architecture)) + '\'
    $releaseArgumentRoot = Split-Path -Leaf $releaseRoot
    $publishArgument = Join-Path $releaseArgumentRoot ('publish\' + $Architecture)
    $buildOutputArgument = (Join-Path $releaseArgumentRoot ('build\' + $Architecture)) + '\'
    $payload = Join-Path $releaseRoot $PayloadName
    $obfuscated = Join-Path $releaseRoot ('obfuscated\' + $Architecture)
    Write-Host ('Publishing ' + $rid)
    # Invoke-BuildDotNet 在工作区内执行；用相对项目路径，避免 Windows 原生参数解析
    # 把含空格的绝对工作区路径拆成多个项目参数。
    $publishArguments = @('publish', $projectArgument, '-c', 'Release', '-r', $rid, '--self-contained', 'true',
        ('-p:Platform=' + $Platform), ('-p:OutputPath=' + $buildOutputArgument))
    if ($HideEdlFlashing) { $publishArguments += '-p:HideEdlFlashing=true' }
    # 传成单个相对路径参数，避免工作区路径含空格时被 dotnet/MSBuild 拆开。
    $publishArguments += ('--output=' + $publishArgument)
    Invoke-BuildDotNet $publishArguments
    New-Item -ItemType Directory -Path $payload | Out-Null
    Copy-Item -Path (Join-Path $publish '*') -Destination $payload -Recurse -Force
    foreach ($file in Get-ChildItem -LiteralPath $payload -File -Recurse -Filter '*.pdb') { Remove-Item -LiteralPath $file.FullName -Force }
    [xml]$config = Get-Content -LiteralPath (Join-Path $sourceRoot 'obfuscar.xml') -Raw
    $config.Obfuscator.SelectSingleNode('Var[@name="InPath"]').SetAttribute('value', [string]$publish)
    $config.Obfuscator.SelectSingleNode('Var[@name="OutPath"]').SetAttribute('value', [string]$obfuscated)
    $config.Obfuscator.Module.SetAttribute('file', [string](Join-Path $publish 'RomExtractor.dll'))
    $configPath = Join-Path $releaseRoot ('obfuscar-' + $Architecture + '.xml')
    $config.Save($configPath)
    Invoke-BuildDotNet @('tool', 'run', 'obfuscar.console', '--', $configPath)
    $obfDll = Join-Path $obfuscated 'RomExtractor.dll'
    if (-not (Test-Path -LiteralPath $obfDll)) { throw ('Obfuscated DLL missing: ' + $rid) }
    Copy-Item -LiteralPath $obfDll -Destination (Join-Path $payload 'RomExtractor.dll') -Force
    $published = Get-PayloadManifest $publish
    $shipped = Get-PayloadManifest $payload
    $expected = @($published.Keys | Where-Object { [IO.Path]::GetExtension($_) -ne '.pdb' })
    if ($expected.Count -ne $shipped.Count) { throw ('Recursive copy count mismatch: ' + $rid) }
    foreach ($relative in $expected) {
        if (-not $shipped.ContainsKey($relative)) { throw ('Payload file missing: ' + $relative) }
        if ($relative -ne 'RomExtractor.dll' -and $published[$relative] -ne $shipped[$relative]) { throw ('Copy mismatch: ' + $relative) }
    }
    if (@($shipped.Keys | Where-Object { $_ -match '(?i)(\.pdb$|(^|\\)Mapping\.txt$)' }).Count -ne 0) { throw 'Debug symbols or obfuscation mapping remain in payload.' }
    $lines = @($shipped.Keys | Sort-Object | ForEach-Object { $shipped[$_] + '  ' + $PayloadName + '/' + $_.Replace('\','/') })
    [IO.File]::WriteAllLines((Join-Path $releaseRoot ($PayloadName + '-sha256.txt')), [string[]]$lines, [Text.UTF8Encoding]::new($false))
    return [pscustomobject]@{ Architecture = $Architecture; Directory = $payload; Manifest = $shipped }
}

# Separate WinUI builds and obfuscation outputs; never overlay ARM64 onto x64.
$x64 = Publish-Architecture 'x64' 'x64' 'app'
$arm64 = Publish-Architecture 'arm64' 'ARM64' 'app-arm64'
$installerPayload = Join-Path $releaseRoot 'installer-payload'
foreach ($name in @('common', 'x64', 'arm64')) { New-Item -ItemType Directory -Path (Join-Path $installerPayload $name) -Force | Out-Null }
function Copy-InstallerFile([string]$Source, [string]$Group, [string]$Relative) {
    $destination = Join-Path (Join-Path $installerPayload $Group) $Relative
    New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $Source $Relative) -Destination $destination
}
$commonCount = 0
foreach ($relative in $x64.Manifest.Keys) {
    if ($arm64.Manifest.ContainsKey($relative) -and $x64.Manifest[$relative] -eq $arm64.Manifest[$relative]) {
        Copy-InstallerFile $x64.Directory 'common' $relative
        $commonCount++
    } else {
        Copy-InstallerFile $x64.Directory 'x64' $relative
    }
}
foreach ($relative in $arm64.Manifest.Keys) {
    if (-not $x64.Manifest.ContainsKey($relative) -or $x64.Manifest[$relative] -ne $arm64.Manifest[$relative]) { Copy-InstallerFile $arm64.Directory 'arm64' $relative }
}

$iss = $iss.Replace('SetupIconFile=Assets\icon.ico', ('SetupIconFile=' + (Join-Path $sourceRoot 'Assets\icon.ico')))
$iss = $iss.Replace('OutputDir=..\' + [char]0x5B89 + [char]0x88C5 + [char]0x5305, ('OutputDir=' + $releaseRoot))
$iss = $iss.Replace('Source: "installer-payload\', ('Source: "' + $installerPayload + '\'))
$issPath = Join-Path $releaseRoot 'setup.iss'
[IO.File]::WriteAllText($issPath, $iss, [Text.UTF8Encoding]::new($true))

# Default to separate installers; retain universal packaging only as an explicit option.
if ($UniversalInstaller) {
    & (Join-Path $Workspace 'scripts\Test-ArchitecturePackage.ps1') -ReleaseDirectory $releaseRoot -ExpectedDotNetMajor 10
    & $iscc $issPath
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
    $installer = Join-Path $releaseRoot ($installerBase + '_x64_ARM64.exe')
    if (-not (Test-Path -LiteralPath $installer)) { throw 'Installer missing.' }
    $signed = Set-AuthenticodeSignature -LiteralPath $installer -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com' -ErrorAction SilentlyContinue
    if ($signed.Status -ne 'Valid') { $signed = Set-AuthenticodeSignature -LiteralPath $installer -Certificate $cert -HashAlgorithm SHA256 }
    if ($signed.Status -ne 'Valid') { throw ('Installer signature not valid: ' + $signed.Status + ' ' + $signed.StatusMessage) }
    $installers = @($installer)
} else {
    & (Join-Path $Workspace 'scripts\Package-ArchitectureInstallers.ps1') -ReleaseDirectory $releaseRoot -OutputDirectory $releaseRoot -ExpectedDotNetMajor 10
    $installers = @('x64', 'arm64') | ForEach-Object { Join-Path $releaseRoot ($installerBase + '_' + $_ + '.exe') }
}
$publicCert = Join-Path $Workspace 'signing\cert.cer'
$releaseCert = Join-Path $releaseRoot 'cert.cer'
if (Test-Path -LiteralPath $publicCert) {
    Copy-Item -LiteralPath $publicCert -Destination $releaseCert
} else {
    [IO.File]::WriteAllBytes($releaseCert, $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
}
$releaseCertInfo = [Security.Cryptography.X509Certificates.X509Certificate2]::new($releaseCert)
if ($releaseCertInfo.Thumbprint -ne $cert.Thumbprint) { throw 'Release verification certificate does not match the installer signer.' }
$verificationScript = Join-Path $releaseRoot 'Verify-Release.ps1'
Copy-Item -LiteralPath (Join-Path $Workspace 'scripts\Verify-Release.ps1') -Destination $verificationScript
$notice = Join-Path $Workspace 'INSTALL_RISK_NOTICE.md'
if (Test-Path -LiteralPath $notice) { Copy-Item -LiteralPath $notice -Destination $releaseRoot }
$architectureNotice = Join-Path $Workspace 'docs\WINDOWS-ARCHITECTURES.md'
Copy-Item -LiteralPath $architectureNotice -Destination $releaseRoot

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archives = @()
foreach ($info in @($x64, $arm64)) {
    $zip = Join-Path $releaseRoot ('LittleTaoCatMiFlashTool_Portable_v' + $version + '_' + $info.Architecture + '.zip')
    [IO.Compression.ZipFile]::CreateFromDirectory($info.Directory, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $archives += $zip
}
$hashTargets = @(@($installers) + @($archives) + @($releaseCert, $verificationScript))
$checksums = @($hashTargets | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash + '  ' + [IO.Path]::GetFileName($_) })
$manifestPath = Join-Path $releaseRoot 'SHA256SUMS.txt'
[IO.File]::WriteAllLines($manifestPath, [string[]]$checksums, [Text.UTF8Encoding]::new($false))
$rsaSigner = $null
try { $rsaSigner = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($manifestSigningCert) } catch { }
if (-not $rsaSigner) {
    # PowerShell's certificate provider can surface a CNG key as an ephemeral
    # handle. Fall back to the provider-backed RSA object rather than failing
    # after both installers have already been built and signed.
    try { $rsaSigner = $manifestSigningCert.PrivateKey -as [Security.Cryptography.RSA] } catch { }
}
if (-not $rsaSigner) { throw 'Release certificate has no RSA private key for signing the checksum manifest.' }
try {
    $manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
    $manifestSignature = $rsaSigner.SignData(
        $manifestBytes,
        [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
} finally {
    $rsaSigner.Dispose()
}
$signatureText = 'SignerThumbprint=' + $cert.Thumbprint + "`r`n" +
    'Signature=' + [Convert]::ToBase64String($manifestSignature) + "`r`n"
[IO.File]::WriteAllText((Join-Path $releaseRoot 'SHA256SUMS.txt.sig'), $signatureText, [Text.UTF8Encoding]::new($false))
& (Join-Path $Workspace 'scripts\Verify-Release.ps1') -ReleaseDirectory $releaseRoot
Write-Output ('RELEASE_ROOT=' + $releaseRoot)
if ($HideEdlFlashing) { Write-Output 'VARIANT=9008 flashing page hidden and navigation disabled' }
Write-Output ('X64_PAYLOAD_FILES=' + $x64.Manifest.Count)
Write-Output ('ARM64_PAYLOAD_FILES=' + $arm64.Manifest.Count)
Write-Output ('COMMON_FILES=' + $commonCount)
foreach ($installer in $installers) { Write-Output ('SIGNATURE=' + [IO.Path]::GetFileName($installer) + ':' + (Get-AuthenticodeSignature -LiteralPath $installer).Status) }
Get-Item -LiteralPath (@($installers) + $archives) | Select-Object FullName,Length | Format-List
