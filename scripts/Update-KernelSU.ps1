$ErrorActionPreference = 'Stop'
$headers = @{ 'User-Agent' = 'LittleTaoCatMiFlashTool'; 'Accept' = 'application/vnd.github+json' }
$release = Invoke-RestMethod -Headers $headers -Uri 'https://api.github.com/repos/tiann/KernelSU/releases/tags/v3.3.2'
$dest = Join-Path (Split-Path -Parent $PSScriptRoot) ([string][char]0x6E90 + [char]0x7801 + '\tools\ksu')
$work = Join-Path ([IO.Path]::GetTempPath()) ('ksu-v332-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $assets = @($release.assets | Where-Object { $_.name -match '^lkm-aarch64-.*_kernelsu\.ko$' })
    $assets += @($release.assets | Where-Object { $_.name -in @('ksud-x86_64-pc-windows-gnu.exe', 'ksuinit-aarch64') })
    if ($assets.Count -ne 10) { throw "官方 KernelSU v3.3.2 资产数量异常：$($assets.Count)" }
    foreach ($asset in $assets) {
        if ([string]$asset.digest -notmatch '^sha256:[0-9a-fA-F]{64}$') { throw "缺少官方 SHA-256：$($asset.name)" }
        $expectedHash = ([string]$asset.digest).Substring(7).ToLowerInvariant()
        $file = Join-Path $work $asset.name
        $url = [string]$asset.browser_download_url
        $downloaded = $false
        foreach ($candidate in @('https://gh-proxy.com/' + $url, $url, 'https://ghproxy.net/' + $url)) {
            for ($attempt = 1; $attempt -le 3 -and -not $downloaded; $attempt++) {
                try {
                    Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
                    Invoke-WebRequest -Uri $candidate -OutFile $file -TimeoutSec 40
                    $actualSize = (Get-Item -LiteralPath $file).Length
                    $actualHash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
                    if ($actualSize -eq [int64]$asset.size -and $actualHash -eq $expectedHash) { $downloaded = $true }
                    else { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }
                } catch { Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue }
                if (-not $downloaded) { Start-Sleep -Milliseconds 500 }
            }
            if ($downloaded) { break }
        }
        if (-not $downloaded) { throw "下载失败：$($asset.name)" }
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHash) { throw "SHA-256 不匹配：$($asset.name)" }
        if ($asset.name -match '^lkm-aarch64-') {
            $bytes = [IO.File]::ReadAllBytes($file)
            $text = [Text.Encoding]::ASCII.GetString($bytes)
            $vm = [regex]::Match($text, 'vermagic=[\x20-\x7E]{1,160}').Value
            if ($bytes.Length -lt 20 -or $bytes[0] -ne 0x7f -or $bytes[1] -ne 0x45 -or $bytes[2] -ne 0x4c -or $bytes[3] -ne 0x46 -or (($bytes[18] -bor ($bytes[19] -shl 8)) -ne 0xB7) -or $vm -notmatch 'aarch64') { throw "LKM 校验失败：$($asset.name) $vm" }
            $outName = $asset.name -replace '^lkm-aarch64-', ''
        } elseif ($asset.name -eq 'ksud-x86_64-pc-windows-gnu.exe') { $outName = 'ksud.exe' } else { $outName = 'ksuinit' }
        Copy-Item -LiteralPath $file -Destination (Join-Path $dest $outName) -Force
    }
    $json = Join-Path $dest '..\versions.json'
    $content = [IO.File]::ReadAllText($json)
    $content = $content.Replace('"builtinVersion": "3.3.1"', '"builtinVersion": "3.3.2"')
    [IO.File]::WriteAllText($json, $content, [Text.UTF8Encoding]::new($false))
    Get-ChildItem -LiteralPath $dest -Filter '*.ko' | Sort-Object Name | Select-Object Name, Length
} finally { if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force } }
