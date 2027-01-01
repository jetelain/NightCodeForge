<#
.SYNOPSIS
    Builds, installs, and configures NightCodeForge Web locally in user AppData and installs the CLI globally.
.DESCRIPTION
    Publishes NightCodeForge.Web, installs it to the user-local application directory
    (%LOCALAPPDATA%\NightCodeForge), adapts SQLite databases to a persistent data directory,
    configures rolling logging to a dedicated logs directory, sets up web launchers,
    configures user PATH idempotently, optionally syncs skills to a target workspace,
    and builds and installs the 'ncf' CLI global dotnet tool via install-cli.ps1 -Force.
.PARAMETER Configuration
    Build configuration (default: Release).
.PARAMETER Runtime
    Target runtime identifier (default: win-x64).
.PARAMETER InstallDir
    Target installation folder (default: %LOCALAPPDATA%\NightCodeForge or ~/.nightcodeforge).
.PARAMETER DataDir
    Persistent directory for SQLite databases (default: <InstallDir>\data).
.PARAMETER LogsDir
    Directory for application logs (default: <InstallDir>\logs).
.PARAMETER BinDir
    Directory for the command launcher and PATH entry (default: <InstallDir>\bin).
.PARAMETER Urls
    Kestrel hosting URLs (default: http://localhost:5270).
.PARAMETER WorkspaceDir
    Optional workspace directory to sync skills to (e.g. C:\Workspace\MyProject).
.PARAMETER SelfContained
    Publishes a self-contained runtime deployment instead of framework-dependent.
.PARAMETER AllowNonAotLauncher
    Opt-in fallback on Windows when MSVC C++ Build Tools (link.exe) are unavailable: publishes NightCodeForge.Launcher as a self-contained single-file executable instead of Native AOT.
.PARAMETER Uninstall
    Uninstalls NightCodeForge Web from the user directory and cleans user PATH.
.PARAMETER KeepData
    When used with -Uninstall, preserves the databases (data/) and logs (logs/) directories.
.EXAMPLE
    .\publish.ps1
.EXAMPLE
    .\publish.ps1 -Configuration Debug
.EXAMPLE
    .\publish.ps1 -Urls "http://localhost:5000"
.EXAMPLE
    .\publish.ps1 -Uninstall
.EXAMPLE
    .\publish.ps1 -Uninstall -KeepData
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$InstallDir = $(
        $localApp = [System.Environment]::GetFolderPath([System.Environment+SpecialFolder]::LocalApplicationData)
        if ([string]::IsNullOrWhiteSpace($localApp)) {
            Join-Path $HOME ".nightcodeforge"
        } else {
            Join-Path $localApp "NightCodeForge"
        }
    ),
    [string]$DataDir = "",
    [string]$LogsDir = "",
    [string]$BinDir = "",
    [string]$Urls = "http://localhost:5270",
    [string]$WorkspaceDir = "",
    [switch]$SelfContained,
    [switch]$AllowNonAotLauncher,
    [switch]$Uninstall,
    [switch]$KeepData
)

$ErrorActionPreference = "Stop"

$InstallDir = [System.IO.Path]::GetFullPath($InstallDir)

if ([string]::IsNullOrWhiteSpace($DataDir)) {
    $DataDir = Join-Path $InstallDir "data"
} else {
    $DataDir = [System.IO.Path]::GetFullPath($DataDir)
}

# ConfigDir is imposed by runtime
$ConfigDir = Join-Path $InstallDir "config"

if ([string]::IsNullOrWhiteSpace($LogsDir)) {
    $LogsDir = Join-Path $InstallDir "logs"
} else {
    $LogsDir = [System.IO.Path]::GetFullPath($LogsDir)
}

$BinDir = if ([string]::IsNullOrWhiteSpace($BinDir)) {
    Join-Path $InstallDir "bin"
} else {
    [System.IO.Path]::GetFullPath($BinDir)
}

