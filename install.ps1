<#
.SYNOPSIS
    Automated bootstrap and installation script for NightCodeForge.
.DESCRIPTION
    Sets up a complete developer and host execution environment for NightCodeForge:
    1. Checks and installs WSL2 if not already present.
    2. Checks and provisions the target WSL2 Linux distribution (default: Ubuntu).
    3. Checks and installs .NET 10 SDK on the Windows host if not already present.
    4. Provisions the WSL2 distribution with required toolchains:
       - .NET 10 SDK
       - Docker Engine (with systemd/service configuration)
       - ripgrep (rg)
       - ICU libraries (libicu-dev), locales (en_US.UTF-8)
       - Git and standard development utilities
    5. Clones or locates the NightCodeForge repository, then executes:
       - publish.ps1 (builds and installs NightCodeForge Web locally)
       - install-cli.ps1 (builds and installs the global 'ncf' CLI tool)
.PARAMETER Distro
    Name of the WSL2 Linux distribution to install or configure (default: Ubuntu).
.PARAMETER RepoUrl
    Git repository URL to clone if not already in a NightCodeForge checkout (default: https://github.com/jetelain/NightCodeForge.git).
.PARAMETER CloneDir
    Target directory for cloning the repository if running standalone (default: $HOME\source\repos\NightCodeForge).
.PARAMETER Configuration
    Build configuration for publish and CLI pack (default: Release).
.PARAMETER SkipGitCheck
    Skips verifying that Git is installed on Windows.
.PARAMETER SkipOllamaCheck
    Skips checking whether optional local Ollama is installed on Windows.
.PARAMETER InstallOllama
    Attempts to automatically install local Ollama on Windows if not already present (still non-fatal if unavailable).
.PARAMETER SkipWsl
    Skips WSL2 installation and version verification.
.PARAMETER SkipDistroSetup
    Skips installing and configuring packages inside the WSL2 Linux distribution.
.PARAMETER SkipDotNetHost
    Skips installing .NET 10 SDK on the Windows host.
.PARAMETER SkipClone
    Skips cloning the repository (assumes repository is present).
.PARAMETER SkipPublish
    Skips running publish.ps1.
.PARAMETER SkipCli
    Skips running install-cli.ps1.
.PARAMETER Force
    Forces reinstall/update flags where applicable.
.EXAMPLE
    .\install.ps1
.EXAMPLE
    .\install.ps1 -Distro "Ubuntu"
.EXAMPLE
    .\install.ps1 -SkipWsl -Configuration Release
#>
[CmdletBinding()]
param(
    [string]$Distro = "Ubuntu",
    [string]$RepoUrl = "https://github.com/jetelain/NightCodeForge.git",
    [string]$CloneDir = $(Join-Path $HOME "source\repos\NightCodeForge"),
    [string]$Configuration = "Release",
    [switch]$SkipGitCheck,
    [switch]$SkipOllamaCheck,
    [switch]$InstallOllama,
    [switch]$SkipWsl,
    [switch]$SkipDistroSetup,
    [switch]$SkipDotNetHost,
    [switch]$SkipClone,
    [switch]$SkipPublish,
    [switch]$SkipCli,
    [switch]$Force
)

$ErrorActionPreference = "Stop"

# Constants
$DotNet10PlusRegex = '^\s*[1-9][0-9]+\.[0-9]+'
$DotNetInstallScriptUrl = "https://dot.net/v1/dotnet-install.ps1"
$WindowsWingetPackageId = "Microsoft.DotNet.SDK.10"
$ExitCodeRebootRequired = 3010

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " NightCodeForge - Complete Environment Installer          " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

function Find-GitCommand {
    $cmd = Get-Command "git.exe" -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $knownPaths = @(
        "$env:ProgramFiles\Git\cmd\git.exe",
        "$env:ProgramFiles\Git\bin\git.exe",
        "$env:LOCALAPPDATA\Programs\Git\cmd\git.exe"
    )
    foreach ($p in $knownPaths) {
        if (Test-Path $p) {
            $dir = Split-Path -Parent $p
            if ($env:PATH -notlike "*$dir*") {
                $env:PATH = "$dir;$env:PATH"
            }
            return $p
        }
    }
    return $null
}

function Find-OllamaCommand {
    $cmd = Get-Command "ollama.exe" -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $knownPaths = @(
        "$env:LOCALAPPDATA\Programs\Ollama\ollama.exe",
        "$env:ProgramFiles\Ollama\ollama.exe"
    )
    foreach ($p in $knownPaths) {
        if (Test-Path $p) {
            $dir = Split-Path -Parent $p
            if ($env:PATH -notlike "*$dir*") {
                $env:PATH = "$dir;$env:PATH"
            }
            return $p
        }
    }
    return $null
}

function Install-Git {
    Write-Host "Attempting automated installation of Git..." -ForegroundColor Cyan
    $wingetCmd = Get-Command "winget" -ErrorAction SilentlyContinue
    if ($wingetCmd) {
        Write-Host "Installing Git via winget (Git.Git)..." -ForegroundColor Gray
        try {
            & winget install --id Git.Git -e --source winget --accept-source-agreements --accept-package-agreements --silent
            Start-Sleep -Seconds 2
            $path = Find-GitCommand
            if ($path) { return $path }
        } catch {
            Write-Warning "Winget installation of Git encountered an error: $_"
        }
    }

    Write-Host "Querying GitHub releases for latest Git for Windows installer..." -ForegroundColor Gray
    $downloadUrl = $null
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13
        $release = Invoke-RestMethod -Uri "https://api.github.com/repos/git-for-windows/git/releases/latest" -Headers @{ "User-Agent" = "NightCodeForge-Installer" } -TimeoutSec 5
        $asset = $release.assets | Where-Object { $_.name -match '^Git-.*-64-bit\.exe$' } | Select-Object -First 1
        if ($asset) {
            $downloadUrl = $asset.browser_download_url
        }
    } catch {
        Write-Warning "Could not query GitHub releases API for Git installer: $_"
    }

    if (-not $downloadUrl) {
        Write-Warning "Could not resolve a direct download URL for Git for Windows."
        return $null
    }

    Write-Host "Downloading Git for Windows installer from $downloadUrl..." -ForegroundColor Gray
    $gitInstaller = Join-Path $env:TEMP "Git-Setup.exe"
    try {
        Invoke-WebRequest -Uri $downloadUrl -OutFile $gitInstaller -UseBasicParsing
        Write-Host "Running Git installer silently..." -ForegroundColor Gray
        $proc = Start-Process -FilePath $gitInstaller -ArgumentList "/VERYSILENT", "/NORESTART", "/NOCANCEL", "/SP-", "/CLOSEAPPLICATIONS", "/RESTARTAPPLICATIONS" -Wait -PassThru
        Start-Sleep -Seconds 2
        return (Find-GitCommand)
    } catch {
        Write-Warning "Direct installer download or installation of Git failed: $_"
        return $null
    } finally {
        if (Test-Path $gitInstaller) {
            Remove-Item $gitInstaller -Force -ErrorAction SilentlyContinue
        }
    }
}

