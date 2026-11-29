<#
.SYNOPSIS
    Launches a NightCodeForge Crucible benchmark run against one or more models.

.EXAMPLE
    .\benchmarks\run-benchmark.ps1

.EXAMPLE
    .\benchmarks\run-benchmark.ps1 -Models "Flint:latest" -Timeout 1200 -CleanContainers

.EXAMPLE
    .\benchmarks\run-benchmark.ps1 -Category implementation -NoBuild

.EXAMPLE
    .\benchmarks\run-benchmark.ps1 -Suite v1-full -Resume "$env:USERPROFILE\.nightcodeforge\benchmarks\results\v1-full-model-20261128-210000"
#>
[CmdletBinding()]
param(
    [string]$Models = "Flint:latest",
    [string]$Suite = "v1-smoke",
    [string]$Dataset = "",
    [string]$Manifest = "",
    [string]$Provider = "ollama-router",
    [string]$Endpoint = "http://localhost:11434",
    [int]$Timeout = 1800,
    [int]$Concurrency = 1,
    [string]$Category = "",
    [string]$OutDir = "",
    [string]$Resume = "",
    [switch]$NoVerify,
    [switch]$NoBuild,
    [switch]$CleanContainers
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\NightCodeForge.Benchmark.Cli"

$datasetExplicit = $PSBoundParameters.ContainsKey('Dataset') -and -not [string]::IsNullOrWhiteSpace($Dataset)
$suiteExplicit = $PSBoundParameters.ContainsKey('Suite') -and -not [string]::IsNullOrWhiteSpace($Suite)

if ([string]::IsNullOrWhiteSpace($Dataset)) {
    $Dataset = Join-Path $env:USERPROFILE ".nightcodeforge\benchmarks\datasets\$Suite.jsonl"
}

if (-not (Test-Path -LiteralPath $Dataset -PathType Leaf)) {
    Write-Error "Benchmark dataset not found: $Dataset"
    exit 1
}

if ([string]::IsNullOrWhiteSpace($Manifest)) {
    $manifestSuite = if ($datasetExplicit -and -not $suiteExplicit) {
        [System.IO.Path]::GetFileNameWithoutExtension($Dataset)
    }
    else {
        $Suite
    }
    if (-not [string]::IsNullOrWhiteSpace($manifestSuite)) {
        $repoManifest = Join-Path $repoRoot "benchmarks\datasets\$manifestSuite.manifest.json"
        if (Test-Path -LiteralPath $repoManifest -PathType Leaf) {
            $Manifest = $repoManifest
        }
    }
}
elseif (-not (Test-Path -LiteralPath $Manifest -PathType Leaf)) {
    Write-Error "Benchmark manifest not found: $Manifest"
    exit 1
}

if (-not [string]::IsNullOrWhiteSpace($Resume)) {
    $Resume = $Resume.Trim()
    if (-not (Test-Path -LiteralPath $Resume -PathType Container)) {
        Write-Error "Benchmark resume directory not found: $Resume"
        exit 1
    }
    $resolvedResume = (Resolve-Path -LiteralPath $Resume).Path
    if ($resolvedResume -ne [System.IO.Path]::GetPathRoot($resolvedResume)) {
        $resolvedResume = $resolvedResume.TrimEnd('\', '/')
    }
    $Resume = $resolvedResume
    $resumeResultsPath = Join-Path $Resume "results.json"
    if (-not (Test-Path -LiteralPath $resumeResultsPath -PathType Leaf)) {
        Write-Error "Benchmark resume directory does not contain results.json: $Resume"
        exit 1
    }
    if ([string]::IsNullOrWhiteSpace($OutDir)) {
        $OutDir = $Resume
    }
}

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $safeModel = ($Models -replace '[^A-Za-z0-9._-]+', '-').Trim('-')
    if ([string]::IsNullOrWhiteSpace($safeModel)) {
        $safeModel = "model"
    }
    $timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $OutDir = Join-Path $env:USERPROFILE ".nightcodeforge\benchmarks\results\$Suite-$safeModel-$timestamp"
}

if ($CleanContainers) {
    Write-Host "[ncf-bench] Cleaning stale ncf-bench Docker containers in WSL..."
    wsl -e sh -c 'docker ps -aq --filter "name=ncf-bench-" | xargs -r docker rm -f'
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to clean stale Docker containers in WSL (exit code $LASTEXITCODE)."
        exit $LASTEXITCODE
    }
}

$dotnetArgs = @("run")
if ($NoBuild) {
    $dotnetArgs += "--no-build"
}

$dotnetArgs += @(
    "--project", $projectPath,
    "-c", "Release",
    "--", "run",
    "--dataset", $Dataset,
    "--suite", $Suite,
    "--provider", $Provider,
    "--endpoint", $Endpoint,
    "--models", $Models,
    "--timeout", "$Timeout",
    "--concurrency", "$Concurrency",
    "--out", $OutDir
)

if (-not [string]::IsNullOrWhiteSpace($Manifest)) {
    $dotnetArgs += @("--manifest", $Manifest)
}

if (-not $NoVerify) {
    $dotnetArgs += "--verify"
}

if (-not [string]::IsNullOrWhiteSpace($Category)) {
    $dotnetArgs += @("--category", $Category)
}

if (-not [string]::IsNullOrWhiteSpace($Resume)) {
    $dotnetArgs += @("--resume", $Resume)
}

Write-Output "OUT_DIR=$OutDir"
& dotnet @dotnetArgs
exit $LASTEXITCODE
