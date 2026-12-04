<#
.SYNOPSIS
    Downloads (and caches) upstream HuggingFace benchmark datasets and materializes NightCodeForge JSONL suites.

.DESCRIPTION
    Thin PowerShell wrapper around `ncf-bench dataset build`. Builds NightCodeForge.Benchmark.Cli
    (unless -NoBuild is specified) and delegates downloading, CSV/Parquet conversion, importing,
    and merging to the C# CLI.

.EXAMPLE
    .\benchmarks\build-datasets.ps1

.EXAMPLE
    .\benchmarks\build-datasets.ps1 -Suite v1-smoke

.EXAMPLE
    .\benchmarks\build-datasets.ps1 -Suite v1-full -RefreshRaw

.EXAMPLE
    .\benchmarks\build-datasets.ps1 -Suite v1-smoke -NoDownload -NoBuild
#>
[CmdletBinding()]
param(
    [ValidateSet("v1-smoke", "v1-full", "all")]
    [string]$Suite = "all",
    [string]$RawDir = "",
    [Alias("Out")]
    [string]$OutDir = "",
    [switch]$RefreshRaw,
    [switch]$NoDownload,
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($RefreshRaw.IsPresent -and $NoDownload.IsPresent) {
    Write-Error "-RefreshRaw and -NoDownload are mutually exclusive."
    exit 1
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\NightCodeForge.Benchmark.Cli"
$manifestDir = Join-Path $repoRoot "benchmarks\datasets"

if (-not $NoBuild) {
    Write-Host "[ncf-datasets] Building NightCodeForge.Benchmark.Cli ($Configuration)..."
    & dotnet build $projectPath -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Build failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}

$cliDllPath = Join-Path $projectPath "bin\$Configuration\net10.0\NightCodeForge.Benchmark.Cli.dll"
if (-not (Test-Path -LiteralPath $cliDllPath -PathType Leaf)) {
    $configBinRoot = Join-Path $projectPath "bin\$Configuration"
    if (Test-Path -LiteralPath $configBinRoot -PathType Container) {
        $foundDll = Get-ChildItem -Path $configBinRoot -Filter "NightCodeForge.Benchmark.Cli.dll" -Recurse -File | Select-Object -First 1
        if ($null -ne $foundDll) {
            $cliDllPath = $foundDll.FullName
        }
    }
}

if (-not (Test-Path -LiteralPath $cliDllPath -PathType Leaf)) {
    Write-Error "Compiled NightCodeForge.Benchmark.Cli.dll not found under '$projectPath\bin\$Configuration'. Run without -NoBuild first."
    exit 1
}

$cliArgs = New-Object System.Collections.Generic.List[string]
$cliArgs.Add("dataset")
$cliArgs.Add("build")
$cliArgs.Add("--suite")
$cliArgs.Add($Suite)
$cliArgs.Add("--manifest-dir")
$cliArgs.Add($manifestDir)

if (-not [string]::IsNullOrWhiteSpace($RawDir)) {
    $cliArgs.Add("--raw-dir")
    $cliArgs.Add($RawDir.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($OutDir)) {
    $cliArgs.Add("--out-dir")
    $cliArgs.Add($OutDir.Trim())
}

if ($RefreshRaw.IsPresent) {
    $cliArgs.Add("--refresh-raw")
}

if ($NoDownload.IsPresent) {
    $cliArgs.Add("--no-download")
}

& dotnet $cliDllPath @cliArgs
exit $LASTEXITCODE
