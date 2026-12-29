#Requires -Version 5.1

<#
.SYNOPSIS
Runs the explicit allowlist of device-free regression suites.
.DESCRIPTION
Tests use synthetic data, stubs, or child copies of themselves. They do not run
ADB, fastboot, real flashing scripts, or real serial-port operations. Package restore
may need network access on the first run; use -NoRestore after restoring once.
.EXAMPLE
.\scripts\Test-Offline.ps1
.EXAMPLE
.\scripts\Test-Offline.ps1 -Suite flash-variants,edl-gpt -NoRestore
.EXAMPLE
.\scripts\Test-Offline.ps1 -PublishedAppDirectory .\publish -NoRestore
#>
[CmdletBinding()]
param(
    [string[]]$Suite = @(),
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$DotNetPath,
    [switch]$NoRestore,
    [ValidateRange(1, 3600)]
    [int]$TimeoutSeconds = 180,
    [string]$LogDirectory,
    [string]$RomDirectory,
    [string]$PublishedAppDirectory,
    [switch]$IncludeDownloadBenchmark
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Resolve-DotNetSdk.ps1')

function Resolve-ExistingDirectory {
    param([string]$Path, [string]$ParameterName)

    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "$ParameterName directory does not exist: $Path"
    }
    return (Resolve-Path -LiteralPath $Path).ProviderPath
}

function ConvertTo-NativeArgument {
    param([AllowEmptyString()][string]$Value)

    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') { return $Value }
    $builder = New-Object System.Text.StringBuilder
    [void]$builder.Append([char]34)
    $slashes = 0
    foreach ($character in $Value.ToCharArray()) {
        if ($character -eq [char]92) { $slashes++; continue }
        if ($character -eq [char]34) {
            [void]$builder.Append([char]92, ($slashes * 2 + 1))
        } else {
            [void]$builder.Append([char]92, $slashes)
        }
        [void]$builder.Append($character)
        $slashes = 0
    }
    [void]$builder.Append([char]92, ($slashes * 2))
    [void]$builder.Append([char]34)
    return $builder.ToString()
}

function Stop-TestProcess {
    param([System.Diagnostics.Process]$Process)

    if ($Process.HasExited) { return }
    try {
        $Process.Kill($true)
    } catch {
        # Windows PowerShell 5.1 does not expose Kill(entireProcessTree).
        $taskkill = Join-Path $env:SystemRoot 'System32/taskkill.exe'
        if (Test-Path -LiteralPath $taskkill -PathType Leaf) {
            & $taskkill /PID $Process.Id /T /F 2>&1 | Out-Null
        } else {
            $Process.Kill()
        }
    }
    if (-not $Process.WaitForExit(10000)) {
        throw "Could not stop test process $($Process.Id)."
    }
}

function Invoke-TestSuite {
    param([string]$Name, [string]$Project, [string[]]$TestArguments)

    $arguments = @('run', '--project', $Project, '--configuration', $Configuration, '--no-launch-profile')
    if ($NoRestore) { $arguments += '--no-restore' }
    $arguments += '--'
    $arguments += $TestArguments
    $argumentText = ($arguments | ForEach-Object { ConvertTo-NativeArgument $_ }) -join ' '
    $logPath = Join-Path $LogDirectory "$Name.log"
    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    $process = New-Object System.Diagnostics.Process
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $dotnet
    $startInfo.Arguments = $argumentText
    $startInfo.WorkingDirectory = $repositoryRoot
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $startInfo.StandardErrorEncoding = New-Object System.Text.UTF8Encoding($false)
    $process.StartInfo = $startInfo
    $status = 'FAIL'
    $exitCode = $null
    $stdout = ''
    $stderr = ''
    $failure = ''
    $started = $false
    try {
        $started = $process.Start()
        if (-not $started) { throw 'The test process did not start.' }
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        $errorTask = $process.StandardError.ReadToEndAsync()
        if ($process.WaitForExit($TimeoutSeconds * 1000)) {
            $exitCode = $process.ExitCode
            if ($exitCode -eq 0) { $status = 'PASS' }
        } else {
            $status = 'TIMEOUT'
            Stop-TestProcess $process
        }
        $drainTasks = [System.Threading.Tasks.Task[]]@($outputTask, $errorTask)
        if (-not [System.Threading.Tasks.Task]::WaitAll($drainTasks, 10000)) {
            throw 'The test exited but its redirected output did not close within 10 seconds.'
        }
        $stdout = $outputTask.GetAwaiter().GetResult()
        $stderr = $errorTask.GetAwaiter().GetResult()
    } catch {
        if ($status -ne 'TIMEOUT') { $status = 'FAIL' }
        $failure = $_.Exception.Message
    } finally {
        if ($started -and -not $process.HasExited) {
            try { Stop-TestProcess $process } catch {
                if ($status -ne 'TIMEOUT') { $status = 'FAIL' }
                $failure += " Cleanup: $($_.Exception.Message)"
            }
        }
        $timer.Stop()
        $process.Dispose()
    }
    $logText = @(
        "Suite: $Name",
        "Command: $dotnet $argumentText",
        "Status: $status; exit code: $exitCode; seconds: $([Math]::Round($timer.Elapsed.TotalSeconds, 2))",
        "Error: $failure",
        '',
        '--- stdout ---',
        $stdout,
        '--- stderr ---',
        $stderr
    ) -join [Environment]::NewLine
    [System.IO.File]::WriteAllText($logPath, $logText, (New-Object System.Text.UTF8Encoding($false)))
    return [pscustomobject]@{
        Suite = $Name
        Status = $status
        ExitCode = $exitCode
        Seconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
        Log = $logPath
        Error = $failure
    }
}

