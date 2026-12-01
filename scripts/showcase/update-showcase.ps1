<#
.SYNOPSIS
    Regenerates NightCodeForge showcase snapshots and/or HiDPI Playwright screenshots.

.DESCRIPTION
    Run without flags after UI/CSS/layout changes to rebuild NightCodeForge.Web and re-shoot
    screenshots from the existing frozen bundle under $ShowcaseDir\bundle.

    Pass -ReSnapshot when new NightCodeForge features, database schema changes, or new live
    workflows land so the frozen bundle is freshly cloned and curated from the live DB first.

    Pass -Serve to launch the frozen showcase bundle interactively on loopback for manual
    walkthroughs or video/GIF recording.
#>
[CmdletBinding()]
param(
    [string]$RepoPath = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path,
    [string]$ShowcaseDir = (Join-Path $(if ($env:USERPROFILE) { $env:USERPROFILE } else { $HOME }) ".nightcodeforge\showcase"),
    [string]$SourceDb = (Join-Path $(if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { Join-Path $HOME ".local\share" }) "NightCodeForge\data\nightcodeforge.db"),
    [string]$RecipePath = (Join-Path $PSScriptRoot "showcase-recipe.json"),
    [string]$GatewayUrl = "http://localhost:11434",
    [string]$ShotsPath = "",
    [ValidateRange(1, 3600)]
    [int]$TimeoutSeconds = 60,
    [ValidateRange(0, 65535)]
    [int]$Port = 0,
    [switch]$ReSnapshot,
    [switch]$Serve,
    [switch]$Headed
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Resolve-NormalizedPath {
    param([string]$InputPath)
    if ([string]::IsNullOrWhiteSpace($InputPath)) {
        return ""
    }
    return [System.IO.Path]::GetFullPath([System.IO.Path]::Combine((Get-Location).Path, $InputPath))
}

$RepoPath = Resolve-NormalizedPath $RepoPath
$ShowcaseDir = Resolve-NormalizedPath $ShowcaseDir
$SourceDb = Resolve-NormalizedPath $SourceDb
$RecipePath = Resolve-NormalizedPath $RecipePath
$ShotsPath = Resolve-NormalizedPath $ShotsPath

if (-not (Test-Path -LiteralPath $RepoPath -PathType Container)) {
    throw "Repository path not found at '$RepoPath'."
}
if (-not [string]::IsNullOrWhiteSpace($RecipePath) -and -not (Test-Path -LiteralPath $RecipePath -PathType Leaf)) {
    throw "Showcase recipe file not found at '$RecipePath'."
}
if (-not [string]::IsNullOrWhiteSpace($ShotsPath) -and -not (Test-Path -LiteralPath $ShotsPath -PathType Leaf)) {
    throw "Showcase shots manifest not found at '$ShotsPath'."
}

$BundleDir = Join-Path $ShowcaseDir "bundle"
$ScreenshotsDir = Join-Path $ShowcaseDir "screenshots"
$WebProject = Join-Path $RepoPath "src\NightCodeForge.Web\NightCodeForge.Web.csproj"
$CliProject = Join-Path $RepoPath "src\NightCodeForge.Showcase.Cli\NightCodeForge.Showcase.Cli.csproj"

if (-not (Test-Path -LiteralPath $ShowcaseDir)) {
    New-Item -ItemType Directory -Path $ShowcaseDir -Force | Out-Null
}

Push-Location $RepoPath
try {
    Write-Host "[update-showcase] Building NightCodeForge.Web and NightCodeForge.Showcase.Cli..." -ForegroundColor Cyan
    dotnet build $WebProject
    if ($LASTEXITCODE -ne 0) { throw "dotnet build NightCodeForge.Web failed ($LASTEXITCODE)." }

    dotnet build $CliProject
    if ($LASTEXITCODE -ne 0) { throw "dotnet build NightCodeForge.Showcase.Cli failed ($LASTEXITCODE)." }

    if ($ReSnapshot -or -not (Test-Path -LiteralPath (Join-Path $BundleDir "nightcodeforge.db"))) {
        if (-not (Test-Path -LiteralPath $SourceDb -PathType Leaf)) {
            throw "Source live database not found at '$SourceDb'."
        }

        Write-Host "[update-showcase] Curating fresh read-only snapshot bundle -> $BundleDir" -ForegroundColor Cyan
        $snapArgs = @(
            "run", "--no-build", "--project", $CliProject, "--",
            "snapshot",
            "--source-db", $SourceDb,
            "--out-dir", $BundleDir
        )
        if (-not [string]::IsNullOrWhiteSpace($RecipePath)) {
            $snapArgs += @("--recipe", $RecipePath)
        }
        if (-not [string]::IsNullOrWhiteSpace($GatewayUrl)) {
            $snapArgs += @("--gateway-url", $GatewayUrl)
        }

        & dotnet @snapArgs
        if ($LASTEXITCODE -ne 0) { throw "ncf-showcase snapshot failed ($LASTEXITCODE)." }
    }

    if ($Serve) {
        Write-Host "[update-showcase] Serving showcase bundle interactively (Ctrl+C to stop)..." -ForegroundColor Green
        $serveArgs = @(
            "run", "--no-build", "--project", $CliProject, "--",
            "serve",
            "--bundle", $BundleDir,
            "--web-project", (Split-Path $WebProject -Parent)
        )
        if ($Port -gt 0) {
            $serveArgs += @("--port", $Port.ToString())
        }

        & dotnet @serveArgs
        exit $LASTEXITCODE
    }

    Write-Host "[update-showcase] Capturing screenshots -> $ScreenshotsDir" -ForegroundColor Cyan
    $capArgs = @(
        "run", "--no-build", "--project", $CliProject, "--",
        "capture",
        "--bundle", $BundleDir,
        "--out", $ScreenshotsDir,
        "--web-project", (Split-Path $WebProject -Parent),
        "--timeout", $TimeoutSeconds.ToString()
    )
    if (-not [string]::IsNullOrWhiteSpace($ShotsPath)) {
        $capArgs += @("--shots", $ShotsPath)
    }
    if ($Port -gt 0) {
        $capArgs += @("--port", $Port.ToString())
    }
    if ($Headed) {
        $capArgs += "--headed"
    }

    & dotnet @capArgs
    if ($LASTEXITCODE -ne 0) { throw "ncf-showcase capture failed ($LASTEXITCODE)." }

    Write-Host "[update-showcase] Done! Report: $(Join-Path $ScreenshotsDir 'capture-report.json')" -ForegroundColor Green
}
finally {
    Pop-Location
}
