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

function Test-IsOpenRouterEndpoint {
    param([string]$Url)

    if ([string]::IsNullOrWhiteSpace($Url)) {
        return $false
    }

    $parsedUri = $null
    if (-not [System.Uri]::TryCreate($Url.Trim(), [System.UriKind]::Absolute, [ref]$parsedUri)) {
        return $false
    }

    if (-not ($parsedUri.Scheme.Equals([System.Uri]::UriSchemeHttp, [System.StringComparison]::OrdinalIgnoreCase) -or
              $parsedUri.Scheme.Equals([System.Uri]::UriSchemeHttps, [System.StringComparison]::OrdinalIgnoreCase))) {
        return $false
    }

    $uriHost = $parsedUri.Host
    return $uriHost.Equals("openrouter.ai", [System.StringComparison]::OrdinalIgnoreCase) -or
           $uriHost.EndsWith(".openrouter.ai", [System.StringComparison]::OrdinalIgnoreCase)
}

function Format-SafeSlug {
    param(
        [string]$RawText,
        [int]$MaxLength = 48
    )

    $slug = ($RawText -replace '[^A-Za-z0-9._-]+', '-').Trim('-', '.')
    if ([string]::IsNullOrWhiteSpace($slug) -or $slug -match '^\.+$') {
        return "model"
    }

    if ($slug.Length -gt $MaxLength) {
        $slug = $slug.Substring(0, $MaxLength).TrimEnd('-', '.')
    }

    if ([string]::IsNullOrWhiteSpace($slug) -or $slug -match '^\.+$') {
        return "model"
    }

    return $slug
}

function Resolve-NormalizedProviderType {
    param([string]$ProviderName)

    if ([string]::IsNullOrWhiteSpace($ProviderName)) {
        return ""
    }

    switch ($ProviderName.Trim().ToLowerInvariant()) {
        "ollama" { return "ollama" }
        "ollama-router" { return "ollama-router" }
        "ollamarouter" { return "ollama-router" }
        "openai" { return "openai-compatible" }
        "openai-compatible" { return "openai-compatible" }
        "openaicompatible" { return "openai-compatible" }
        "openrouter" { return "openai-compatible" }
        default { return "" }
    }
}

