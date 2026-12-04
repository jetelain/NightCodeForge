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

.EXAMPLE
    $env:OPENROUTER_API_KEY = "sk-or-v1-..."
    .\benchmarks\run-benchmark.ps1 -Provider openrouter -Models "particle-ai/particle-1:free" -Limit 1 -CleanContainers

.EXAMPLE
    $env:OPENROUTER_API_KEY = "sk-or-v1-..."
    .\benchmarks\run-benchmark.ps1 -Provider openrouter -Config .\benchmarks\candidates\openrouter-free.candidates.json -Concurrency 1 -CleanContainers
#>
[CmdletBinding()]
param(
    [string]$Models = "Flint:latest",
    [string]$Config = "",
    [string]$Suite = "v1-smoke",
    [string]$Dataset = "",
    [string]$Manifest = "",
    [string]$Provider = "ollama-router",
    [string]$Endpoint = "",
    [int]$Timeout = 1800,
    [int]$Concurrency = 1,
    [string]$Category = "",
    [string]$Filter = "",
    [int]$Limit = 0,
    [string]$JudgeModel = "",
    [string]$JudgeProvider = "",
    [string]$JudgeEndpoint = "",
    [string]$WorkspacesDir = "",
    [Alias("Out")]
    [string]$OutDir = "",
    [string]$Resume = "",
    [ValidateSet("Release", "Debug")]
    [string]$Configuration = "Release",
    [switch]$NoVerify,
    [switch]$NoSkills,
    [switch]$Hints,
    [switch]$NoWslWorkspaces,
    [switch]$NoBuild,
    [switch]$CleanContainers
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\NightCodeForge.Benchmark.Cli"
$manifestDir = Join-Path $repoRoot "benchmarks\datasets"
$resultsRoot = Join-Path $env:USERPROFILE ".nightcodeforge\benchmarks\results"

if (-not $NoBuild) {
    Write-Host "[ncf-bench] Building NightCodeForge.Benchmark.Cli ($Configuration)..."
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
    Write-Host "[ncf-bench] Cleaning stale ncf-bench Docker containers in WSL..."
    wsl -e sh -c 'docker ps -aq --filter "name=ncf-bench-" | xargs -r docker rm -f'
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to clean stale Docker containers in WSL (exit code $LASTEXITCODE)."
        exit $LASTEXITCODE
    }
}

$modelsExplicit = $PSBoundParameters.ContainsKey('Models')
$configExplicit = -not [string]::IsNullOrWhiteSpace($Config)
$suiteExplicit = $PSBoundParameters.ContainsKey('Suite')
$datasetExplicit = $PSBoundParameters.ContainsKey('Dataset')

$cliArgs = New-Object System.Collections.Generic.List[string]
$cliArgs.Add("run")
$cliArgs.Add("--manifest-dir")
$cliArgs.Add($manifestDir)
$cliArgs.Add("--results-root")
$cliArgs.Add($resultsRoot)
$cliArgs.Add("--provider")
$cliArgs.Add($Provider.Trim())
$cliArgs.Add("--timeout")
$cliArgs.Add($Timeout.ToString())
$cliArgs.Add("--concurrency")
$cliArgs.Add($Concurrency.ToString())

if ($suiteExplicit -or -not $datasetExplicit) {
    $cliArgs.Add("--suite")
    $cliArgs.Add($Suite.Trim())
}

if ($datasetExplicit) {
    $cliArgs.Add("--dataset")
    $cliArgs.Add($Dataset.Trim())
}

if ($configExplicit) {
    $cliArgs.Add("--config")
    $cliArgs.Add($Config.Trim())
}

if ($modelsExplicit -or -not $configExplicit) {
    $cliArgs.Add("--models")
    $cliArgs.Add($Models)
}

if (-not [string]::IsNullOrWhiteSpace($Endpoint)) {
    $cliArgs.Add("--endpoint")
    $cliArgs.Add($Endpoint.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Manifest)) {
    $cliArgs.Add("--manifest")
    $cliArgs.Add($Manifest.Trim())
}

$cliArgs.Add($(if ($NoVerify.IsPresent) { "--no-verify" } else { "--verify" }))

if ($NoSkills.IsPresent) {
    $cliArgs.Add("--no-skills")
}

if ($Hints.IsPresent) {
    $cliArgs.Add("--hints")
}

if (-not [string]::IsNullOrWhiteSpace($Category)) {
    $cliArgs.Add("--category")
    $cliArgs.Add($Category.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $cliArgs.Add("--filter")
    $cliArgs.Add($Filter.Trim())
}

if ($PSBoundParameters.ContainsKey('Limit')) {
    $cliArgs.Add("--limit")
    $cliArgs.Add($Limit.ToString())
}

if (-not [string]::IsNullOrWhiteSpace($JudgeModel)) {
    $cliArgs.Add("--judge-model")
    $cliArgs.Add($JudgeModel.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($JudgeProvider)) {
    $cliArgs.Add("--judge-provider")
    $cliArgs.Add($JudgeProvider.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($JudgeEndpoint)) {
    $cliArgs.Add("--judge-endpoint")
    $cliArgs.Add($JudgeEndpoint.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($WorkspacesDir)) {
    $cliArgs.Add("--workspaces-dir")
    $cliArgs.Add($WorkspacesDir.Trim())
}

if ($NoWslWorkspaces.IsPresent) {
    $cliArgs.Add("--no-wsl-workspaces")
}

if (-not [string]::IsNullOrWhiteSpace($OutDir)) {
    $cliArgs.Add("--out")
    $cliArgs.Add($OutDir.Trim())
}

if (-not [string]::IsNullOrWhiteSpace($Resume)) {
    $cliArgs.Add("--resume")
    $cliArgs.Add($Resume.Trim())
}

& dotnet $cliDllPath @cliArgs
exit $LASTEXITCODE
