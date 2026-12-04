<#
.SYNOPSIS
    Revalidates NightCodeForge benchmark golden patches, CodeReview fixtures, and TaskReview fixtures.

.DESCRIPTION
    Thin PowerShell wrapper around `ncf-bench dataset validate --write-summary`. Builds
    NightCodeForge.Benchmark.Cli once (unless -NoBuild is specified), optionally cleans stale
    WSL Docker containers (-CleanContainers), and delegates validation and incremental
    summary.json / summary.md / validation.log persistence to the C# CLI.

.EXAMPLE
    .\benchmarks\validate-golden.ps1 -Concurrency 4 -CleanContainers

.EXAMPLE
    .\benchmarks\validate-golden.ps1 -Suite v1-smoke -Concurrency 4 -CleanContainers

.EXAMPLE
    .\benchmarks\validate-golden.ps1 -Language python,rust -CleanContainers

.EXAMPLE
    .\benchmarks\validate-golden.ps1 -Suite v1-full -NoVerify

.EXAMPLE
    .\benchmarks\validate-golden.ps1 -Resume "$env:USERPROFILE\.nightcodeforge\benchmarks\validations\v1-full-20261126-120000"
#>
[CmdletBinding()]
param(
    [string]$Suite = "v1-full",
    [string]$Dataset = "",
    [string]$Manifest = "",
    [string]$Category = "",
    [string]$Language = "",
    [string]$Filter = "",
    [int]$Limit = 0,
    [int]$Concurrency = 1,
    [string]$WorkspacesDir = "",
    [switch]$NoWslWorkspaces,
    [Alias("Out")]
    [string]$OutDir = "",
    [string]$Resume = "",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$NoVerify,
    [switch]$NoBuild,
    [switch]$CleanContainers,
    [switch]$StopOnFailure
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($PSBoundParameters.ContainsKey('Limit') -and $Limit -le 0) {
    Write-Error "-Limit must be a positive integer ($Limit)."
    exit 1
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\NightCodeForge.Benchmark.Cli"
$manifestDir = Join-Path $repoRoot "benchmarks\datasets"

if (-not $NoBuild) {
    Write-Host "[ncf-validate] Building NightCodeForge.Benchmark.Cli ($Configuration)..."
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

if ($CleanContainers) {
    Write-Host "[ncf-validate] Cleaning stale ncf-bench Docker containers in WSL..."
    wsl -e sh -c 'docker ps -aq --filter "name=ncf-bench-" | xargs -r docker rm -f'
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to clean stale Docker containers in WSL (exit code $LASTEXITCODE)."
        exit $LASTEXITCODE
    }
}

$suiteExplicit = $PSBoundParameters.ContainsKey('Suite')
$datasetExplicit = $PSBoundParameters.ContainsKey('Dataset')
$resumeExplicit = $PSBoundParameters.ContainsKey('Resume')

$cliArgs = New-Object System.Collections.Generic.List[string]
$cliArgs.Add("dataset")
$cliArgs.Add("validate")
$cliArgs.Add("--write-summary")
$cliArgs.Add("--manifest-dir")
$cliArgs.Add($manifestDir)
$cliArgs.Add("--configuration")
$cliArgs.Add($Configuration)
$cliArgs.Add("--rerun-prefix")
$cliArgs.Add(".\benchmarks\validate-golden.ps1")
$cliArgs.Add("--concurrency")
$cliArgs.Add($Concurrency.ToString())

if ($suiteExplicit -or (-not $datasetExplicit -and -not $resumeExplicit)) {
    $cliArgs.Add("--suite")
    $cliArgs.Add($Suite.Trim())
}

if ($datasetExplicit) {
    $cliArgs.Add("--dataset")
    $cliArgs.Add($Dataset.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Manifest)) {
    $cliArgs.Add("--manifest")
    $cliArgs.Add($Manifest.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Category)) {
    $cliArgs.Add("--category")
    $cliArgs.Add($Category.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Language)) {
    $cliArgs.Add("--language")
    $cliArgs.Add($Language.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $cliArgs.Add("--filter")
    $cliArgs.Add($Filter.Trim())
}

if ($PSBoundParameters.ContainsKey('Limit')) {
    $cliArgs.Add("--limit")
    $cliArgs.Add($Limit.ToString())
}

if (-not [string]::IsNullOrWhiteSpace($WorkspacesDir)) {
    $cliArgs.Add("--workspaces-dir")
    $cliArgs.Add($WorkspacesDir.Trim())
}

if ($NoWslWorkspaces.IsPresent) {
    $cliArgs.Add("--no-wsl-workspaces")
}

if (-not [string]::IsNullOrWhiteSpace($OutDir)) {
    $cliArgs.Add("--out-dir")
    $cliArgs.Add($OutDir.Trim())
}

if ($resumeExplicit) {
    $cliArgs.Add("--resume")
    $cliArgs.Add($Resume.Trim())
}

if ($NoVerify.IsPresent) {
    $cliArgs.Add("--no-verify")
}

if ($StopOnFailure.IsPresent) {
    $cliArgs.Add("--stop-on-failure")
}

& dotnet $cliDllPath @cliArgs
exit $LASTEXITCODE
