<#
.SYNOPSIS
    Builds the NightCodeForge v0.1 User Guide HTML from docs/guide/*.md into docs/website/guide/
    and optionally stages the entire static website into an external directory for upload.
.PARAMETER OutputDir
    Optional destination directory to copy the complete static website (docs/website/*) into.
.EXAMPLE
    .\scripts\publish-website.ps1
.EXAMPLE
    .\scripts\publish-website.ps1 -OutputDir .\artifacts\website
#>
[CmdletBinding()]
param(
    [string]$OutputDir = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$guideSourceDir = Join-Path $repoRoot "docs\guide"
$websiteDir = Join-Path $repoRoot "docs\website"
$websiteGuideDir = Join-Path $websiteDir "guide"
$builderScript = Join-Path $repoRoot "scripts\build-guide-html.cs"

if (-not (Test-Path -LiteralPath $guideSourceDir -PathType Container)) {
    throw "Guide source directory not found: $guideSourceDir"
}
if (-not (Test-Path -LiteralPath $websiteDir -PathType Container)) {
    throw "Website directory not found: $websiteDir"
}
if (-not (Test-Path -LiteralPath $builderScript -PathType Leaf)) {
    throw "Guide HTML builder script not found: $builderScript"
}

Write-Host "[publish-website] Building user guide HTML: $guideSourceDir -> $websiteGuideDir" -ForegroundColor Cyan
$global:LASTEXITCODE = 0
& dotnet run $builderScript -- $guideSourceDir $websiteGuideDir
if ($LASTEXITCODE -ne 0) {
    throw "build-guide-html.cs failed with exit code $LASTEXITCODE."
}

if (-not [string]::IsNullOrWhiteSpace($OutputDir)) {
    $resolvedOut = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
    if (Test-Path -LiteralPath $resolvedOut) {
        Remove-Item -LiteralPath $resolvedOut -Recurse -Force
    }
    New-Item -ItemType Directory -Path $resolvedOut -Force | Out-Null
    Copy-Item -Path (Join-Path $websiteDir "*") -Destination $resolvedOut -Recurse -Force

    Write-Host "[publish-website] Staged static website at: $resolvedOut" -ForegroundColor Green
    Get-ChildItem -LiteralPath $resolvedOut -Recurse -File |
        ForEach-Object { $_.FullName.Substring($resolvedOut.Length).TrimStart('\', '/') } |
        Sort-Object |
        ForEach-Object { Write-Host "  - $_" }
}
else {
    Write-Host "[publish-website] Website ready at: $websiteDir" -ForegroundColor Green
    Get-ChildItem -LiteralPath $websiteDir -Recurse -File |
        ForEach-Object { $_.FullName.Substring($websiteDir.Length).TrimStart('\', '/') } |
        Sort-Object |
        ForEach-Object { Write-Host "  - $_" }
}