function Install-Ollama {
    Write-Host "Attempting automated installation of Ollama..." -ForegroundColor Cyan
    $wingetCmd = Get-Command "winget" -ErrorAction SilentlyContinue
    if ($wingetCmd) {
        Write-Host "Installing Ollama via winget (Ollama.Ollama)..." -ForegroundColor Gray
        try {
            & winget install --id Ollama.Ollama -e --source winget --accept-source-agreements --accept-package-agreements --silent
            Start-Sleep -Seconds 2
            $path = Find-OllamaCommand
            if ($path) { return $path }
        } catch {
            Write-Warning "Winget installation of Ollama encountered an error: $_"
        }
    }

    Write-Host "Downloading Ollama installer..." -ForegroundColor Gray
    $ollamaInstaller = Join-Path $env:TEMP "OllamaSetup.exe"
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13
        Invoke-WebRequest -Uri "https://ollama.com/download/OllamaSetup.exe" -OutFile $ollamaInstaller -UseBasicParsing
        Write-Host "Running Ollama installer silently..." -ForegroundColor Gray
        $proc = Start-Process -FilePath $ollamaInstaller -ArgumentList "/silent" -Wait -PassThru
        Start-Sleep -Seconds 2
        return (Find-OllamaCommand)
    } catch {
        Write-Warning "Direct installer download of Ollama failed: $_"
        return $null
    } finally {
        if (Test-Path $ollamaInstaller) {
            Remove-Item $ollamaInstaller -Force -ErrorAction SilentlyContinue
        }
    }
}