function Test-WindowsNativeAotToolchain {
    if (-not [string]::IsNullOrWhiteSpace($env:VCToolsInstallDir) -and (Test-Path $env:VCToolsInstallDir)) {
        return $true
    }

    $vswhereCandidates = @()
    if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
        $vswhereCandidates += (Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe")
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $vswhereCandidates += (Join-Path $env:ProgramFiles "Microsoft Visual Studio\Installer\vswhere.exe")
    }

    foreach ($vswhere in $vswhereCandidates) {
        if (Test-Path $vswhere) {
            $global:LASTEXITCODE = 0
            $vsInstallPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace(($vsInstallPath -join ''))) {
                return $true
            }
        }
    }

    $linkCmd = Get-Command link.exe -ErrorAction SilentlyContinue
    if ($linkCmd -and -not [string]::IsNullOrWhiteSpace($linkCmd.Source)) {
        if ($linkCmd.Source -notlike '*\Git\usr\bin\*' -and $linkCmd.Source -notlike '*\usr\bin\*') {
            return $true
        }
    }

    return $false
}

function Stop-NightCodeForgeProcesses {
    # Stop launcher processes first so the watchdog does not immediately respawn NightCodeForge.Web.
    $runningLaunchers = Get-Process -Name "ncf-web", "nightcodeforge-web" -ErrorAction SilentlyContinue
    if ($runningLaunchers) {
        Write-Host "Stopping running NightCodeForge launcher processes..." -ForegroundColor Yellow
        $runningLaunchers | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 300
    }

    $runningProcesses = Get-Process -Name "NightCodeForge.Web" -ErrorAction SilentlyContinue
    if ($runningProcesses) {
        Write-Host "Stopping running NightCodeForge.Web processes..." -ForegroundColor Yellow
        $runningProcesses | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 500
    }
}