function Resolve-ProviderDefaultEndpoint {
    param([string]$ProviderName)

    if ([string]::IsNullOrWhiteSpace($ProviderName)) {
        return ""
    }

    if ($ProviderName.Trim().Equals("openrouter", [System.StringComparison]::OrdinalIgnoreCase)) {
        return "https://openrouter.ai/api/v1"
    }

    return ""
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "src\NightCodeForge.Benchmark.Cli"

$modelsExplicit = $PSBoundParameters.ContainsKey('Models') -and -not [string]::IsNullOrWhiteSpace($Models)
$configExplicit = -not [string]::IsNullOrWhiteSpace($Config)

if ($modelsExplicit -and $configExplicit) {
    Write-Error "Options -Models and -Config are mutually exclusive; specify only one."
    exit 1
}

$modelList = @()
if ($configExplicit) {
    $Config = $Config.Trim()
    if (-not (Test-Path -LiteralPath $Config -PathType Leaf)) {
        Write-Error "Benchmark candidate config file not found: $Config"
        exit 1
    }
}
else {
    $modelList = @($Models -split ',' | ForEach-Object { $_.Trim() } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($modelList.Count -eq 0) {
        Write-Error "Option -Models must contain at least one model name when -Config is not specified."
        exit 1
    }
}

if ($PSBoundParameters.ContainsKey('Limit') -and $Limit -le 0) {
    Write-Error "-Limit must be a positive integer ($Limit)."
    exit 1
}

if ((-not [string]::IsNullOrWhiteSpace($JudgeProvider) -or -not [string]::IsNullOrWhiteSpace($JudgeEndpoint)) -and
    [string]::IsNullOrWhiteSpace($JudgeModel)) {
    Write-Error "-JudgeProvider and -JudgeEndpoint require -JudgeModel."
    exit 1
}

$mainProviderType = Resolve-NormalizedProviderType -ProviderName $Provider
$mainProviderDefault = Resolve-ProviderDefaultEndpoint -ProviderName $Provider
$effectiveMainEndpoint = if (-not [string]::IsNullOrWhiteSpace($Endpoint)) { $Endpoint.Trim() } else { $mainProviderDefault }
$mainNeedsOpenRouterKey = ($mainProviderType -eq "openai-compatible") -and (Test-IsOpenRouterEndpoint -Url $effectiveMainEndpoint)

$judgeNeedsOpenRouterKey = $false
if (-not [string]::IsNullOrWhiteSpace($JudgeModel)) {
    $effectiveJudgeProviderType = if (-not [string]::IsNullOrWhiteSpace($JudgeProvider)) {
        Resolve-NormalizedProviderType -ProviderName $JudgeProvider
    }
    else {
        $mainProviderType
    }

    $judgeProviderDefault = if (-not [string]::IsNullOrWhiteSpace($JudgeProvider)) {
        Resolve-ProviderDefaultEndpoint -ProviderName $JudgeProvider
    }
    else {
        $mainProviderDefault
    }

    if (-not [string]::IsNullOrWhiteSpace($JudgeEndpoint)) {
        $effectiveJudgeEndpoint = $JudgeEndpoint.Trim()
    }
    elseif ([string]::IsNullOrWhiteSpace($JudgeProvider)) {
        $effectiveJudgeEndpoint = $effectiveMainEndpoint
    }
    elseif ($effectiveJudgeProviderType -eq $mainProviderType -and
            $judgeProviderDefault.Equals($mainProviderDefault, [System.StringComparison]::OrdinalIgnoreCase)) {
        $effectiveJudgeEndpoint = $effectiveMainEndpoint
    }
    else {
        $effectiveJudgeEndpoint = $judgeProviderDefault
    }

    $judgeNeedsOpenRouterKey = ($effectiveJudgeProviderType -eq "openai-compatible") -and (Test-IsOpenRouterEndpoint -Url $effectiveJudgeEndpoint)
}

$needsOpenRouterKey = $mainNeedsOpenRouterKey -or $judgeNeedsOpenRouterKey

if ($needsOpenRouterKey) {
    $hasApiKey =
        -not [string]::IsNullOrWhiteSpace($env:NCF_BENCHMARK_API_KEY) -or
        -not [string]::IsNullOrWhiteSpace($env:OPENROUTER_API_KEY) -or
        -not [string]::IsNullOrWhiteSpace($env:OPENAI_API_KEY)

    if (-not $hasApiKey) {
        Write-Error "OpenRouter API key not found. Set `$env:OPENROUTER_API_KEY (or `$env:NCF_BENCHMARK_API_KEY / `$env:OPENAI_API_KEY) before running against OpenRouter."
        exit 1
    }
}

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
    if ($configExplicit) {
        $configStem = [System.IO.Path]::GetFileNameWithoutExtension($Config)
        $configStem = $configStem -replace '\.candidates$', ''
        $safeModel = Format-SafeSlug -RawText $configStem -MaxLength 48
    }
    else {
        if ($modelList.Count -gt 1) {
            $firstSlug = Format-SafeSlug -RawText $modelList[0] -MaxLength 38
            $safeModel = Format-SafeSlug -RawText "$firstSlug-plus$($modelList.Count - 1)" -MaxLength 48
        }
        else {
            $safeModel = Format-SafeSlug -RawText $modelList[0] -MaxLength 48
        }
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
    "-c", $Configuration,
    "--", "run",
    "--dataset", $Dataset,
    "--suite", $Suite,
    "--provider", $Provider,
    "--timeout", "$Timeout",
    "--concurrency", "$Concurrency",
    "--out", $OutDir
)

if (-not [string]::IsNullOrWhiteSpace($Endpoint)) {
    $dotnetArgs += @("--endpoint", $Endpoint)
}

if ($configExplicit) {
    $dotnetArgs += @("--config", $Config)
}
else {
    $dotnetArgs += @("--models", $Models)
}

if (-not [string]::IsNullOrWhiteSpace($Manifest)) {
    $dotnetArgs += @("--manifest", $Manifest)
}

if (-not $NoVerify) {
    $dotnetArgs += "--verify"
}
else {
    $dotnetArgs += "--no-verify"
}

if ($NoSkills) {
    $dotnetArgs += "--no-skills"
}

if ($Hints) {
    $dotnetArgs += "--hints"
}

if (-not [string]::IsNullOrWhiteSpace($Category)) {
    $dotnetArgs += @("--category", $Category)
}

if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $dotnetArgs += @("--filter", $Filter)
}

if ($Limit -gt 0) {
    $dotnetArgs += @("--limit", "$Limit")
}

if (-not [string]::IsNullOrWhiteSpace($JudgeModel)) {
    $dotnetArgs += @("--judge-model", $JudgeModel)
}

if (-not [string]::IsNullOrWhiteSpace($JudgeProvider)) {
    $dotnetArgs += @("--judge-provider", $JudgeProvider)
}

if (-not [string]::IsNullOrWhiteSpace($JudgeEndpoint)) {
    $dotnetArgs += @("--judge-endpoint", $JudgeEndpoint)
}

if (-not [string]::IsNullOrWhiteSpace($WorkspacesDir)) {
    $dotnetArgs += @("--workspaces-dir", $WorkspacesDir)
}

if ($NoWslWorkspaces) {
    $dotnetArgs += "--no-wsl-workspaces"
}

if (-not [string]::IsNullOrWhiteSpace($Resume)) {
    $dotnetArgs += @("--resume", $Resume)
}

Write-Output "OUT_DIR=$OutDir"
& dotnet @dotnetArgs
exit $LASTEXITCODE