function Test-IsAdmin {
    $currentPrincipal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    return $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-WslInstalled {
    $wslCmd = Get-Command "wsl.exe" -ErrorAction SilentlyContinue
    if (-not $wslCmd) { return $false }
    try {
        $status = & wsl.exe --status 2>&1
        $statusText = ($status | Out-String) -replace "`0", ""
        if ($LASTEXITCODE -eq 0 -or $statusText -match "Default Version" -or $statusText -match "Version par d") {
            return $true
        }
    } catch {
        # Fallback to listing distributions
    }

    try {
        $list = & wsl.exe -l -v 2>&1
        $listText = ($list | Out-String) -replace "`0", ""
        if ($listText -match "NAME" -or $listText -match "VERSION" -or $LASTEXITCODE -eq 0) {
            return $true
        }
    } catch {
        # Fall through
    }

    return $false
}

function Get-InstalledWslDistros {
    $raw = & wsl.exe -l -q 2>$null
    if (-not $raw) { return @() }
    $distros = @()
    foreach ($line in $raw) {
        $clean = ($line -replace "`0", "").Trim()
        if (-not [string]::IsNullOrWhiteSpace($clean)) {
            $distros += $clean
        }
    }
    return $distros
}

function Test-HostDotNet10Installed {
    $dotnetCmd = Get-Command "dotnet" -ErrorAction SilentlyContinue
    if (-not $dotnetCmd) { return $false }
    try {
        $sdks = & dotnet --list-sdks 2>$null
        return (($sdks | Where-Object { $_ -match $DotNet10PlusRegex }) -ne $null)
    } catch {
        return $false
    }
}

function Invoke-WslBashScript {
    param(
        [Parameter(Mandatory = $true)][string]$TargetDistro,
        [Parameter(Mandatory = $true)][string]$ScriptContent,
        [string]$User = "root"
    )

    $tempScript = [System.IO.Path]::GetTempFileName() + ".sh"
    try {
        $cleanContent = $ScriptContent.Replace("`r`n", "`n")
        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        [System.IO.File]::WriteAllText($tempScript, $cleanContent, $utf8NoBom)

        $winPath = $tempScript.Replace("\", "/")
        $wslPathRaw = & wsl.exe -d $TargetDistro -u $User -- wslpath -u "$winPath"
        $wslPath = ($wslPathRaw -replace "`0", "").Trim()

        & wsl.exe -d $TargetDistro -u $User -- bash "$wslPath"
        if ($LASTEXITCODE -ne 0) {
            throw "WSL command failed inside distro '$TargetDistro' with exit code $LASTEXITCODE."
        }
    }
    finally {
        if (Test-Path $tempScript) {
            Remove-Item $tempScript -Force -ErrorAction SilentlyContinue
        }
    }
}

# -------------------------------------------------------------
# STEP 1: Check Windows Host Prerequisites (Git; optional local Ollama)
# -------------------------------------------------------------
Write-Host "`n[1/6] Checking Windows host prerequisites (Git; optional local Ollama)..." -ForegroundColor Gray
$hasMissingPrerequisites = $false

# 1.1 Check Git
if ($SkipGitCheck) {
    Write-Host "Skipping Git check (-SkipGitCheck specified)." -ForegroundColor Yellow
} else {
    $gitPath = Find-GitCommand
    if (-not $gitPath) {
        Write-Host "Git is not detected on Windows. Attempting automated installation..." -ForegroundColor Cyan
        $gitPath = Install-Git
    }

    if ($gitPath) {
        $gitVersion = (& git --version 2>$null)
        Write-Host "Git is ready: $gitVersion ($gitPath)" -ForegroundColor Green
    } else {
        Write-Host "`n[ACTION REQUIRED] Automatic installation of Git could not be completed." -ForegroundColor Red
        Write-Host "Git is required to clone repositories, switch branches, and track changes." -ForegroundColor Yellow
        Write-Host "Please install Git on Windows manually:" -ForegroundColor Cyan
        Write-Host "  Option 1 (winget):    winget install --id Git.Git -e --source winget" -ForegroundColor White
        Write-Host "  Option 2 (installer): Download from https://git-scm.com/download/win" -ForegroundColor White
        $hasMissingPrerequisites = $true
    }
}

# 1.2 Check Optional Local Ollama
if ($SkipOllamaCheck) {
    Write-Host "Skipping optional local Ollama check (-SkipOllamaCheck specified)." -ForegroundColor Yellow
} else {
    $ollamaPath = Find-OllamaCommand
    if (-not $ollamaPath -and $InstallOllama) {
        Write-Host "Local Ollama not detected on Windows. Attempting optional installation (-InstallOllama specified)..." -ForegroundColor Cyan
        $ollamaPath = Install-Ollama
    }

    if ($ollamaPath) {
        $ollamaVer = (& ollama --version 2>$null)
        Write-Host "Ollama is ready: $ollamaVer ($ollamaPath)" -ForegroundColor Green

        # Check if Ollama daemon service is active
        try {
            $tagsResponse = Invoke-RestMethod -Uri "http://127.0.0.1:11434/api/tags" -Method Get -TimeoutSec 2 -ErrorAction SilentlyContinue
            $modelCount = if ($tagsResponse.models) { $tagsResponse.models.Count } else { 0 }
            Write-Host "Ollama service is active at http://127.0.0.1:11434 ($modelCount local model(s) available)." -ForegroundColor Green
        } catch {
            Write-Host "Note: Ollama is installed, but service is not currently responding at http://127.0.0.1:11434." -ForegroundColor Yellow
            Write-Host "      Ensure Ollama is started ('ollama serve' or open the Ollama desktop app)." -ForegroundColor Gray
        }
    } else {
        Write-Host "Note: Local Ollama was not detected on Windows (optional)." -ForegroundColor Yellow
        Write-Host "      NightCodeForge supports cloud OpenAI-compatible providers and remote Ollama/OllamaRouter endpoints." -ForegroundColor Gray
        Write-Host "      To install local Ollama later: re-run with -InstallOllama, or run 'winget install Ollama.Ollama'." -ForegroundColor Gray
    }
}

if ($hasMissingPrerequisites) {
    Write-Host "`nPlease install the missing prerequisite(s) above, then restart your PowerShell terminal and re-run install.ps1." -ForegroundColor Yellow
    exit 1
}

# -------------------------------------------------------------
# STEP 2: Check and Install WSL2
# -------------------------------------------------------------
Write-Host "`n[2/6] Checking WSL2 installation..." -ForegroundColor Gray
if ($SkipWsl) {
    Write-Host "Skipping WSL check (-SkipWsl specified)." -ForegroundColor Yellow
} else {
    $hasWsl = Test-WslInstalled
    if ($hasWsl) {
        Write-Host "WSL2 is installed." -ForegroundColor Green
        # Ensure default version is set to 2
        & wsl.exe --set-default-version 2 2>$null | Out-Null
    } else {
        Write-Host "WSL2 is not installed on this system." -ForegroundColor Yellow
        Write-Host "`nTo install WSL2, please open PowerShell as Administrator and run:" -ForegroundColor Cyan
        Write-Host "    wsl.exe --install --no-distribution" -ForegroundColor White
        Write-Host "`nNotes:" -ForegroundColor Gray
        Write-Host "  - Windows may require a system restart to complete component installation." -ForegroundColor Gray
        Write-Host "  - After restarting, simply re-run '.\install.ps1' to continue setup." -ForegroundColor Gray
        exit 1
    }
}

# -------------------------------------------------------------
# STEP 3: Setup WSL2 Distribution
# -------------------------------------------------------------
Write-Host "`n[3/6] Checking WSL2 distribution '$Distro'..." -ForegroundColor Gray
if ($SkipWsl) {
    Write-Host "Skipping distribution setup (-SkipWsl specified)." -ForegroundColor Yellow
} else {
    $distros = @(Get-InstalledWslDistros)
    $targetDistroFound = @($distros | Where-Object { $_ -eq $Distro -or $_ -like "$Distro*" })

    if ($targetDistroFound.Count -gt 0) {
        $actualDistroName = $targetDistroFound[0]
        Write-Host "Found existing WSL2 distribution: $actualDistroName" -ForegroundColor Green
        $Distro = $actualDistroName
    } else {
        Write-Host "Distribution '$Distro' is not installed. Installing..." -ForegroundColor Cyan

        # Attempt installation via wsl --install
        & wsl.exe --install -d $Distro --web-download
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Retrying installation without --web-download..." -ForegroundColor Yellow
            & wsl.exe --install -d $Distro
            if ($LASTEXITCODE -ne 0) {
                Write-Error "Failed to install WSL distribution '$Distro'."
                exit $LASTEXITCODE
            }
        }

        & wsl.exe --set-version $Distro 2 2>$null | Out-Null
        Write-Host "WSL distribution '$Distro' installed successfully." -ForegroundColor Green
    }
}

# -------------------------------------------------------------
# STEP 4: Check and Install .NET 10+ SDK on Windows Host
# -------------------------------------------------------------
Write-Host "`n[4/6] Checking .NET 10+ SDK on Windows host..." -ForegroundColor Gray
if ($SkipDotNetHost) {
    Write-Host "Skipping host .NET 10+ SDK check (-SkipDotNetHost specified)." -ForegroundColor Yellow
} else {
    $hasDotNet10 = Test-HostDotNet10Installed
    if ($hasDotNet10) {
        $sdkVersions = (& dotnet --list-sdks 2>$null | Where-Object { $_ -match $DotNet10PlusRegex }) -join ", "
        Write-Host ".NET 10+ SDK is installed on Windows host: $sdkVersions" -ForegroundColor Green
    } else {
        Write-Host ".NET 10+ SDK not found on Windows host. Installing .NET 10 SDK..." -ForegroundColor Cyan

        $installed = $false
        $wingetCmd = Get-Command "winget" -ErrorAction SilentlyContinue
        if ($wingetCmd) {
            Write-Host "Attempting install via winget ($WindowsWingetPackageId)..." -ForegroundColor Gray
            try {
                & winget install $WindowsWingetPackageId --accept-source-agreements --accept-package-agreements --silent
                if ($LASTEXITCODE -eq 0 -and (Test-HostDotNet10Installed)) {
                    $installed = $true
                    Write-Host ".NET 10 SDK installed successfully via winget." -ForegroundColor Green
                }
            } catch {
                Write-Warning "Winget installation encountered an error: $_"
            }
        }

        if (-not $installed) {
            Write-Host "Downloading official Microsoft dotnet-install.ps1..." -ForegroundColor Gray
            $tempInstaller = Join-Path $env:TEMP "dotnet-install.ps1"
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 -bor [Net.SecurityProtocolType]::Tls13
            Invoke-WebRequest -Uri $DotNetInstallScriptUrl -OutFile $tempInstaller -UseBasicParsing

            $installDir = if (Test-IsAdmin) { "$env:ProgramFiles\dotnet" } else { "$env:LOCALAPPDATA\Microsoft\dotnet" }
            Write-Host "Running dotnet-install.ps1 to $installDir..." -ForegroundColor Gray
            & $tempInstaller -Channel 10.0 -InstallDir $installDir
            if ($LASTEXITCODE -ne 0) {
                Write-Error "Failed to install .NET 10 SDK via dotnet-install.ps1."
                exit $LASTEXITCODE
            }

            # Update PATH for the current session
            if ($env:PATH -notlike "*$installDir*") {
                $env:PATH = "$installDir;$env:PATH"
            }

            if (-not (Test-HostDotNet10Installed)) {
                Write-Warning ".NET 10 SDK installed, but 'dotnet' command not immediately detected in PATH. You may need to restart your terminal after installation."
            } else {
                Write-Host ".NET 10 SDK installed successfully." -ForegroundColor Green
            }
        }
    }
}

# -------------------------------------------------------------
# STEP 5: Provision Tools in WSL2 Distro (.NET 10 SDK, Docker, ripgrep)
# -------------------------------------------------------------
Write-Host "`n[5/6] Provisioning tools in WSL2 distro '$Distro'..." -ForegroundColor Gray
if ($SkipDistroSetup) {
    Write-Host "Skipping distro tool setup (-SkipDistroSetup specified)." -ForegroundColor Yellow
} else {
    $rawWinUser = if ($env:USERNAME) { $env:USERNAME.Trim().ToLowerInvariant() } else { "" }
    $sanitizedWslUser = ($rawWinUser -replace '[^a-z0-9_-]', '') -replace '^[^a-z]+', ''
    if ($sanitizedWslUser.Length -gt 32) {
        $sanitizedWslUser = $sanitizedWslUser.Substring(0, 32)
    }
    if ([string]::IsNullOrWhiteSpace($sanitizedWslUser) -or $sanitizedWslUser -eq "root" -or $sanitizedWslUser -eq "nobody") {
        $sanitizedWslUser = "ncf"
    }

    $distroProvisioningScript = @'
#!/usr/bin/env bash
set -euo pipefail

export DEBIAN_FRONTEND=noninteractive

echo "--> Updating apt package repository..."
apt-get update -y

echo "--> Installing core dependencies (curl, ca-certificates, git, ripgrep, libicu-dev, locales)..."
apt-get install -y --no-install-recommends \
    ca-certificates \
    curl \
    gnupg \
    lsb-release \
    git \
    build-essential \
    procps \
    jq \
    tar \
    ripgrep \
    libicu-dev \
    locales

echo "--> Generating locales..."
locale-gen en_US.UTF-8 || true
update-locale LANG=en_US.UTF-8 || true

# 1. Install .NET 10 SDK via apt if no .NET 10+ SDK is present
if [ -f /etc/profile.d/dotnet.sh ]; then
    . /etc/profile.d/dotnet.sh >/dev/null 2>&1 || true
fi
if command -v dotnet >/dev/null 2>&1 && dotnet --list-sdks 2>/dev/null | grep -qE '^[[:space:]]*[1-9][0-9]+\.[0-9]+'; then
    echo "--> .NET 10+ SDK is already installed in WSL."
else
    echo "--> Installing .NET 10 SDK via apt (dotnet-sdk-10.0)..."
    if ! apt-get install -y --no-install-recommends dotnet-sdk-10.0; then
        echo "--> dotnet-sdk-10.0 not in current apt feed. Registering Microsoft package repository..."
        UBUNTU_CODENAME=$(lsb_release -cs 2>/dev/null || echo "noble")
        curl -fsSL "https://packages.microsoft.com/config/ubuntu/${UBUNTU_CODENAME}/packages-microsoft-prod.deb" -o /tmp/packages-microsoft-prod.deb
        dpkg -i /tmp/packages-microsoft-prod.deb
        rm -f /tmp/packages-microsoft-prod.deb
        apt-get update -y
        apt-get install -y --no-install-recommends dotnet-sdk-10.0
    fi
fi

# Ensure DOTNET_ROOT profile exists
cat << 'EOF' > /etc/profile.d/dotnet.sh
if [ -d /usr/lib/dotnet ]; then
    export DOTNET_ROOT=/usr/lib/dotnet
elif [ -d /usr/share/dotnet ]; then
    export DOTNET_ROOT=/usr/share/dotnet
elif [ -d "$HOME/.dotnet" ]; then
    export DOTNET_ROOT="$HOME/.dotnet"
fi
export PATH="$PATH${DOTNET_ROOT:+:$DOTNET_ROOT}:$HOME/.dotnet/tools"
EOF
chmod +x /etc/profile.d/dotnet.sh

# 2. Ensure a non-root default WSL user exists and is configured in /etc/wsl.conf
DEFAULT_WSL_USER="__NCF_DEFAULT_WSL_USER__"
EXISTING_WSL_USER=$(awk -F: '$3 >= 1000 && $3 < 60000 {print $1; exit}' /etc/passwd)
if [ -z "$EXISTING_WSL_USER" ]; then
    if id -u "$DEFAULT_WSL_USER" >/dev/null 2>&1; then
        DEFAULT_WSL_USER="ncf"
    fi
    if id -u "$DEFAULT_WSL_USER" >/dev/null 2>&1; then
        DEFAULT_WSL_USER="ncfuser"
    fi
    echo "--> Creating default non-root WSL user '$DEFAULT_WSL_USER'..."
    useradd -m -s /bin/bash "$DEFAULT_WSL_USER"
    if getent group sudo >/dev/null 2>&1; then
        usermod -aG sudo "$DEFAULT_WSL_USER"
    fi
    EXISTING_WSL_USER="$DEFAULT_WSL_USER"
fi

mkdir -p /etc
if [ -f /etc/wsl.conf ] && awk '{ gsub(/\r$/, "") } /^[[:space:]]*\[user\][[:space:]]*(#.*)?$/{in_user=1;next} /^[[:space:]]*\[/{in_user=0} in_user && /^[[:space:]]*default[[:space:]]*=/{val=$0; sub(/^[[:space:]]*default[[:space:]]*=[[:space:]]*/, "", val); sub(/[[:space:]]*(#.*)?$/, "", val); found=(val != "" && val != "root")} END{exit !found}' /etc/wsl.conf; then
    echo "--> Default WSL user is already configured in /etc/wsl.conf."
else
    echo "--> Configuring [user] default=$EXISTING_WSL_USER in /etc/wsl.conf..."
    if [ ! -f /etc/wsl.conf ]; then
        printf "[user]\ndefault=%s\n" "$EXISTING_WSL_USER" > /etc/wsl.conf
        chmod 644 /etc/wsl.conf
    else
        WSL_CONF_TMP=$(mktemp /tmp/wsl.conf.XXXXXX)
        awk -v target_user="$EXISTING_WSL_USER" '
        BEGIN { in_user=0; updated=0; has_user=0 }
        {
            gsub(/\r$/, "")
            if ($0 ~ /^[[:space:]]*\[user\][[:space:]]*(#.*)?$/) {
                has_user=1
                in_user=1
                print $0
                next
            }
            if ($0 ~ /^[[:space:]]*\[/) {
                if (in_user && !updated) {
                    print "default=" target_user
                    updated=1
                }
                in_user=0
                print $0
                next
            }
            if (in_user && $0 ~ /^[[:space:]]*default[[:space:]]*=/) {
                if (!updated) {
                    print "default=" target_user
                    updated=1
                }
                next
            }
            print $0
        }
        END {
            if (!has_user) {
                if (NR > 0) print ""
                print "[user]"
                print "default=" target_user
            } else if (in_user && !updated) {
                print "default=" target_user
            }
        }' /etc/wsl.conf > "$WSL_CONF_TMP"
        mv "$WSL_CONF_TMP" /etc/wsl.conf
        chmod 644 /etc/wsl.conf
    fi
fi

# 3. Install Docker via apt and enable systemd
if command -v docker >/dev/null 2>&1; then
    echo "--> Docker is already installed in WSL."
else
    echo "--> Installing Docker via apt (docker.io)..."
    apt-get install -y --no-install-recommends docker.io docker-buildx docker-compose-v2 || apt-get install -y --no-install-recommends docker.io
fi

# Ensure systemd=true is enabled in /etc/wsl.conf (section-scoped under [boot])
if [ -f /etc/wsl.conf ] && awk '{ gsub(/\r$/, "") } /^[[:space:]]*\[boot\][[:space:]]*(#.*)?$/{in_boot=1;next} /^[[:space:]]*\[/{in_boot=0} in_boot && /^[[:space:]]*systemd[[:space:]]*=/{val=$0; sub(/^[[:space:]]*systemd[[:space:]]*=[[:space:]]*/, "", val); sub(/[[:space:]]*(#.*)?$/, "", val); found=(val ~ /^[Tt][Rr][Uu][Ee]$/)} END{exit !found}' /etc/wsl.conf; then
    echo "--> systemd=true is already configured under [boot] in /etc/wsl.conf."
else
    echo "--> Enabling systemd=true in /etc/wsl.conf..."
    mkdir -p /etc
    if [ ! -f /etc/wsl.conf ]; then
        printf "[boot]\nsystemd=true\n" > /etc/wsl.conf
        chmod 644 /etc/wsl.conf
    else
        WSL_CONF_TMP=$(mktemp /tmp/wsl.conf.XXXXXX)
        awk '
        BEGIN { in_boot=0; updated=0; has_boot=0 }
        {
            gsub(/\r$/, "")
            if ($0 ~ /^[[:space:]]*\[boot\][[:space:]]*(#.*)?$/) {
                has_boot=1
                in_boot=1
                print $0
                next
            }
            if ($0 ~ /^[[:space:]]*\[/) {
                if (in_boot && !updated) {
                    print "systemd=true"
                    updated=1
                }
                in_boot=0
                print $0
                next
            }
            if (in_boot && $0 ~ /^[[:space:]]*systemd[[:space:]]*=/) {
                if (!updated) {
                    print "systemd=true"
                    updated=1
                }
                next
            }
            print $0
        }
        END {
            if (!has_boot) {
                if (NR > 0) print ""
                print "[boot]"
                print "systemd=true"
            } else if (in_boot && !updated) {
                print "systemd=true"
            }
        }' /etc/wsl.conf > "$WSL_CONF_TMP"
        mv "$WSL_CONF_TMP" /etc/wsl.conf
        chmod 644 /etc/wsl.conf
    fi
fi

if command -v systemctl >/dev/null 2>&1; then
    systemctl enable docker >/dev/null 2>&1 || true
fi

# Add regular user(s) (1000 <= UID < 60000) to docker group
for u in $(awk -F: '$3 >= 1000 && $3 < 60000 {print $1}' /etc/passwd); do
    echo "--> Adding user '$u' to docker group..."
    usermod -aG docker "$u"
done

# Configure Git safe directory for seamless Windows-to-WSL mount operations
git config --system --add safe.directory '*' || true

echo "--> WSL2 toolchain pre-restart summary:"
echo "    dotnet : $(dotnet --version 2>/dev/null || echo 'not found')"
echo "    docker : $(docker --version 2>/dev/null || echo 'not found')"
echo "    ripgrep: $(rg --version 2>/dev/null | head -n 1 || echo 'not found')"
echo "    git    : $(git --version 2>/dev/null || echo 'not found')"
'@
    $distroProvisioningScript = $distroProvisioningScript.Replace("__NCF_DEFAULT_WSL_USER__", $sanitizedWslUser)

    Write-Host "Running provisioning script inside WSL2 distribution '$Distro'..." -ForegroundColor Cyan
    Invoke-WslBashScript -TargetDistro $Distro -ScriptContent $distroProvisioningScript -User "root"

    Write-Host "Terminating WSL2 distribution '$Distro' to activate systemd and default non-root user..." -ForegroundColor Cyan
    & wsl.exe --terminate $Distro
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to terminate WSL2 distribution '$Distro' (exit code $LASTEXITCODE)."
    }

    Write-Host "Waiting for systemd and Docker daemon inside WSL2 '$Distro' as default user..." -ForegroundColor Cyan
    $dockerReady = $false
    $lastDockerDiagnostic = ""
    $dockerVerifyCmd = 'if [ "$(id -u)" -ne 0 ] && [ -d /run/systemd/system ] && docker info >/dev/null 2>&1 && systemctl is-active --quiet docker; then echo "DOCKER_READY=1"; else echo "DOCKER_READY=0"; echo "SYSTEMD=$([ -d /run/systemd/system ] && echo active || echo inactive)"; echo "USER=$(id -un 2>/dev/null || echo unknown)"; echo "UID=$(id -u 2>/dev/null || echo unknown)"; echo "DOCKER_UNIT=$(systemctl is-active docker 2>&1 || true)"; docker info 2>&1 || true; exit 1; fi'
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        $prevErrorAction = $ErrorActionPreference
        $prevWslUtf8 = $env:WSL_UTF8
        try {
            $ErrorActionPreference = "Continue"
            $env:WSL_UTF8 = "1"
            $probeLines = & wsl.exe -d $Distro -- bash -lc $dockerVerifyCmd 2>&1
            $probeExit = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $prevErrorAction
            if ($null -eq $prevWslUtf8) {
                Remove-Item Env:WSL_UTF8 -ErrorAction SilentlyContinue
            } else {
                $env:WSL_UTF8 = $prevWslUtf8
            }
        }
        $probeText = (($probeLines | Out-String) -replace "`0", "").Trim()
        if ($probeExit -eq 0 -and $probeText -match "DOCKER_READY=1") {
            $dockerReady = $true
            break
        }
        $lastDockerDiagnostic = $probeText
        Start-Sleep -Seconds 1
    }

    if (-not $dockerReady) {
        throw "Docker Engine / systemd did not become ready inside WSL2 '$Distro' as default non-root user within 30s. Diagnostics: $lastDockerDiagnostic"
    }

    Write-Host "WSL2 distribution '$Distro' provisioned and Docker/systemd verified." -ForegroundColor Green
}

# -------------------------------------------------------------
# STEP 6: Prepare NightCodeForge Repository and Install Application
# -------------------------------------------------------------
Write-Host "`n[6/6] Preparing NightCodeForge repository and installing application..." -ForegroundColor Gray

# Determine repository root
$repoRoot = $null
if (Test-Path "$PSScriptRoot\NightCodeForge.slnx") {
    $repoRoot = $PSScriptRoot
    Write-Host "Detected NightCodeForge repository at current location: $repoRoot" -ForegroundColor Green
} elseif (Test-Path "$CloneDir\.git") {
    $repoRoot = $CloneDir
    Write-Host "Using existing NightCodeForge repository at: $repoRoot" -ForegroundColor Green
} else {
    if ($SkipClone) {
        Write-Error "SkipClone was specified, but NightCodeForge repository was not found at '$PSScriptRoot' or '$CloneDir'."
        exit 1
    }

    Write-Host "Cloning repository from $RepoUrl to $CloneDir..." -ForegroundColor Cyan
    $gitCmd = Get-Command "git" -ErrorAction SilentlyContinue
    if (-not $gitCmd) {
        Write-Error "Git command 'git' was not found on the Windows host. Please install Git for Windows or add it to PATH."
        exit 1
    }

    $parentDir = Split-Path -Parent $CloneDir
    if (-not (Test-Path $parentDir)) {
        New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
    }

    & git clone $RepoUrl $CloneDir
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to clone repository from $RepoUrl."
        exit $LASTEXITCODE
    }
    $repoRoot = $CloneDir
    Write-Host "Repository cloned successfully to: $repoRoot" -ForegroundColor Green
}

# 6.1 Run publish.ps1
if (-not $SkipPublish) {
    Write-Host "`nExecuting publish.ps1 (-Configuration $Configuration)..." -ForegroundColor Cyan
    $publishScript = Join-Path $repoRoot "publish.ps1"
    if (-not (Test-Path $publishScript)) {
        Write-Error "publish.ps1 not found at: $publishScript"
        exit 1
    }

    $publishParams = @{
        Configuration = $Configuration
    }
    & $publishScript @publishParams
    if ($LASTEXITCODE -ne 0) {
        Write-Error "publish.ps1 failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
} else {
    Write-Host "Skipping publish.ps1 (-SkipPublish specified)." -ForegroundColor Yellow
}

# 6.2 Run install-cli.ps1
if (-not $SkipCli) {
    Write-Host "`nExecuting install-cli.ps1 (-Configuration $Configuration)..." -ForegroundColor Cyan
    $installCliScript = Join-Path $repoRoot "install-cli.ps1"
    if (-not (Test-Path $installCliScript)) {
        Write-Error "install-cli.ps1 not found at: $installCliScript"
        exit 1
    }

    $cliParams = @{
        Configuration = $Configuration
    }
    if ($Force) {
        $cliParams["Force"] = $true
    }
    & $installCliScript @cliParams
    if ($LASTEXITCODE -ne 0) {
        Write-Error "install-cli.ps1 failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
} else {
    Write-Host "Skipping install-cli.ps1 (-SkipCli specified)." -ForegroundColor Yellow
}

Write-Host "`n==========================================================" -ForegroundColor Green
Write-Host " NightCodeForge Installation Complete!                    " -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Green
Write-Host "NightCodeForge Web and CLI are now installed and configured." -ForegroundColor Green
Write-Host "Run 'ncf --help' to verify the CLI tool or start the web server via 'ncf-web'." -ForegroundColor Cyan