function Test-PreservedInstallItem {
    param(
        [Parameter(Mandatory = $true)][string]$ItemPath,
        [Parameter(Mandatory = $true)][string]$ItemName,
        [Parameter(Mandatory = $true)][string[]]$PreservedPaths,
        [Parameter(Mandatory = $true)][string[]]$PreservedNames
    )

    $normalizedPath = $ItemPath.TrimEnd('\', '/')
    foreach ($preservedPath in $PreservedPaths) {
        if (-not [string]::IsNullOrWhiteSpace($preservedPath) -and
            [string]::Equals($normalizedPath, $preservedPath.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }

    foreach ($preservedName in $PreservedNames) {
        if ([string]::Equals($ItemName, $preservedName, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }

    return $false
}

# 1. Uninstall path
if ($Uninstall) {
    Write-Host "==========================================================" -ForegroundColor Cyan
    Write-Host " Uninstalling NightCodeForge Web Application              " -ForegroundColor Cyan
    Write-Host "==========================================================" -ForegroundColor Cyan

    Stop-NightCodeForgeProcesses

    if (Test-Path $InstallDir) {
        try {
            if ($KeepData) {
                Write-Host "Preserving user configuration in: $ConfigDir" -ForegroundColor Cyan
                Write-Host "Preserving user databases in:     $DataDir" -ForegroundColor Cyan
                Write-Host "Preserving user logs in:          $LogsDir" -ForegroundColor Cyan

                $keepDataPaths = @($ConfigDir, $DataDir, $LogsDir)
                $keepDataNames = @("config", "data", "logs", "wks", "launcher.conf", ".handoff-staging", "exports")
                Get-ChildItem -Path $InstallDir -Force | ForEach-Object {
                    if (-not (Test-PreservedInstallItem -ItemPath $_.FullName -ItemName $_.Name -PreservedPaths $keepDataPaths -PreservedNames $keepDataNames)) {
                        Remove-Item -Path $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
                    }
                }
                Write-Host "Cleaned NightCodeForge binaries while keeping config, data & logs." -ForegroundColor Green
            } else {
                $deleted = $false
                for ($attempt = 1; $attempt -le 6; $attempt++) {
                    try {
                        Remove-Item -Path $InstallDir -Recurse -Force
                        $deleted = $true
                        break
                    }
                    catch {
                        Start-Sleep -Milliseconds 250
                    }
                }
                if (-not $deleted) {
                    Remove-Item -Path $InstallDir -Recurse -Force
                }
                Write-Host "Removed installation directory: $InstallDir" -ForegroundColor Green
            }
        }
        catch {
            [Console]::Error.WriteLine("Error: Failed to remove directory '$InstallDir': $($_.Exception.Message)")
            exit 1
        }
    }

    # Clean user PATH
    try {
        $userPath = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::User)
        if ($userPath) {
            $parts = $userPath -split ';' | Where-Object {
                -not [string]::IsNullOrWhiteSpace($_) -and
                -not [string]::Equals($_.TrimEnd('\/'), $BinDir.TrimEnd('\/'), [System.StringComparison]::OrdinalIgnoreCase)
            }
            $newPath = $parts -join ';'
            [System.Environment]::SetEnvironmentVariable("Path", $newPath, [System.EnvironmentVariableTarget]::User)
        }
        $currentParts = $env:Path -split ';' | Where-Object {
            -not [string]::IsNullOrWhiteSpace($_) -and
            -not [string]::Equals($_.TrimEnd('\/'), $BinDir.TrimEnd('\/'), [System.StringComparison]::OrdinalIgnoreCase)
        }
        $env:Path = $currentParts -join ';'
        Write-Host "NightCodeForge web launcher removed from user PATH." -ForegroundColor Green
    }
    catch {
        [Console]::Error.WriteLine("Error: Failed to update user PATH during uninstallation: $($_.Exception.Message)")
        exit 1
    }

    Write-Host "`nNightCodeForge Web uninstalled successfully." -ForegroundColor Green
    exit 0
}

# 2. Project check & version reading
$repoRoot = $PSScriptRoot
$webProjectPath = Join-Path $repoRoot "src\NightCodeForge.Web\NightCodeForge.Web.csproj"
$launcherProjectPath = Join-Path $repoRoot "src\NightCodeForge.Launcher\NightCodeForge.Launcher.csproj"
$installCliScriptPath = Join-Path $repoRoot "install-cli.ps1"

if (-not (Test-Path $webProjectPath)) {
    throw "NightCodeForge.Web project not found: $webProjectPath"
}
if (-not (Test-Path $launcherProjectPath)) {
    throw "NightCodeForge.Launcher project not found: $launcherProjectPath"
}
if (-not (Test-Path $installCliScriptPath)) {
    throw "CLI installer script not found: $installCliScriptPath"
}

[xml]$projXml = Get-Content $webProjectPath
$version = $projXml.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    $version = "1.0.0"
}

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " Publishing & Installing NightCodeForge Web Application    " -ForegroundColor Cyan
Write-Host " Version         : $version"
Write-Host " Configuration   : $Configuration"
Write-Host " Runtime         : $Runtime"
Write-Host " Self-Contained  : $([bool]$SelfContained)"
Write-Host " Install Dir     : $InstallDir"
Write-Host " Config Folder   : $ConfigDir"
Write-Host " Database Folder : $DataDir"
Write-Host " Logs Folder     : $LogsDir"
Write-Host " Launcher Bin Dir: $BinDir"
Write-Host " Default URLs    : $Urls"
Write-Host "==========================================================" -ForegroundColor Cyan

# 3. Stop running process to avoid publish file locks
Stop-NightCodeForgeProcesses

# 4. Ensure directories exist
if (-not (Test-Path $InstallDir)) {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
}
if (-not (Test-Path $ConfigDir)) {
    New-Item -ItemType Directory -Path $ConfigDir -Force | Out-Null
}
if (-not (Test-Path $DataDir)) {
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
}
if (-not (Test-Path $LogsDir)) {
    New-Item -ItemType Directory -Path $LogsDir -Force | Out-Null
}
if (-not (Test-Path $BinDir)) {
    New-Item -ItemType Directory -Path $BinDir -Force | Out-Null
}

# 5. Publish NightCodeForge.Web into staging directory, then clean stale binaries before deploying
Write-Host "`nPublishing NightCodeForge.Web..." -ForegroundColor Yellow

$webStagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ("ncf-web-publish-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $webStagingDir -Force | Out-Null

try {
    $publishArgs = @(
        "publish", $webProjectPath,
        "-c", $Configuration,
        "-r", $Runtime,
        "-p:DebugType=none",
        "-p:Version=$version",
        "-o", $webStagingDir
    )
    if ($SelfContained) {
        $publishArgs += @("--self-contained", "true")
    } else {
        $publishArgs += @("--no-self-contained")
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    Stop-NightCodeForgeProcesses

    $preservedInstallPaths = @($ConfigDir, $DataDir, $LogsDir, $BinDir)
    $preservedInstallNames = @(
        "config",
        "data",
        "logs",
        "wks",
        "bin",
        "installer",
        ".handoff-staging",
        "exports",
        "launcher.conf",
        "uninstall-manifest.json",
        "appsettings.Production.json"
    )
    Get-ChildItem -Path $InstallDir -Force | ForEach-Object {
        if (-not (Test-PreservedInstallItem -ItemPath $_.FullName -ItemName $_.Name -PreservedPaths $preservedInstallPaths -PreservedNames $preservedInstallNames)) {
            Remove-Item -Path $_.FullName -Recurse -Force
        }
    }

    Copy-Item -Path (Join-Path $webStagingDir "*") -Destination $InstallDir -Recurse -Force
}
finally {
    if (Test-Path $webStagingDir) {
        Remove-Item -Path $webStagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 6. Normalize the binary name and record installed version
$publishedBinary = Join-Path $InstallDir "NightCodeForge.Web.exe"
if (-not (Test-Path $publishedBinary)) {
    $candidate = Join-Path $InstallDir "NightCodeForge.Web"
    if (-not (Test-Path $candidate)) {
        throw "Published binary not found in $InstallDir."
    }
    Rename-Item -Path $candidate -NewName "NightCodeForge.Web.exe"
    $publishedBinary = Join-Path $InstallDir "NightCodeForge.Web.exe"
}
Set-Content -Path (Join-Path $InstallDir "VERSION") -Value "$version`n"

# 7. Adapt database locations and logging in configuration files
Write-Host "`nAdapting database paths and logging configuration..." -ForegroundColor Yellow

$dbPath = (Join-Path $DataDir "nightcodeforge.db").Replace('\', '/')
$hangfireDbPath = (Join-Path $DataDir "nightcodeforge_hangfire.db").Replace('\', '/')
$logsDirPath = $LogsDir.Replace('\', '/')

# Apply adapted settings to both appsettings.json and appsettings.Production.json
$configFiles = @(
    (Join-Path $InstallDir "appsettings.json"),
    (Join-Path $InstallDir "appsettings.Production.json")
)

foreach ($configFilePath in $configFiles) {
    $settings = if (Test-Path $configFilePath) {
        try { Get-Content $configFilePath -Raw | ConvertFrom-Json } catch { [PSCustomObject]@{} }
    } else {
        [PSCustomObject]@{}
    }

    # Ensure ConnectionStrings section
    if (-not $settings.PSObject.Properties['ConnectionStrings']) {
        $settings | Add-Member -MemberType NoteProperty -Name 'ConnectionStrings' -Value ([PSCustomObject]@{})
    }
    $settings.ConnectionStrings | Add-Member -MemberType NoteProperty -Name 'DefaultConnection' -Value "Data Source=$dbPath;" -Force
    $settings.ConnectionStrings | Add-Member -MemberType NoteProperty -Name 'HangfireConnection' -Value "Data Source=$hangfireDbPath;" -Force

    # Ensure Logging section
    if (-not $settings.PSObject.Properties['Logging']) {
        $settings | Add-Member -MemberType NoteProperty -Name 'Logging' -Value ([PSCustomObject]@{})
    }
    if (-not $settings.Logging.PSObject.Properties['LogLevel']) {
        $settings.Logging | Add-Member -MemberType NoteProperty -Name 'LogLevel' -Value ([PSCustomObject]@{
            "Default" = "Warning"
            "NightCodeForge" = "Information"
        })
    }
    $settings.Logging | Add-Member -MemberType NoteProperty -Name 'LogsDirectory' -Value $logsDirPath -Force

    # Configure default Kestrel URLs
    if (-not [string]::IsNullOrWhiteSpace($Urls)) {
        $settings | Add-Member -MemberType NoteProperty -Name 'Urls' -Value $Urls -Force
    }

    $settings | ConvertTo-Json -Depth 10 | Set-Content -Path $configFilePath -Encoding UTF8
}

Write-Host "Configured database locations:" -ForegroundColor Green
Write-Host "  - DefaultConnection : Data Source=$dbPath;" -ForegroundColor Gray
Write-Host "  - HangfireConnection: Data Source=$hangfireDbPath;" -ForegroundColor Gray
Write-Host "Configured logs directory:" -ForegroundColor Green
Write-Host "  - LogsDirectory     : $logsDirPath" -ForegroundColor Gray

# 8. Web Launcher Native AOT Shim & PATH configuration
Write-Host "`nBuilding and installing Native AOT web launcher shim..." -ForegroundColor Yellow

$isWindowsRuntime = $Runtime -like "win-*"
$launcherBinaryName = if ($isWindowsRuntime) { "ncf-web.exe" } else { "ncf-web" }
$longLauncherBinaryName = if ($isWindowsRuntime) { "nightcodeforge-web.exe" } else { "nightcodeforge-web" }
$launcherStagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ("ncf-launcher-publish-" + [System.Guid]::NewGuid().ToString("N"))

try {
    $launcherPublishArgs = @(
        "publish", $launcherProjectPath,
        "-c", $Configuration,
        "-r", $Runtime,
        "-p:DebugType=none",
        "-p:Version=$version",
        "-o", $launcherStagingDir
    )

    if ($isWindowsRuntime) {
        $hasNativeAotToolchain = Test-WindowsNativeAotToolchain
        if ($hasNativeAotToolchain) {
            $launcherPublishArgs += @("-p:PublishAot=true")
        } elseif ($AllowNonAotLauncher) {
            Write-Warning "MSVC C++ Build Tools (Microsoft.VisualStudio.Component.VC.Tools.x86.x64 / link.exe) were not detected. Falling back to self-contained single-file launcher (-AllowNonAotLauncher)."
            $launcherPublishArgs += @(
                "--self-contained", "true",
                "-p:PublishAot=false",
                "-p:PublishSingleFile=true",
                "-p:IncludeNativeLibrariesForSelfExtract=true"
            )
        } else {
            throw "Native AOT compilation of NightCodeForge.Launcher requires Visual Studio C++ Build Tools (Microsoft.VisualStudio.Component.VC.Tools.x86.x64 / link.exe). Install them via 'winget install Microsoft.VisualStudio.2022.BuildTools --override `"--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended`"', or re-run publish.ps1 with -AllowNonAotLauncher for a self-contained single-file non-AOT fallback."
        }
    } else {
        $launcherPublishArgs += @("-p:PublishAot=true")
    }

    & dotnet @launcherPublishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish for NightCodeForge.Launcher failed with exit code $LASTEXITCODE."
    }

    $stagedLauncher = Join-Path $launcherStagingDir $launcherBinaryName
    if (-not (Test-Path $stagedLauncher)) {
        throw "Published Native AOT launcher binary not found at: $stagedLauncher"
    }

    $launcherTargets = @(
        (Join-Path $InstallDir $longLauncherBinaryName),
        (Join-Path $BinDir $longLauncherBinaryName),
        (Join-Path $BinDir $launcherBinaryName)
    )

    $deployedPaths = @{}
    foreach ($targetPath in $launcherTargets) {
        $fullTargetPath = [System.IO.Path]::GetFullPath($targetPath)
        $key = $fullTargetPath.ToLowerInvariant()
        if ($deployedPaths.ContainsKey($key)) {
            continue
        }
        $deployedPaths[$key] = $true
        Copy-Item -Path $stagedLauncher -Destination $fullTargetPath -Force
    }
}
finally {
    if (Test-Path $launcherStagingDir) {
        Remove-Item -Path $launcherStagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# Remove legacy .cmd launchers superseded by Native AOT executables
$legacyCmdPaths = @(
    (Join-Path $InstallDir "nightcodeforge-web.cmd"),
    (Join-Path $BinDir "nightcodeforge-web.cmd"),
    (Join-Path $BinDir "ncf-web.cmd")
)
foreach ($legacyCmdPath in $legacyCmdPaths) {
    if (Test-Path $legacyCmdPath) {
        Remove-Item -Path $legacyCmdPath -Force -ErrorAction SilentlyContinue
    }
}

# Persist custom LogsDir and/or custom BinDir target_exe overrides for the Native AOT launcher
$normalizedInstallDir = $InstallDir.TrimEnd('\', '/')
$normalizedBinDir = $BinDir.TrimEnd('\', '/')
$binParentDir = [System.IO.Path]::GetDirectoryName($normalizedBinDir)
$normalizedBinParentDir = if ([string]::IsNullOrWhiteSpace($binParentDir)) { "" } else { $binParentDir.TrimEnd('\', '/') }
$isCustomExternalBinDir =
    -not [string]::Equals($normalizedBinDir, $normalizedInstallDir, [System.StringComparison]::OrdinalIgnoreCase) -and
    -not [string]::Equals($normalizedBinParentDir, $normalizedInstallDir, [System.StringComparison]::OrdinalIgnoreCase)

$defaultLogsDir = [System.IO.Path]::GetFullPath((Join-Path $InstallDir "logs")).TrimEnd('\', '/')
$normalizedLogsDir = $LogsDir.TrimEnd('\', '/')
$hasCustomLogsDir = -not [string]::Equals($normalizedLogsDir, $defaultLogsDir, [System.StringComparison]::OrdinalIgnoreCase)

$launcherConfPath = Join-Path $InstallDir "launcher.conf"
if ($hasCustomLogsDir) {
    [System.IO.File]::WriteAllText($launcherConfPath, "logs_dir=$LogsDir`n", [System.Text.UTF8Encoding]::new($false))
} elseif (Test-Path $launcherConfPath) {
    Remove-Item -Path $launcherConfPath -Force -ErrorAction SilentlyContinue
}

if (-not [string]::Equals($normalizedBinDir, $normalizedInstallDir, [System.StringComparison]::OrdinalIgnoreCase)) {
    $binLauncherConfPath = Join-Path $BinDir "launcher.conf"
    if ($isCustomExternalBinDir) {
        $binConfLines = @("target_exe=$publishedBinary")
        if ($hasCustomLogsDir) {
            $binConfLines += "logs_dir=$LogsDir"
        }
        [System.IO.File]::WriteAllText($binLauncherConfPath, ($binConfLines -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
    } elseif (Test-Path $binLauncherConfPath) {
        Remove-Item -Path $binLauncherConfPath -Force -ErrorAction SilentlyContinue
    }
}

# Bash companion shim in BinDir for WSL / Git Bash on Windows
if ($isWindowsRuntime) {
    $binBash = Join-Path $BinDir "nightcodeforge-web"
    $binBashContent = @"
#!/usr/bin/env bash
DIR="`$( cd "`$( dirname "`${BASH_SOURCE[0]}" )" && pwd )"
exec "`$DIR/$launcherBinaryName" "`$@"
"@
    $binBashContent = $binBashContent -replace "`r`n", "`n"
    [System.IO.File]::WriteAllText($binBash, $binBashContent, [System.Text.UTF8Encoding]::new($false))
}

# Idempotent User PATH update for BinDir
$pathAdded = $false
try {
    $userPath = [System.Environment]::GetEnvironmentVariable("Path", [System.EnvironmentVariableTarget]::User)
    $pathParts = if ($userPath) { $userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } } else { @() }
    
    $alreadyInUserPath = $false
    foreach ($entry in $pathParts) {
        if ([string]::Equals($entry.TrimEnd('\/'), $BinDir.TrimEnd('\/'), [System.StringComparison]::OrdinalIgnoreCase)) {
            $alreadyInUserPath = $true
            break
        }
    }

    if (-not $alreadyInUserPath) {
        $newUserPath = if ([string]::IsNullOrWhiteSpace($userPath)) { $BinDir } else { "$userPath;$BinDir" }
        [System.Environment]::SetEnvironmentVariable("Path", $newUserPath, [System.EnvironmentVariableTarget]::User)
        $pathAdded = $true
    }

    # Also update current session PATH
    $currentParts = $env:Path -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    $alreadyInProcess = $false
    foreach ($entry in $currentParts) {
        if ([string]::Equals($entry.TrimEnd('\/'), $BinDir.TrimEnd('\/'), [System.StringComparison]::OrdinalIgnoreCase)) {
            $alreadyInProcess = $true
            break
        }
    }
    if (-not $alreadyInProcess) {
        $env:Path = "$env:Path;$BinDir"
    }
}
catch {
    [Console]::Error.WriteLine("Error: Failed to configure user PATH: $($_.Exception.Message)")
    exit 1
}

# 9. Deploy packaged skills to global AppData and optional workspace
$globalSkillsDir = Join-Path $InstallDir "skills"
$skillsSource = Join-Path $repoRoot "skills"
if (Test-Path $skillsSource) {
    Write-Host "`nDeploying skills to global AppData: $globalSkillsDir..." -ForegroundColor Yellow
    if (-not (Test-Path $globalSkillsDir)) {
        New-Item -ItemType Directory -Path $globalSkillsDir -Force | Out-Null
    }
    Copy-Item -Path (Join-Path $skillsSource '*') -Destination $globalSkillsDir -Recurse -Force
}

if (-not [string]::IsNullOrWhiteSpace($WorkspaceDir) -and (Test-Path $WorkspaceDir)) {
    Write-Host "`nDeploying skills to workspace: $WorkspaceDir..." -ForegroundColor Yellow
    $workspaceSkillsDir = Join-Path $WorkspaceDir ".agents\skills"
    if (-not (Test-Path $workspaceSkillsDir)) {
        New-Item -ItemType Directory -Path $workspaceSkillsDir -Force | Out-Null
    }
    Get-ChildItem -Path $skillsSource -Directory | ForEach-Object {
        $targetDir = Join-Path $workspaceSkillsDir $_.Name
        if (Test-Path $targetDir) {
            Remove-Item -Path $targetDir -Recurse -Force
        }
        Copy-Item -Path $_.FullName -Destination $targetDir -Recurse -Force
    }
    Write-Host "Skills deployed to workspace: $workspaceSkillsDir" -ForegroundColor Green
}

# 10. Install NightCodeForge CLI global tool
Write-Host "`nInstalling NightCodeForge CLI global tool..." -ForegroundColor Yellow
$global:LASTEXITCODE = 0
& $installCliScriptPath -Configuration $Configuration -Force
if ($LASTEXITCODE -ne 0) {
    throw "install-cli.ps1 failed with exit code $LASTEXITCODE."
}

# 11. Summary
Write-Host "`n==========================================================" -ForegroundColor Green
Write-Host " NightCodeForge Web Publish & Install Successful!          " -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Green
Write-Host "Binary Location : $(Join-Path $InstallDir 'NightCodeForge.Web.exe')" -ForegroundColor Green
Write-Host "Config Folder   : $ConfigDir" -ForegroundColor Green
Write-Host "Database Folder : $DataDir" -ForegroundColor Green
Write-Host "Logs Folder     : $LogsDir" -ForegroundColor Green
Write-Host "Hosting URL     : $Urls" -ForegroundColor Green
Write-Host "Launch Command  : 'nightcodeforge-web' or 'ncf-web' (Native AOT watchdog; use --no-auto-restart or NCF_NO_AUTO_RESTART=1 to disable auto-restart)" -ForegroundColor Green
Write-Host "CLI Command     : 'ncf' (installed globally via install-cli.ps1 -Force)" -ForegroundColor Green

if ($pathAdded) {
    Write-Host "`nNote: Added '$BinDir' to your user PATH." -ForegroundColor Yellow
    Write-Host "Please open a new terminal window for PATH changes to take effect across your system." -ForegroundColor Yellow
}