$defaultSuites = @(
    'adb-readback', 'android-toolchain', 'apps-uninstall', 'archive-extractor', 'archive-formats', 'boot-image',
    'device-detection', 'device-monitor', 'download-manager-completion',
    'download-rate-meter', 'download-recovery', 'download-task-completion', 'edl-gpt', 'edl-power',
    'edl-probe', 'edl-process', 'edl-progress', 'edl-readback-xml',
    'fastboot-progress', 'flash-script-analysis', 'flash-variants', 'partition-erase', 'process-runner',
    'xiaomi-gpt-restore',
    'native-architecture', 'root-image-selection', 'scrcpy-retry', 'startup-no-auth', 'temporary-su', 'ui-lifecycle', 'webui-bridge'
)
$allowedSuites = $defaultSuites + 'wkrtest'
if ($Suite.Count -gt 0) {
    $invalid = @($Suite | Where-Object { $_ -notin $allowedSuites })
    if ($invalid.Count -gt 0) { throw "Unknown suite(s): $($invalid -join ', '). Allowed: $($allowedSuites -join ', ')." }
    if ('wkrtest' -in $Suite -and -not $IncludeDownloadBenchmark) {
        throw 'wkrtest requires -IncludeDownloadBenchmark because it starts a local-loopback benchmark.'
    }
    $selectedSuites = @($Suite | Select-Object -Unique)
} else {
    $selectedSuites = $defaultSuites
}
if ($IncludeDownloadBenchmark -and 'wkrtest' -notin $selectedSuites) { $selectedSuites += 'wkrtest' }

$RomDirectory = Resolve-ExistingDirectory $RomDirectory 'RomDirectory'
$PublishedAppDirectory = Resolve-ExistingDirectory $PublishedAppDirectory 'PublishedAppDirectory'
if ($PublishedAppDirectory -and -not (Test-Path -LiteralPath (Join-Path $PublishedAppDirectory 'RomExtractor.dll') -PathType Leaf)) {
    throw 'PublishedAppDirectory must contain RomExtractor.dll.'
}
$dotnet = Resolve-TaoCatDotNetSdk -RepositoryRoot $repositoryRoot -DotNetPath $DotNetPath
if ([string]::IsNullOrWhiteSpace($LogDirectory)) {
    $runId = (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + "-$PID"
    $LogDirectory = Join-Path $repositoryRoot "artifacts/test-results/$runId"
}
$LogDirectory = [System.IO.Path]::GetFullPath($LogDirectory)
[void](New-Item -ItemType Directory -Path $LogDirectory -Force)

Write-Host "SDK: $dotnet"
Write-Host "Logs: $LogDirectory"
Write-Host 'Runtime tests are device-free. Initial NuGet restore may require network access.'
$results = @()
foreach ($name in $selectedSuites) {
    $project = Join-Path $repositoryRoot "tests/$name/$name.csproj"
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
        $status = 'FAIL'
        $results += [pscustomobject]@{ Suite = $name; Status = $status; ExitCode = $null; Seconds = 0; Log = ''; Error = 'Project not found.' }
        Write-Host "[$status] $name (project not found)"
        continue
    }
    $testArguments = @()
    if ($name -eq 'flash-script-analysis' -and $RomDirectory) { $testArguments += $RomDirectory }
    if ($name -eq 'flash-variants') {
        if ($RomDirectory) {
            $testArguments += $RomDirectory
            if ($PublishedAppDirectory) { $testArguments += $PublishedAppDirectory }
        } elseif ($PublishedAppDirectory) {
            $testArguments += @('--published', $PublishedAppDirectory)
        }
    }
    if ($name -in @('archive-extractor', 'archive-formats') -and $PublishedAppDirectory) {
        $testArguments += @('--published', $PublishedAppDirectory)
    }
    Write-Host "[RUN] $name"
    $result = Invoke-TestSuite $name $project $testArguments
    $results += $result
    Write-Host "[$($result.Status)] $name ($($result.Seconds)s)"
    if ($result.Status -ne 'PASS') { Write-Host "  $($result.Log) $($result.Error)" }
}

$summaryPath = Join-Path $LogDirectory 'summary.csv'
$results | Export-Csv -LiteralPath $summaryPath -NoTypeInformation -Encoding UTF8
Write-Host ''
$results | Format-Table Suite, Status, ExitCode, Seconds -AutoSize | Out-Host
Write-Host "Summary: $summaryPath"
$failed = @($results | Where-Object { $_.Status -in @('FAIL', 'TIMEOUT') })
if ($failed.Count -gt 0) { exit 1 }
exit 0
