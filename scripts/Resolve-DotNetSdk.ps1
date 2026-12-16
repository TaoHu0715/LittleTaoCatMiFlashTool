#Requires -Version 5.1

function Test-TaoCatDotNetSdk {
    param([string]$Executable)

    if (-not (Test-Path -LiteralPath $Executable -PathType Leaf)) { return $false }
    try {
        $versions = @(& $Executable --list-sdks 2>$null)
        return $LASTEXITCODE -eq 0 -and @($versions -match '^\s*10\.0\.\d+\s+\[').Count -gt 0
    } catch {
        return $false
    }
}

function Resolve-TaoCatDotNetSdk {
    param(
        [Parameter(Mandatory=$true)][string]$RepositoryRoot,
        [string]$DotNetPath
    )

    if (-not [string]::IsNullOrWhiteSpace($DotNetPath)) {
        if (-not (Test-TaoCatDotNetSdk $DotNetPath)) {
            throw "DotNetPath does not point to a host with a stable .NET 10 SDK: $DotNetPath"
        }
        return (Resolve-Path -LiteralPath $DotNetPath).ProviderPath
    }

    $candidates = @((Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue | ForEach-Object Source))
    if ($env:DOTNET_ROOT) { $candidates += Join-Path $env:DOTNET_ROOT 'dotnet.exe' }
    $candidates += @(
        (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'),
        (Join-Path $env:USERPROFILE '.dotnet-sdk/dotnet.exe'),
        (Join-Path $RepositoryRoot 'build-validation/dotnet10-sdk/dotnet.exe')
    )
    foreach ($candidate in @($candidates | Select-Object -Unique)) {
        if (Test-TaoCatDotNetSdk $candidate) { return (Resolve-Path -LiteralPath $candidate).ProviderPath }
    }
    throw 'A stable .NET 10 SDK was not found. Install the .NET 10 SDK or provide -DotNetPath.'
}
