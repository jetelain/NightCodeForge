namespace NightCodeForge.Installer.Core.Services;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Models;

/// <summary>
/// Cross-platform implementation of <see cref="IEnvironmentProvisioner"/>.
/// </summary>
public sealed partial class EnvironmentProvisioner : IEnvironmentProvisioner
{
    private const string StepWsl = ProvisioningStepNames.Wsl2;
    private const string StepWslDistro = ProvisioningStepNames.Wsl2Distro;
    private const string StepHostDotNet = ProvisioningStepNames.HostDotNet;
    private const string StepToolchain = ProvisioningStepNames.SubsystemToolchain;
    private const string StepDockerEngine = ProvisioningStepNames.DockerEngine;
    private const string StepGit = ProvisioningStepNames.Git;
    private const string StepRipgrep = ProvisioningStepNames.Ripgrep;
    private const string StepDockerRuntime = ProvisioningStepNames.DockerRuntime;
    private const string WslProbeCommand =
        "if [ -f /etc/profile.d/dotnet.sh ]; then . /etc/profile.d/dotnet.sh >/dev/null 2>&1 || true; fi; " +
        "if [ -x \"$HOME/.dotnet/dotnet\" ]; then export DOTNET_ROOT=\"$HOME/.dotnet\"; export PATH=\"$HOME/.dotnet:$HOME/.dotnet/tools:$PATH\"; fi; " +
        "echo \"DOTNET=$(dotnet --list-sdks 2>/dev/null | grep -cE '" + InstallerConstants.DotNet10PlusGrepPattern + "' || true)\"; " +
        "echo \"DOCKER=$((command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1) && echo 1 || echo 0)\"; " +
        "echo \"RG=$(command -v rg >/dev/null 2>&1 && echo 1 || echo 0)\"";
    private const string WslDockerReadyMarker = "DOCKER_READY=1";
    private const string DockerModeDockerDesktopMarker = "DOCKER_MODE=docker-desktop";
    private const string DockerDesktopWslDistroMissingMarker = "could not be found in this WSL 2 distro";
    private const string DockerDesktopBrandMarker = "Docker Desktop";
    private const string DockerDesktopShimRemediationMessage =
        "Conflicting Docker Desktop WSL2 shim detected inside WSL2. NightCodeForge requires native Docker Engine (docker.io) with systemd inside WSL2. Disable Docker Desktop WSL2 integration for this distribution (or remove the /mnt/wsl/docker-desktop shim) and install/enable native Docker Engine inside WSL2.";
    internal const string WslDockerVerifyCommand =
        "DOCKER_BIN=\"$(command -v docker 2>/dev/null || true)\"; " +
        "DOCKER_REAL=\"$(readlink -f \"$DOCKER_BIN\" 2>/dev/null || echo \"$DOCKER_BIN\")\"; " +
        "IS_DOCKER_DESKTOP=0; " +
        $"case \"$DOCKER_REAL\" in {InstallerConstants.DockerDesktopWslShimPathPrefix}*) IS_DOCKER_DESKTOP=1 ;; esac; " +
        "IS_NATIVE_DOCKER=0; " +
        "if [ \"$IS_DOCKER_DESKTOP\" -eq 0 ] && { command -v dockerd >/dev/null 2>&1 || [ -f /lib/systemd/system/docker.service ] || [ -f /usr/lib/systemd/system/docker.service ] || [ -f /etc/systemd/system/docker.service ]; }; then " +
        "IS_NATIVE_DOCKER=1; " +
        "fi; " +
        "if [ \"$(id -u)\" -ne 0 ] && docker info >/dev/null 2>&1 && { [ \"$IS_NATIVE_DOCKER\" -eq 0 ] || { [ -d /run/systemd/system ] && systemctl is-active --quiet docker; }; }; then " +
        "echo \"DOCKER_READY=1\"; " +
        "else " +
        "echo \"DOCKER_READY=0\"; " +
        "echo \"DOCKER_MODE=$([ \"$IS_DOCKER_DESKTOP\" -eq 1 ] && echo docker-desktop || ([ \"$IS_NATIVE_DOCKER\" -eq 1 ] && echo native || echo unknown))\"; " +
        "echo \"SYSTEMD=$([ -d /run/systemd/system ] && echo active || echo inactive)\"; " +
        "echo \"USER=$(id -un 2>/dev/null || echo unknown)\"; " +
        "echo \"UID=$(id -u 2>/dev/null || echo unknown)\"; " +
        "echo \"DOCKER_UNIT=$(systemctl is-active docker 2>&1 || true)\"; " +
        "docker info 2>&1 || true; " +
        "exit 1; " +
        "fi";
    private const int MaxLinuxUserNameLength = 32;

    private const double ProgressWslStart = 10.0;
    private const double ProgressDistroStart = 25.0;
    private const double ProgressDistroRetry = 28.0;
    private const double ProgressHostDotNetStart = 40.0;
    private const double ProgressHostDotNetFallback = 48.0;
    private const double ProgressHostGitStart = 52.0;
    private const double ProgressMacOsGitStart = 55.0;
    private const double ProgressMacOsGitComplete = 65.0;
    private const double ProgressMacOsRipgrepStart = 75.0;
    private const double ProgressMacOsRipgrepComplete = 85.0;
    private const double ProgressToolchainStart = 60.0;
    private const double ProgressToolchainComplete = 85.0;
    private const double ProgressComplete = 100.0;

    private readonly IPlatformEnvironment _platform;
    private readonly IProcessRunner _processRunner;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _dockerReadyTimeout;
    private readonly TimeSpan _dockerPollInterval;

    public EnvironmentProvisioner(
        IPlatformEnvironment platform,
        IProcessRunner processRunner)
        : this(
            platform,
            processRunner,
            TimeProvider.System,
            TimeSpan.FromSeconds(InstallerConstants.WslDockerReadinessTimeoutSeconds),
            TimeSpan.FromMilliseconds(InstallerConstants.WslDockerReadinessPollIntervalMs))
    {
    }

    internal EnvironmentProvisioner(
        IPlatformEnvironment platform,
        IProcessRunner processRunner,
        TimeProvider timeProvider,
        TimeSpan dockerReadyTimeout,
        TimeSpan dockerPollInterval)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _dockerReadyTimeout = dockerReadyTimeout;
        _dockerPollInterval = dockerPollInterval;
    }

    public async Task<EnvironmentProbeResult> ProbeAsync(
        string wslDistroName,
        CancellationToken cancellationToken = default)
    {
        var requestedDistro = string.IsNullOrWhiteSpace(wslDistroName)
            ? InstallerConstants.DefaultWslDistro
            : wslDistroName.Trim();
        var notes = new List<string>();

        var hostDotNet10 = await ProbeSupportedDotNetSdkAsync(null, cancellationToken).ConfigureAwait(false);
        var (hostGit, hostGitVersion) = await ProbeHostGitAsync(cancellationToken).ConfigureAwait(false);
        var hostRipgrep = await ProbeSimpleSuccessAsync(InstallerConstants.RipgrepExecutable, ["--version"], cancellationToken).ConfigureAwait(false);

        if (_platform.Platform == HostPlatformType.Windows)
        {
            var (wslInstalled, distros) = await ProbeWindowsWslAsync(cancellationToken).ConfigureAwait(false);
            var resolvedDistro = ResolveWslDistroName(distros, requestedDistro);
            var distroInstalled = resolvedDistro is not null;

            var wslDotNet10 = false;
            var wslDocker = false;
            var wslRipgrep = false;

            if (wslInstalled && distroInstalled && resolvedDistro is not null)
            {
                (wslDotNet10, wslDocker, wslRipgrep) = await ProbeWslToolchainAsync(resolvedDistro, cancellationToken).ConfigureAwait(false);
            }
            else if (!wslInstalled)
            {
                notes.Add("WSL2 is not enabled or installed on this Windows host.");
            }
            else
            {
                notes.Add($"WSL2 distribution '{requestedDistro}' is not installed.");
            }

            if (!hostGit)
            {
                notes.Add(!string.IsNullOrWhiteSpace(hostGitVersion)
                    ? $"Installed Git for Windows version {hostGitVersion} is older than required minimum {InstallerConstants.MinimumRequiredGitVersion}."
                    : "Git for Windows is not installed.");
            }

            return new EnvironmentProbeResult(
                Platform: _platform.Platform,
                RuntimeIdentifier: _platform.CurrentRuntimeIdentifier,
                WslInstalled: wslInstalled,
                WslDistroInstalled: distroInstalled,
                ResolvedWslDistroName: resolvedDistro,
                HostDotNet10Installed: hostDotNet10,
                HostGitInstalled: hostGit,
                HostDockerAvailable: wslDocker,
                HostRipgrepInstalled: hostRipgrep,
                WslDotNet10Installed: wslDotNet10,
                WslDockerInstalled: wslDocker,
                WslRipgrepInstalled: wslRipgrep,
                DiagnosticNotes: notes,
                HostGitVersion: hostGitVersion);
        }

        var hostDocker = await ProbeDockerRuntimeAsync(_platform.Platform, cancellationToken).ConfigureAwait(false);
        if (!hostDocker)
        {
            notes.Add(_platform.Platform == HostPlatformType.MacOS
                ? "Container runtime is not reachable (start Docker Desktop, OrbStack, or Colima)."
                : "Container runtime (Docker or Podman) is not reachable. Enable docker.service or run: systemctl --user enable --now podman.socket");
        }

        if (!hostDotNet10)
        {
            notes.Add(".NET 10+ SDK is not installed on host (optional for ContainerSandbox; required for host ncf/ncf-bench/nightcodeassay or BareHost).");
        }

        if (!hostRipgrep)
        {
            notes.Add("ripgrep (rg) is not installed.");
        }

        if (!hostGit)
        {
            notes.Add(!string.IsNullOrWhiteSpace(hostGitVersion)
                ? $"Installed Git version {hostGitVersion} is older than required minimum {InstallerConstants.MinimumRequiredGitVersion}."
                : "git is not installed.");
        }

        return new EnvironmentProbeResult(
            Platform: _platform.Platform,
            RuntimeIdentifier: _platform.CurrentRuntimeIdentifier,
            WslInstalled: false,
            WslDistroInstalled: false,
            ResolvedWslDistroName: null,
            HostDotNet10Installed: hostDotNet10,
            HostGitInstalled: hostGit,
            HostDockerAvailable: hostDocker,
            HostRipgrepInstalled: hostRipgrep,
            WslDotNet10Installed: false,
            WslDockerInstalled: false,
            WslRipgrepInstalled: false,
            DiagnosticNotes: notes,
            HostGitVersion: hostGitVersion);
    }

    public async Task<ProvisioningReport> ProvisionAsync(
        ProvisioningOptions options,
        IProgress<InstallerProgressEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var distro = string.IsNullOrWhiteSpace(options.WslDistroName)
            ? InstallerConstants.DefaultWslDistro
            : options.WslDistroName.Trim();

        var steps = new List<ProvisioningStepResult>();
        var probe = await ProbeAsync(distro, cancellationToken).ConfigureAwait(false);

        switch (_platform.Platform)
        {
            case HostPlatformType.Windows:
                var rebootOrFailure = await ProvisionWindowsAsync(options, distro, probe, steps, progress, cancellationToken)
                    .ConfigureAwait(false);
                if (rebootOrFailure is not null)
                {
                    var postEarly = await ProbeAsync(distro, cancellationToken).ConfigureAwait(false);
                    return new ProvisioningReport(rebootOrFailure.Value, steps, postEarly);
                }

                break;

            case HostPlatformType.Linux:
                await ProvisionLinuxAsync(options, probe, steps, progress, cancellationToken).ConfigureAwait(false);
                break;

            case HostPlatformType.MacOS:
                await ProvisionMacOsAsync(options, probe, steps, progress, cancellationToken).ConfigureAwait(false);
                break;
        }

        var postProbe = await ProbeAsync(distro, cancellationToken).ConfigureAwait(false);
        var overall = DetermineOverallStatus(steps);
        return new ProvisioningReport(overall, steps, postProbe);
    }

    public static string SanitizeWslUserName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return InstallerConstants.DefaultWslUserName;
        }

        var builder = new StringBuilder(Math.Min(rawName.Length, MaxLinuxUserNameLength));
        foreach (var ch in rawName.Trim().ToLowerInvariant())
        {
            if ((ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || ch is '_' or '-')
            {
                if (builder.Length == 0 && ch is not (>= 'a' and <= 'z'))
                {
                    continue;
                }

                builder.Append(ch);
                if (builder.Length == MaxLinuxUserNameLength)
                {
                    break;
                }
            }
        }

        var sanitized = builder.ToString();
        if (string.IsNullOrEmpty(sanitized) ||
            string.Equals(sanitized, InstallerConstants.RootUserUnix, StringComparison.Ordinal) ||
            string.Equals(sanitized, InstallerConstants.NobodyUserUnix, StringComparison.Ordinal))
        {
            return InstallerConstants.DefaultWslUserName;
        }

        return sanitized;
    }

    public static string BuildLinuxToolchainScript(bool isWsl, bool skipDocker) =>
        BuildLinuxToolchainScript(isWsl, skipDocker, InstallerConstants.DefaultWslUserName, installDotNet: true);

    public static string BuildLinuxToolchainScript(bool isWsl, bool skipDocker, string defaultWslUserName) =>
        BuildLinuxToolchainScript(isWsl, skipDocker, defaultWslUserName, installDotNet: true);

    public static string BuildLinuxToolchainScript(bool isWsl, bool skipDocker, string defaultWslUserName, bool installDotNet)
    {
        if (!isWsl)
        {
            return BuildNativeLinuxMultiDistroScript(skipDocker, installDotNet);
        }

        var sanitizedDefaultWslUser = SanitizeWslUserName(defaultWslUserName);
        var sb = new StringBuilder();
        sb.Append("#!/usr/bin/env bash\n");
        sb.Append("set -euo pipefail\n\n");
        sb.Append("if ! command -v apt-get >/dev/null 2>&1; then\n");
        sb.Append("    echo \"Unsupported Linux distribution: automated toolchain provisioning requires apt-get (Ubuntu/Debian).\" >&2\n");
        sb.Append("    exit 1\n");
        sb.Append("fi\n\n");
        sb.Append("export DEBIAN_FRONTEND=noninteractive\n\n");
        sb.Append("echo \"--> Updating apt package repository...\"\n");
        sb.Append("apt-get update -y\n\n");
        sb.Append("echo \"--> Installing core dependencies (curl, ca-certificates, git, ripgrep, libicu-dev, locales)...\"\n");
        sb.Append("apt-get install -y --no-install-recommends \\\n");
        sb.Append("    ca-certificates \\\n");
        sb.Append("    curl \\\n");
        sb.Append("    gnupg \\\n");
        sb.Append("    lsb-release \\\n");
        sb.Append("    git \\\n");
        sb.Append("    build-essential \\\n");
        sb.Append("    procps \\\n");
        sb.Append("    jq \\\n");
        sb.Append("    tar \\\n");
        sb.Append("    ripgrep \\\n");
        sb.Append("    libicu-dev \\\n");
        sb.Append("    locales\n\n");
        sb.Append("echo \"--> Generating locales...\"\n");
        sb.Append("locale-gen en_US.UTF-8 || true\n");
        sb.Append("update-locale LANG=en_US.UTF-8 || true\n\n");
        sb.Append("if [ -f /etc/profile.d/dotnet.sh ]; then . /etc/profile.d/dotnet.sh >/dev/null 2>&1 || true; fi\n");
        sb.Append($"if command -v dotnet >/dev/null 2>&1 && dotnet --list-sdks 2>/dev/null | grep -qE '{InstallerConstants.DotNet10PlusGrepPattern}'; then\n");
        sb.Append("    echo \"--> .NET 10+ SDK is already installed.\"\n");
        sb.Append("else\n");
        sb.Append("    echo \"--> Installing .NET 10 SDK via apt (dotnet-sdk-10.0)...\"\n");
        sb.Append("    if ! apt-get install -y --no-install-recommends dotnet-sdk-10.0; then\n");
        sb.Append("        echo \"--> Registering Microsoft package feed...\"\n");
        sb.Append("        DISTRO_ID=$(. /etc/os-release 2>/dev/null && printf '%s' \"${ID:-ubuntu}\" || echo \"ubuntu\")\n");
        sb.Append("        DISTRO_VERSION=$(. /etc/os-release 2>/dev/null && printf '%s' \"${VERSION_ID:-}\" || true)\n");
        sb.Append("        if [ -z \"$DISTRO_VERSION\" ]; then\n");
        sb.Append("            DISTRO_VERSION=$(lsb_release -rs 2>/dev/null || echo \"24.04\")\n");
        sb.Append("        fi\n");
        sb.Append("        DEB_TMP=$(mktemp /tmp/packages-microsoft-prod.XXXXXX.deb)\n");
        sb.Append("        trap 'rm -f \"$DEB_TMP\"' EXIT\n");
        sb.Append("        curl -fsSL \"https://packages.microsoft.com/config/${DISTRO_ID}/${DISTRO_VERSION}/packages-microsoft-prod.deb\" -o \"$DEB_TMP\"\n");
        sb.Append("        dpkg -i \"$DEB_TMP\"\n");
        sb.Append("        rm -f \"$DEB_TMP\"\n");
        sb.Append("        apt-get update -y\n");
        sb.Append("        apt-get install -y --no-install-recommends dotnet-sdk-10.0\n");
        sb.Append("    fi\n");
        sb.Append("fi\n\n");
        sb.Append("cat << 'EOF' > /etc/profile.d/dotnet.sh\n");
        sb.Append("if [ -d /usr/lib/dotnet ]; then\n");
        sb.Append("    export DOTNET_ROOT=/usr/lib/dotnet\n");
        sb.Append("elif [ -d /usr/share/dotnet ]; then\n");
        sb.Append("    export DOTNET_ROOT=/usr/share/dotnet\n");
        sb.Append("elif [ -d \"$HOME/.dotnet\" ]; then\n");
        sb.Append("    export DOTNET_ROOT=\"$HOME/.dotnet\"\n");
        sb.Append("fi\n");
        sb.Append("export PATH=\"$PATH${DOTNET_ROOT:+:$DOTNET_ROOT}:$HOME/.dotnet/tools\"\n");
        sb.Append("EOF\n");
        sb.Append("chmod +x /etc/profile.d/dotnet.sh\n\n");

        if (isWsl)
        {
            sb.Append("WSL_CONF_CHANGED=0\n");
            sb.Append($"DEFAULT_WSL_USER=\"{sanitizedDefaultWslUser}\"\n");
            sb.Append("EXISTING_WSL_USER=$(awk -F: '$3 >= 1000 && $3 < 60000 {print $1; exit}' /etc/passwd)\n");
            sb.Append("if [ -z \"$EXISTING_WSL_USER\" ]; then\n");
            sb.Append("    if id -u \"$DEFAULT_WSL_USER\" >/dev/null 2>&1; then\n");
            sb.Append($"        DEFAULT_WSL_USER=\"{InstallerConstants.DefaultWslUserName}\"\n");
            sb.Append("    fi\n");
            sb.Append("    if id -u \"$DEFAULT_WSL_USER\" >/dev/null 2>&1; then\n");
            sb.Append($"        DEFAULT_WSL_USER=\"{InstallerConstants.FallbackWslUserName}\"\n");
            sb.Append("    fi\n");
            sb.Append("    echo \"--> Creating default non-root WSL user '$DEFAULT_WSL_USER'...\"\n");
            sb.Append("    useradd -m -s /bin/bash \"$DEFAULT_WSL_USER\"\n");
            sb.Append("    if getent group sudo >/dev/null 2>&1; then\n");
            sb.Append("        usermod -aG sudo \"$DEFAULT_WSL_USER\"\n");
            sb.Append("    fi\n");
            sb.Append("    EXISTING_WSL_USER=\"$DEFAULT_WSL_USER\"\n");
            sb.Append("fi\n\n");
            sb.Append("mkdir -p /etc\n");
            sb.Append("if [ -f /etc/wsl.conf ] && awk '{ gsub(/\\r$/, \"\") } /^[[:space:]]*\\[user\\][[:space:]]*(#.*)?$/{in_user=1;next} /^[[:space:]]*\\[/{in_user=0} in_user && /^[[:space:]]*default[[:space:]]*=/{val=$0; sub(/^[[:space:]]*default[[:space:]]*=[[:space:]]*/, \"\", val); sub(/[[:space:]]*(#.*)?$/, \"\", val); found=(val != \"\" && val != \"root\")} END{exit !found}' /etc/wsl.conf; then\n");
            sb.Append("    echo \"--> Default WSL user is already configured in /etc/wsl.conf.\"\n");
            sb.Append("else\n");
            sb.Append("    echo \"--> Configuring [user] default=$EXISTING_WSL_USER in /etc/wsl.conf...\"\n");
            sb.Append("    if [ ! -f /etc/wsl.conf ]; then\n");
            sb.Append("        printf \"[user]\\ndefault=%s\\n\" \"$EXISTING_WSL_USER\" > /etc/wsl.conf\n");
            sb.Append("        chmod 644 /etc/wsl.conf\n");
            sb.Append("    else\n");
            sb.Append("        WSL_CONF_TMP=$(mktemp /tmp/wsl.conf.XXXXXX)\n");
            sb.Append("        awk -v target_user=\"$EXISTING_WSL_USER\" '\n");
            sb.Append("        BEGIN { in_user=0; updated=0; has_user=0 }\n");
            sb.Append("        {\n");
            sb.Append("            gsub(/\\r$/, \"\")\n");
            sb.Append("            if ($0 ~ /^[[:space:]]*\\[user\\][[:space:]]*(#.*)?$/) {\n");
            sb.Append("                has_user=1\n");
            sb.Append("                in_user=1\n");
            sb.Append("                print $0\n");
            sb.Append("                next\n");
            sb.Append("            }\n");
            sb.Append("            if ($0 ~ /^[[:space:]]*\\[/) {\n");
            sb.Append("                if (in_user && !updated) {\n");
            sb.Append("                    print \"default=\" target_user\n");
            sb.Append("                    updated=1\n");
            sb.Append("                }\n");
            sb.Append("                in_user=0\n");
            sb.Append("                print $0\n");
            sb.Append("                next\n");
            sb.Append("            }\n");
            sb.Append("            if (in_user && $0 ~ /^[[:space:]]*default[[:space:]]*=/) {\n");
            sb.Append("                if (!updated) {\n");
            sb.Append("                    print \"default=\" target_user\n");
            sb.Append("                    updated=1\n");
            sb.Append("                }\n");
            sb.Append("                next\n");
            sb.Append("            }\n");
            sb.Append("            print $0\n");
            sb.Append("        }\n");
            sb.Append("        END {\n");
            sb.Append("            if (!has_user) {\n");
            sb.Append("                if (NR > 0) print \"\"\n");
            sb.Append("                print \"[user]\"\n");
            sb.Append("                print \"default=\" target_user\n");
            sb.Append("            } else if (in_user && !updated) {\n");
            sb.Append("                print \"default=\" target_user\n");
            sb.Append("            }\n");
            sb.Append("        }' /etc/wsl.conf > \"$WSL_CONF_TMP\"\n");
            sb.Append("        mv \"$WSL_CONF_TMP\" /etc/wsl.conf\n");
            sb.Append("        chmod 644 /etc/wsl.conf\n");
            sb.Append("    fi\n");
            sb.Append("    WSL_CONF_CHANGED=1\n");
            sb.Append("fi\n\n");
        }

        if (!skipDocker)
        {
            if (isWsl)
            {
                sb.Append("DOCKER_BIN=\"$(command -v docker 2>/dev/null || true)\"\n");
                sb.Append("if [ -n \"$DOCKER_BIN\" ]; then\n");
                sb.Append("    DOCKER_REAL=\"$(readlink -f \"$DOCKER_BIN\" 2>/dev/null || echo \"$DOCKER_BIN\")\"\n");
                sb.Append("    IS_DOCKER_DESKTOP_SHIM=0\n");
                sb.Append($"    case \"$DOCKER_REAL\" in {InstallerConstants.DockerDesktopWslShimPathPrefix}*) IS_DOCKER_DESKTOP_SHIM=1 ;; esac\n");
                sb.Append("    if [ \"$IS_DOCKER_DESKTOP_SHIM\" -eq 0 ] && ! command -v dockerd >/dev/null 2>&1 && [ ! -f /lib/systemd/system/docker.service ] && [ ! -f /usr/lib/systemd/system/docker.service ] && [ ! -f /etc/systemd/system/docker.service ]; then\n");
                sb.Append("        if [ -L \"$DOCKER_BIN\" ] || grep -qi 'docker-desktop\\|Docker Desktop' \"$DOCKER_REAL\" 2>/dev/null; then\n");
                sb.Append("            IS_DOCKER_DESKTOP_SHIM=1\n");
                sb.Append("        fi\n");
                sb.Append("    fi\n");
                sb.Append("    if [ \"$IS_DOCKER_DESKTOP_SHIM\" -eq 1 ]; then\n");
                sb.Append("        echo \"Conflicting Docker Desktop WSL2 shim detected at '$DOCKER_BIN' ('$DOCKER_REAL'). Disable Docker Desktop WSL2 integration for this distribution and install/enable native Docker Engine (docker.io) inside WSL2.\" >&2\n");
                sb.Append("        exit 1\n");
                sb.Append("    fi\n");
                sb.Append("fi\n\n");
            }

            sb.Append("if command -v docker >/dev/null 2>&1; then\n");
            sb.Append("    echo \"--> Docker is already installed.\"\n");
            sb.Append("else\n");
            sb.Append("    echo \"--> Installing Docker Engine...\"\n");
            sb.Append("    apt-get install -y --no-install-recommends docker.io docker-buildx docker-compose-v2 || apt-get install -y --no-install-recommends docker.io\n");
            sb.Append("fi\n\n");

            if (isWsl)
            {
                sb.Append("if [ -f /etc/wsl.conf ] && awk '{ gsub(/\\r$/, \"\") } /^[[:space:]]*\\[boot\\][[:space:]]*(#.*)?$/{in_boot=1;next} /^[[:space:]]*\\[/{in_boot=0} in_boot && /^[[:space:]]*systemd[[:space:]]*=/{val=$0; sub(/^[[:space:]]*systemd[[:space:]]*=[[:space:]]*/, \"\", val); sub(/[[:space:]]*(#.*)?$/, \"\", val); found=(val ~ /^[Tt][Rr][Uu][Ee]$/)} END{exit !found}' /etc/wsl.conf; then\n");
                sb.Append("    echo \"--> systemd=true is already configured under [boot] in /etc/wsl.conf.\"\n");
                sb.Append("else\n");
                sb.Append("    echo \"--> Enabling systemd=true in /etc/wsl.conf...\"\n");
                sb.Append("    mkdir -p /etc\n");
                sb.Append("    if [ ! -f /etc/wsl.conf ]; then\n");
                sb.Append("        printf \"[boot]\\nsystemd=true\\n\" > /etc/wsl.conf\n");
                sb.Append("        chmod 644 /etc/wsl.conf\n");
                sb.Append("    else\n");
                sb.Append("        WSL_CONF_TMP=$(mktemp /tmp/wsl.conf.XXXXXX)\n");
                sb.Append("        awk '\n");
                sb.Append("        BEGIN { in_boot=0; updated=0; has_boot=0 }\n");
                sb.Append("        {\n");
                sb.Append("            gsub(/\\r$/, \"\")\n");
                sb.Append("            if ($0 ~ /^[[:space:]]*\\[boot\\][[:space:]]*(#.*)?$/) {\n");
                sb.Append("                has_boot=1\n");
                sb.Append("                in_boot=1\n");
                sb.Append("                print $0\n");
                sb.Append("                next\n");
                sb.Append("            }\n");
                sb.Append("            if ($0 ~ /^[[:space:]]*\\[/) {\n");
                sb.Append("                if (in_boot && !updated) {\n");
                sb.Append("                    print \"systemd=true\"\n");
                sb.Append("                    updated=1\n");
                sb.Append("                }\n");
                sb.Append("                in_boot=0\n");
                sb.Append("                print $0\n");
                sb.Append("                next\n");
                sb.Append("            }\n");
                sb.Append("            if (in_boot && $0 ~ /^[[:space:]]*systemd[[:space:]]*=/) {\n");
                sb.Append("                if (!updated) {\n");
                sb.Append("                    print \"systemd=true\"\n");
                sb.Append("                    updated=1\n");
                sb.Append("                }\n");
                sb.Append("                next\n");
                sb.Append("            }\n");
                sb.Append("            print $0\n");
                sb.Append("        }\n");
                sb.Append("        END {\n");
                sb.Append("            if (!has_boot) {\n");
                sb.Append("                if (NR > 0) print \"\"\n");
                sb.Append("                print \"[boot]\"\n");
                sb.Append("                print \"systemd=true\"\n");
                sb.Append("            } else if (in_boot && !updated) {\n");
                sb.Append("                print \"systemd=true\"\n");
                sb.Append("            }\n");
                sb.Append("        }' /etc/wsl.conf > \"$WSL_CONF_TMP\"\n");
                sb.Append("        mv \"$WSL_CONF_TMP\" /etc/wsl.conf\n");
                sb.Append("        chmod 644 /etc/wsl.conf\n");
                sb.Append("    fi\n");
                sb.Append("    WSL_CONF_CHANGED=1\n");
                sb.Append("fi\n\n");
                sb.Append("if command -v systemctl >/dev/null 2>&1; then\n");
                sb.Append("    systemctl enable docker >/dev/null 2>&1 || true\n");
                sb.Append("fi\n\n");
            }
            else
            {
                sb.Append("if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then\n");
                sb.Append("    systemctl enable --now docker\n");
                sb.Append("else\n");
                sb.Append("    service docker status >/dev/null 2>&1 || service docker start\n");
                sb.Append("fi\n\n");
            }

            sb.Append("if getent group docker >/dev/null 2>&1; then\n");
            sb.Append("    for u in $(awk -F: '$3 >= 1000 && $3 < 60000 {print $1}' /etc/passwd); do\n");
            sb.Append("        usermod -aG docker \"$u\"\n");
            sb.Append("    done\n");
            sb.Append("fi\n\n");
        }

        if (isWsl)
        {
            if (!skipDocker)
            {
                sb.Append("if [ \"$WSL_CONF_CHANGED\" -eq 1 ] || [ ! -d /run/systemd/system ]; then\n");
                sb.Append($"    echo \"{InstallerConstants.WslRestartRequiredMarker}\"\n");
                sb.Append("else\n");
                sb.Append($"    echo \"{InstallerConstants.WslRestartNotRequiredMarker}\"\n");
                sb.Append("fi\n");
            }
            else
            {
                sb.Append("if [ \"$WSL_CONF_CHANGED\" -eq 1 ]; then\n");
                sb.Append($"    echo \"{InstallerConstants.WslRestartRequiredMarker}\"\n");
                sb.Append("else\n");
                sb.Append($"    echo \"{InstallerConstants.WslRestartNotRequiredMarker}\"\n");
                sb.Append("fi\n");
            }
        }

        return sb.ToString();
    }

    internal static string StripNullCharacters(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Replace("\uFEFF", string.Empty, StringComparison.Ordinal)
            .Replace("\uFFFD", string.Empty, StringComparison.Ordinal);
    }

    internal static string? ResolveWslDistroName(IReadOnlyList<string> installedDistros, string requestedDistro)
    {
        foreach (var candidate in installedDistros)
        {
            if (IsDockerDesktopHelperDistro(candidate))
            {
                continue;
            }

            if (string.Equals(candidate, requestedDistro, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        foreach (var candidate in installedDistros)
        {
            if (IsDockerDesktopHelperDistro(candidate))
            {
                continue;
            }

            if (candidate.StartsWith(requestedDistro, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool IsDockerDesktopHelperDistro(string distroName) =>
        string.Equals(distroName, InstallerConstants.DockerDesktopWslDistro, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(distroName, InstallerConstants.DockerDesktopDataWslDistro, StringComparison.OrdinalIgnoreCase);

    private async Task<ProvisioningStatus?> ProvisionWindowsAsync(
        ProvisioningOptions options,
        string distro,
        EnvironmentProbeResult initialProbe,
        List<ProvisioningStepResult> steps,
        IProgress<InstallerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var activeDistro = initialProbe.ResolvedWslDistroName ?? distro;
        var distroInstalled = initialProbe.WslDistroInstalled;

        if (options.ProvisionWsl)
        {
            if (!initialProbe.WslInstalled)
            {
                ReportItem(progress, StepWsl, "WSL2 not detected. Requesting elevated installation (wsl --install --no-launch)...", InstallerLogLevel.Info, ProgressWslStart, ProvisioningStatus.InProgress);
                var wslInstallResult = await _processRunner.RunAsync(
                    CreateWslRequest(["--install", "--no-launch"], useShellExecute: true, runAsAdmin: true),
                    cancellationToken).ConfigureAwait(false);

                if (wslInstallResult.ExitCode == InstallerConstants.ExitCodeRebootRequired)
                {
                    var rebootMessage = "WSL2 feature was enabled and requires a Windows reboot (exit code 3010). Please reboot and re-run the installer.";
                    RecordStep(steps, progress, StepWsl, ProvisioningStatus.RebootRequired, rebootMessage, InstallerLogLevel.Warning, ProgressComplete);
                    return ProvisioningStatus.RebootRequired;
                }

                if (wslInstallResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                {
                    var failMessage = $"WSL2 installation failed with exit code {wslInstallResult.ExitCode}. {wslInstallResult.StandardError}".Trim();
                    RecordStep(steps, progress, StepWsl, ProvisioningStatus.Failed, failMessage, InstallerLogLevel.Error, null);
                    return ProvisioningStatus.Failed;
                }

                RecordStep(steps, progress, StepWsl, ProvisioningStatus.Completed, "WSL2 installed successfully.", InstallerLogLevel.Info, ProgressWslStart);

                var (_, refreshedDistros) = await ProbeWindowsWslAsync(cancellationToken).ConfigureAwait(false);
                var resolvedAfterInstall = ResolveWslDistroName(refreshedDistros, distro);
                if (resolvedAfterInstall is not null)
                {
                    distroInstalled = true;
                    activeDistro = resolvedAfterInstall;
                }
            }
            else
            {
                RecordStep(steps, progress, StepWsl, ProvisioningStatus.Verified, "WSL2 is already installed.", InstallerLogLevel.Info, ProgressWslStart);
            }

            var setDefaultVersionResult = await _processRunner.RunAsync(
                CreateWslRequest(["--set-default-version", "2"]),
                cancellationToken).ConfigureAwait(false);
            if (setDefaultVersionResult.ExitCode != InstallerConstants.ExitCodeSuccess)
            {
                Report(
                    progress,
                    StepWsl,
                    $"Warning: 'wsl --set-default-version 2' exited with code {setDefaultVersionResult.ExitCode}.",
                    InstallerLogLevel.Warning,
                    null);
            }

            if (!distroInstalled)
            {
                ReportItem(progress, StepWslDistro, $"Installing WSL2 distribution '{distro}'...", InstallerLogLevel.Info, ProgressDistroStart, ProvisioningStatus.InProgress);
                var distroResult = await _processRunner.RunAsync(
                    CreateWslRequest(["--install", "-d", distro, "--web-download", "--no-launch"]),
                    cancellationToken).ConfigureAwait(false);

                if (distroResult.ExitCode == InstallerConstants.ExitCodeRebootRequired)
                {
                    var rebootMessage = $"WSL2 distribution '{distro}' requires a Windows reboot (exit code 3010).";
                    RecordStep(steps, progress, StepWslDistro, ProvisioningStatus.RebootRequired, rebootMessage, InstallerLogLevel.Warning, ProgressComplete);
                    return ProvisioningStatus.RebootRequired;
                }

                if (distroResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                {
                    ReportItem(progress, StepWslDistro, $"Retrying installation of '{distro}' without --web-download...", InstallerLogLevel.Warning, ProgressDistroRetry, ProvisioningStatus.InProgress);
                    distroResult = await _processRunner.RunAsync(
                        CreateWslRequest(["--install", "-d", distro, "--no-launch"]),
                        cancellationToken).ConfigureAwait(false);

                    if (distroResult.ExitCode == InstallerConstants.ExitCodeRebootRequired)
                    {
                        var rebootMessage = $"WSL2 distribution '{distro}' requires a Windows reboot (exit code 3010).";
                        RecordStep(steps, progress, StepWslDistro, ProvisioningStatus.RebootRequired, rebootMessage, InstallerLogLevel.Warning, ProgressComplete);
                        return ProvisioningStatus.RebootRequired;
                    }
                }

                if (distroResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                {
                    var failMessage = $"Failed to install WSL2 distribution '{distro}' (exit code {distroResult.ExitCode}): {distroResult.StandardError}".Trim();
                    RecordStep(steps, progress, StepWslDistro, ProvisioningStatus.Failed, failMessage, InstallerLogLevel.Error, null);
                    return ProvisioningStatus.Failed;
                }

                var alreadyVersion2 = await IsWslDistroVersion2Async(distro, cancellationToken).ConfigureAwait(false);
                if (!alreadyVersion2)
                {
                    var setDistroVersionResult = await _processRunner.RunAsync(
                        CreateWslRequest(["--set-version", distro, "2"]),
                        cancellationToken).ConfigureAwait(false);
                    if (setDistroVersionResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                    {
                        var confirmedVersion2 = await IsWslDistroVersion2Async(distro, cancellationToken).ConfigureAwait(false);
                        if (!confirmedVersion2)
                        {
                            Report(
                                progress,
                                StepWslDistro,
                                $"Warning: 'wsl --set-version {distro} 2' exited with code {setDistroVersionResult.ExitCode}.",
                                InstallerLogLevel.Warning,
                                null);
                        }
                    }
                }

                RecordStep(steps, progress, StepWslDistro, ProvisioningStatus.Completed, $"Installed WSL2 distribution '{distro}'.", InstallerLogLevel.Info, ProgressDistroStart);
                activeDistro = distro;
            }
            else
            {
                RecordStep(steps, progress, StepWslDistro, ProvisioningStatus.Verified, $"WSL2 distribution '{activeDistro}' is already installed.", InstallerLogLevel.Info, ProgressDistroStart);
            }
        }
        else
        {
            RecordStep(steps, progress, StepWsl, ProvisioningStatus.Skipped, "WSL2 provisioning skipped by options.", InstallerLogLevel.Info, null);
            RecordStep(steps, progress, StepWslDistro, ProvisioningStatus.Skipped, "WSL2 distribution provisioning skipped by options.", InstallerLogLevel.Info, null);
        }

        if (options.ProvisionHostDotNet)
        {
            if (initialProbe.HostDotNet10Installed)
            {
                RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Verified, ".NET 10+ SDK is already installed on Windows host.", InstallerLogLevel.Info, ProgressHostDotNetStart);
            }
            else
            {
                var dotNetStep = await ProvisionWindowsHostDotNet10Async(progress, cancellationToken).ConfigureAwait(false);
                RecordStep(
                    steps,
                    progress,
                    dotNetStep.StepName,
                    dotNetStep.Status,
                    dotNetStep.Message,
                    dotNetStep.Status == ProvisioningStatus.Failed ? InstallerLogLevel.Error : InstallerLogLevel.Info,
                    null);
                if (dotNetStep.Status == ProvisioningStatus.Failed)
                {
                    return ProvisioningStatus.Failed;
                }
            }
        }
        else
        {
            RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Skipped, "Host .NET 10+ SDK provisioning skipped by options.", InstallerLogLevel.Info, null);
        }

        if (options.ProvisionHostGit)
        {
            if (initialProbe.HostGitInstalled)
            {
                await EnsureWindowsGitOnPathIfFallbackAsync(cancellationToken).ConfigureAwait(false);
                RecordStep(steps, progress, StepGit, ProvisioningStatus.Verified, "Git for Windows is already installed.", InstallerLogLevel.Info, ProgressHostGitStart);
            }
            else
            {
                var gitStep = await ProvisionWindowsHostGitAsync(progress, cancellationToken).ConfigureAwait(false);
                RecordStep(
                    steps,
                    progress,
                    gitStep.StepName,
                    gitStep.Status,
                    gitStep.Message,
                    gitStep.Status == ProvisioningStatus.Failed ? InstallerLogLevel.Error : InstallerLogLevel.Info,
                    gitStep.Status == ProvisioningStatus.Failed ? null : ProgressHostGitStart);
                if (gitStep.Status == ProvisioningStatus.Failed)
                {
                    return ProvisioningStatus.Failed;
                }
            }
        }
        else
        {
            RecordStep(steps, progress, StepGit, ProvisioningStatus.Skipped, "Git for Windows provisioning skipped by options.", InstallerLogLevel.Info, null);
        }

        if (options.ProvisionLinuxOrWslToolchain)
        {
            var toolchainReady = initialProbe.WslInstalled &&
                                 initialProbe.WslDistroInstalled &&
                                 initialProbe.WslDotNet10Installed &&
                                 initialProbe.WslRipgrepInstalled;
            var dockerEnabled = !options.SkipDocker;
            var dockerReady = !dockerEnabled ||
                              (initialProbe.WslInstalled &&
                               initialProbe.WslDistroInstalled &&
                               initialProbe.WslDockerInstalled);

            if (toolchainReady)
            {
                RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Verified, $"WSL2 toolchain in '{activeDistro}' is already installed.", InstallerLogLevel.Info, ProgressToolchainStart);
            }

            if (!dockerEnabled)
            {
                RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Skipped, "Docker Engine provisioning skipped by options.", InstallerLogLevel.Info, null);
            }
            else if (dockerReady)
            {
                RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Verified, $"Docker Engine inside WSL2 '{activeDistro}' is already running.", InstallerLogLevel.Info, ProgressToolchainStart);
            }

            if (!toolchainReady || (dockerEnabled && !dockerReady))
            {
                if (!toolchainReady)
                {
                    ReportItem(progress, StepToolchain, $"Provisioning .NET 10+ toolchain, ripgrep, and dependencies inside WSL2 '{activeDistro}'...", InstallerLogLevel.Info, ProgressToolchainStart, ProvisioningStatus.InProgress);
                }
                else if (dockerEnabled && !dockerReady)
                {
                    ReportItem(progress, StepDockerEngine, $"Provisioning Docker Engine inside WSL2 '{activeDistro}'...", InstallerLogLevel.Info, ProgressToolchainStart, ProvisioningStatus.InProgress);
                }

                var defaultWslUser = SanitizeWslUserName(_platform.GetEnvironmentVariable(InstallerConstants.EnvUsernameWindows));
                var script = BuildLinuxToolchainScript(isWsl: true, skipDocker: options.SkipDocker, defaultWslUserName: defaultWslUser);
                var wslExecResult = await ExecuteWslRootBashScriptAsync(activeDistro, script, cancellationToken).ConfigureAwait(false);

                if (wslExecResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                {
                    var err = string.IsNullOrWhiteSpace(wslExecResult.StandardError) ? wslExecResult.StandardOutput : wslExecResult.StandardError;
                    var message = $"WSL2 toolchain provisioning failed (exit code {wslExecResult.ExitCode}): {err}".Trim();
                    if (!toolchainReady)
                    {
                        RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Failed, message, InstallerLogLevel.Error, null);
                    }

                    if (dockerEnabled && !dockerReady)
                    {
                        RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Failed, message, InstallerLogLevel.Error, null);
                    }

                    return ProvisioningStatus.Failed;
                }

                var wslOutput = StripNullCharacters(wslExecResult.StandardOutput);
                var restartRequired = wslOutput.Contains(InstallerConstants.WslRestartRequiredMarker, StringComparison.Ordinal) ||
                                      (dockerEnabled && !dockerReady);

                if (restartRequired)
                {
                    var restartStep = !toolchainReady ? StepToolchain : StepDockerEngine;
                    ReportItem(
                        progress,
                        restartStep,
                        $"Restarting WSL2 distribution '{activeDistro}' (wsl --terminate) to activate systemd and non-root user defaults...",
                        InstallerLogLevel.Info,
                        ProgressToolchainComplete,
                        ProvisioningStatus.InProgress);

                    var terminateResult = await _processRunner.RunAsync(
                        CreateWslRequest(["--terminate", activeDistro]),
                        cancellationToken).ConfigureAwait(false);

                    if (terminateResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                    {
                        var terminateErr = StripNullCharacters(
                            string.IsNullOrWhiteSpace(terminateResult.StandardError)
                                ? terminateResult.StandardOutput
                                : terminateResult.StandardError).Trim();
                        var terminateMessage = $"Failed to terminate WSL2 distribution '{activeDistro}' (exit code {terminateResult.ExitCode}): {terminateErr}".Trim();
                        if (!toolchainReady)
                        {
                            RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Failed, terminateMessage, InstallerLogLevel.Error, null);
                        }

                        if (dockerEnabled && !dockerReady)
                        {
                            RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Failed, terminateMessage, InstallerLogLevel.Error, null);
                        }

                        return ProvisioningStatus.Failed;
                    }

                    if (dockerEnabled && !dockerReady)
                    {
                        if (!toolchainReady)
                        {
                            RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Completed, $"Provisioned toolchain inside WSL2 '{activeDistro}'.", InstallerLogLevel.Info, ProgressToolchainComplete);
                        }

                        ReportItem(
                            progress,
                            StepDockerEngine,
                            $"Verifying Docker Engine and systemd inside WSL2 '{activeDistro}'...",
                            InstallerLogLevel.Info,
                            ProgressToolchainComplete,
                            ProvisioningStatus.InProgress);

                        var (dockerVerified, dockerDiagnostic) = await WaitForWslDockerReadyAsync(activeDistro, cancellationToken)
                            .ConfigureAwait(false);
                        if (!dockerVerified)
                        {
                            var dockerFailMessage =
                                $"Docker Engine / systemd did not become ready inside WSL2 '{activeDistro}' as the default non-root user after restart: {dockerDiagnostic}";
                            RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Failed, dockerFailMessage, InstallerLogLevel.Error, null);
                            return ProvisioningStatus.Failed;
                        }
                    }
                    else
                    {
                        var reenterResult = await _processRunner.RunAsync(
                            CreateWslRequest(["-d", activeDistro, "--exec", "id", "-un"]),
                            cancellationToken).ConfigureAwait(false);
                        if (reenterResult.ExitCode != InstallerConstants.ExitCodeSuccess)
                        {
                            Report(
                                progress,
                                StepToolchain,
                                $"Warning: Failed to re-enter WSL2 distribution '{activeDistro}' after restart (exit code {reenterResult.ExitCode}).",
                                InstallerLogLevel.Warning,
                                null);
                        }

                        if (!toolchainReady)
                        {
                            RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Completed, $"Provisioned toolchain inside WSL2 '{activeDistro}'.", InstallerLogLevel.Info, ProgressComplete);
                        }
                    }
                }
                else if (!toolchainReady)
                {
                    RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Completed, $"Provisioned toolchain inside WSL2 '{activeDistro}'.", InstallerLogLevel.Info, dockerEnabled && !dockerReady ? ProgressToolchainComplete : ProgressComplete);
                }

                if (dockerEnabled && !dockerReady)
                {
                    RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Completed, $"Provisioned Docker Engine and systemd inside WSL2 '{activeDistro}'.", InstallerLogLevel.Info, ProgressComplete);
                }
            }
        }
        else
        {
            RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Skipped, "WSL2 toolchain provisioning skipped by options.", InstallerLogLevel.Info, null);
            RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Skipped, "Docker Engine provisioning skipped by options.", InstallerLogLevel.Info, null);
        }

        return null;
    }

    private async Task<ProvisioningStepResult> ProvisionWindowsHostDotNet10Async(
        IProgress<InstallerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        ReportItem(progress, StepHostDotNet, "Installing .NET 10 SDK via winget...", InstallerLogLevel.Info, ProgressHostDotNetStart, ProvisioningStatus.InProgress);
        var wingetResult = await _processRunner.RunAsync(
            new ProcessRunRequest
            {
                FileName = InstallerConstants.WingetExecutable,
                Arguments =
                [
                    "install",
                    "--id",
                    InstallerConstants.WingetDotNet10PackageId,
                    "-e",
                    "--accept-source-agreements",
                    "--accept-package-agreements",
                    "--silent"
                ]
            },
            cancellationToken).ConfigureAwait(false);

        if (wingetResult.ExitCode == InstallerConstants.ExitCodeSuccess)
        {
            _platform.RefreshProcessPath();
            if (await ProbeSupportedDotNetSdkAsync(null, cancellationToken).ConfigureAwait(false))
            {
                return new ProvisioningStepResult(StepHostDotNet, ProvisioningStatus.Completed, "Installed .NET 10 SDK via winget.");
            }
        }

        ReportItem(progress, StepHostDotNet, "Winget unavailable or incomplete; installing .NET 10 SDK via dotnet-install.ps1...", InstallerLogLevel.Warning, ProgressHostDotNetFallback, ProvisioningStatus.InProgress);
        var installScriptCmd =
            $"$ErrorActionPreference='Stop'; " +
            $"[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12; " +
            $"$p=Join-Path $env:TEMP 'dotnet-install-{Guid.NewGuid():N}.ps1'; " +
            $"try {{ Invoke-WebRequest -Uri '{InstallerConstants.DotNetInstallScriptUrl}' -OutFile $p -UseBasicParsing; & $p -Channel {InstallerConstants.DotNet10Channel}; " +
            $"$dotnetDir=Join-Path $env:LOCALAPPDATA 'Microsoft\\dotnet'; " +
            $"if (Test-Path $dotnetDir) {{ " +
            $"$userPath=[Environment]::GetEnvironmentVariable('Path','User'); " +
            $"$parts=if($userPath){{$userPath -split ';'|Where-Object{{$_}}}}else{{@()}}; " +
            $"if(-not ($parts|Where-Object{{$_.TrimEnd('\\/') -ieq $dotnetDir.TrimEnd('\\/')}})){{ " +
            $"$newUserPath=if([string]::IsNullOrWhiteSpace($userPath)){{$dotnetDir}}else{{\"$userPath;$dotnetDir\"}}; " +
            $"[Environment]::SetEnvironmentVariable('Path',$newUserPath,'User') }}; " +
            $"if($env:Path -notlike \"*$dotnetDir*\"){{ $env:Path=\"$dotnetDir;$env:Path\" }} }} }} " +
            $"finally {{ if (Test-Path $p) {{ Remove-Item $p -Force -ErrorAction SilentlyContinue }} }}";

        var psResult = await _processRunner.RunAsync(
            new ProcessRunRequest
            {
                FileName = InstallerConstants.PowerShellExecutable,
                Arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", installScriptCmd]
            },
            cancellationToken).ConfigureAwait(false);

        if (psResult.ExitCode != InstallerConstants.ExitCodeSuccess)
        {
            return new ProvisioningStepResult(
                StepHostDotNet,
                ProvisioningStatus.Failed,
                $"Failed to install .NET 10 SDK on Windows host (exit code {psResult.ExitCode}): {psResult.StandardError}".Trim());
        }

        _platform.RefreshProcessPath();
        if (await ProbeSupportedDotNetSdkAsync(null, cancellationToken).ConfigureAwait(false))
        {
            return new ProvisioningStepResult(StepHostDotNet, ProvisioningStatus.Completed, "Installed .NET 10 SDK via dotnet-install.ps1.");
        }

        return new ProvisioningStepResult(
            StepHostDotNet,
            ProvisioningStatus.Failed,
            "dotnet-install.ps1 completed with exit code 0, but .NET 10+ SDK was not detected on PATH afterwards. Re-open setup or install .NET 10 SDK manually.");
    }

    private async Task<ProvisioningStepResult> ProvisionWindowsHostGitAsync(
        IProgress<InstallerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        ReportItem(progress, StepGit, "Installing Git for Windows via winget...", InstallerLogLevel.Info, ProgressHostGitStart, ProvisioningStatus.InProgress);
        var wingetResult = await _processRunner.RunAsync(
            new ProcessRunRequest
            {
                FileName = InstallerConstants.WingetExecutable,
                Arguments =
                [
                    "install",
                    "--id",
                    InstallerConstants.WingetGitPackageId,
                    "-e",
                    "--accept-source-agreements",
                    "--accept-package-agreements",
                    "--silent"
                ]
            },
            cancellationToken).ConfigureAwait(false);

        _platform.RefreshProcessPath();
        var pathGitVersion = await ProbeGitExecutableVersionAsync(InstallerConstants.GitExecutable, cancellationToken).ConfigureAwait(false);
        if (IsGitVersionSupported(pathGitVersion))
        {
            return new ProvisioningStepResult(StepGit, ProvisioningStatus.Completed, $"Installed Git {pathGitVersion} for Windows via winget.");
        }

        var fallbackGit = await TryFindWindowsGitFallbackAsync(cancellationToken).ConfigureAwait(false);
        if (fallbackGit is not null)
        {
            EnsureWindowsGitDirectoryOnUserPath(fallbackGit.Value.Path);
            if (IsGitVersionSupported(fallbackGit.Value.Version))
            {
                return new ProvisioningStepResult(StepGit, ProvisioningStatus.Completed, $"Installed Git {fallbackGit.Value.Version} for Windows via winget.");
            }
        }

        var detectedVersion = pathGitVersion ?? fallbackGit?.Version;
        if (detectedVersion is not null)
        {
            return new ProvisioningStepResult(
                StepGit,
                ProvisioningStatus.Failed,
                $"Installed Git for Windows version {detectedVersion} is older than required minimum {InstallerConstants.MinimumRequiredGitVersion}. Download and install Git >= {InstallerConstants.MinimumRequiredGitVersion} from {InstallerConstants.GitForWindowsDownloadUrl} and re-run setup.");
        }

        var errorDetails = string.IsNullOrWhiteSpace(wingetResult.StandardError)
            ? wingetResult.StandardOutput
            : wingetResult.StandardError;
        var detailSuffix = string.IsNullOrWhiteSpace(errorDetails) ? string.Empty : $" ({errorDetails.Trim()})";
        return new ProvisioningStepResult(
            StepGit,
            ProvisioningStatus.Failed,
            $"Git for Windows could not be installed automatically via winget (exit code {wingetResult.ExitCode}){detailSuffix}. Download and install Git for Windows from {InstallerConstants.GitForWindowsDownloadUrl} and re-run setup.");
    }

    internal static Version? ParseGitVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var match = GitVersionRegex().Match(output);
        if (!match.Success)
        {
            return null;
        }

        var major = int.Parse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        var minor = int.Parse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        var build = match.Groups[3].Success
            ? int.Parse(match.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture)
            : 0;
        return new Version(major, minor, build);
    }

    internal static bool IsGitVersionSupported(Version? version) =>
        version is not null && version >= InstallerConstants.MinimumRequiredGitVersion;

    private async Task<Version?> ProbeGitExecutableVersionAsync(string fileName, CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            new ProcessRunRequest
            {
                FileName = fileName,
                Arguments = ["--version"]
            },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != InstallerConstants.ExitCodeSuccess)
        {
            return null;
        }

        return ParseGitVersion(StripNullCharacters(result.StandardOutput));
    }

    private async Task<(bool Supported, string? Version)> ProbeHostGitAsync(CancellationToken cancellationToken)
    {
        var pathVersion = await ProbeGitExecutableVersionAsync(InstallerConstants.GitExecutable, cancellationToken).ConfigureAwait(false);
        if (pathVersion is not null)
        {
            return (IsGitVersionSupported(pathVersion), pathVersion.ToString());
        }

        var fallback = await TryFindWindowsGitFallbackAsync(cancellationToken).ConfigureAwait(false);
        if (fallback is not null)
        {
            return (IsGitVersionSupported(fallback.Value.Version), fallback.Value.Version.ToString());
        }

        return (false, null);
    }

    private async Task EnsureWindowsGitOnPathIfFallbackAsync(CancellationToken cancellationToken)
    {
        if (IsGitVersionSupported(await ProbeGitExecutableVersionAsync(InstallerConstants.GitExecutable, cancellationToken).ConfigureAwait(false)))
        {
            return;
        }

        _platform.RefreshProcessPath();
        if (IsGitVersionSupported(await ProbeGitExecutableVersionAsync(InstallerConstants.GitExecutable, cancellationToken).ConfigureAwait(false)))
        {
            return;
        }

        var fallbackGit = await TryFindWindowsGitFallbackAsync(cancellationToken).ConfigureAwait(false);
        if (fallbackGit is not null)
        {
            EnsureWindowsGitDirectoryOnUserPath(fallbackGit.Value.Path);
        }
    }

    private async Task<(string Path, Version Version)?> TryFindWindowsGitFallbackAsync(CancellationToken cancellationToken)
    {
        if (_platform.Platform != HostPlatformType.Windows)
        {
            return null;
        }

        foreach (var candidate in GetWindowsGitExecutableCandidates())
        {
            if (File.Exists(candidate))
            {
                var version = await ProbeGitExecutableVersionAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (version is not null)
                {
                    return (candidate, version);
                }
            }
        }

        return null;
    }

    private void EnsureWindowsGitDirectoryOnUserPath(string gitExecutablePath)
    {
        var gitDir = Path.GetDirectoryName(gitExecutablePath);
        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return;
        }

        var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDir));
        var current = _platform.GetUserPathVariable() ?? string.Empty;
        var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(static p => p.Trim())
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        var alreadyPresent = parts.Any(entry =>
            string.Equals(
                Path.TrimEndingDirectorySeparator(entry.Trim().Trim('"').Replace('/', '\\')),
                normalizedDir,
                StringComparison.OrdinalIgnoreCase));

        if (!alreadyPresent)
        {
            parts.Add(normalizedDir);
            _platform.SetUserPathVariable(string.Join(';', parts));
        }
    }

    private IEnumerable<string> GetWindowsGitExecutableCandidates()
    {
        var programFiles = _platform.GetEnvironmentVariable(InstallerConstants.EnvProgramFilesWindows);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, "Git", "cmd", "git.exe");
            yield return Path.Combine(programFiles, "Git", "bin", "git.exe");
        }

        var programFilesX86 = _platform.GetEnvironmentVariable(InstallerConstants.EnvProgramFilesX86Windows);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            yield return Path.Combine(programFilesX86, "Git", "cmd", "git.exe");
        }

        if (!string.IsNullOrWhiteSpace(_platform.LocalApplicationDataDirectory))
        {
            yield return Path.Combine(_platform.LocalApplicationDataDirectory, "Programs", "Git", "cmd", "git.exe");
        }
    }

    private async Task<(bool Ready, string Diagnostic)> WaitForWslDockerReadyAsync(
        string distro,
        CancellationToken cancellationToken)
    {
        var startTimestamp = _timeProvider.GetTimestamp();
        string lastDiagnostic = "Docker daemon inside WSL2 did not respond.";

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await _processRunner.RunAsync(
                CreateWslRequest(["-d", distro, "--exec", InstallerConstants.BashExecutable, "-lc", WslDockerVerifyCommand]),
                cancellationToken).ConfigureAwait(false);

            var cleanedOut = StripNullCharacters(result.StandardOutput).Trim();
            var cleanedErr = StripNullCharacters(result.StandardError).Trim();

            if (result.ExitCode == InstallerConstants.ExitCodeSuccess &&
                cleanedOut.Contains(WslDockerReadyMarker, StringComparison.Ordinal))
            {
                return (true, string.Empty);
            }

            lastDiagnostic = string.Join(
                " | ",
                new[] { cleanedOut, cleanedErr }.Where(static s => !string.IsNullOrWhiteSpace(s)));
            if (string.IsNullOrWhiteSpace(lastDiagnostic))
            {
                lastDiagnostic = $"Docker verification command exited with code {result.ExitCode}.";
            }

            if (IsDockerDesktopShimFailure(cleanedOut, cleanedErr))
            {
                return (false, $"{DockerDesktopShimRemediationMessage} ({lastDiagnostic})");
            }

            var elapsed = _timeProvider.GetElapsedTime(startTimestamp);
            if (elapsed >= _dockerReadyTimeout)
            {
                return (false, lastDiagnostic);
            }

            var remaining = _dockerReadyTimeout - elapsed;
            var delay = remaining < _dockerPollInterval ? remaining : _dockerPollInterval;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ProvisionLinuxAsync(
        ProvisioningOptions options,
        EnvironmentProbeResult probe,
        List<ProvisioningStepResult> steps,
        IProgress<InstallerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var hostDotNetNeeded = options.ProvisionHostDotNet && !probe.HostDotNet10Installed;
        var toolchainNeeded = options.ProvisionLinuxOrWslToolchain && (!probe.HostGitInstalled || !probe.HostRipgrepInstalled);
        var dockerEnabled = options.ProvisionLinuxOrWslToolchain && !options.SkipDocker;
        var dockerNeeded = dockerEnabled && !probe.HostDockerAvailable;

        if (!options.ProvisionHostDotNet)
        {
            RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Skipped, "Host .NET 10+ SDK provisioning skipped by options.", InstallerLogLevel.Info, null);
        }
        else if (!hostDotNetNeeded)
        {
            RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Verified, ".NET 10+ SDK is already installed.", InstallerLogLevel.Info, ProgressHostDotNetStart);
        }

        if (!options.ProvisionLinuxOrWslToolchain)
        {
            RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Skipped, "Linux toolchain provisioning skipped by options.", InstallerLogLevel.Info, null);
            RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Skipped, "Docker Engine provisioning skipped by options.", InstallerLogLevel.Info, null);
        }
        else
        {
            if (!toolchainNeeded)
            {
                RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Verified, "Linux toolchain (git, ripgrep, core tools) is already installed.", InstallerLogLevel.Info, ProgressToolchainStart);
            }

            if (!dockerEnabled)
            {
                RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Skipped, "Docker Engine provisioning skipped by options.", InstallerLogLevel.Info, null);
            }
            else if (!dockerNeeded)
            {
                RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Verified, "Docker Engine is already running.", InstallerLogLevel.Info, ProgressToolchainStart);
            }
        }

        if (!hostDotNetNeeded && !toolchainNeeded && !dockerNeeded)
        {
            return;
        }

        if (hostDotNetNeeded)
        {
            ReportItem(progress, StepHostDotNet, "Provisioning .NET 10 SDK on Linux...", InstallerLogLevel.Info, ProgressHostDotNetStart, ProvisioningStatus.InProgress);
        }
        else if (toolchainNeeded)
        {
            ReportItem(progress, StepToolchain, "Provisioning Linux toolchain (ripgrep, git, ICU, locales)...", InstallerLogLevel.Info, ProgressToolchainStart, ProvisioningStatus.InProgress);
        }
        else if (dockerNeeded)
        {
            ReportItem(progress, StepDockerEngine, "Provisioning Docker Engine on Linux...", InstallerLogLevel.Info, ProgressToolchainStart, ProvisioningStatus.InProgress);
        }

        var script = BuildLinuxToolchainScript(
            isWsl: false,
            skipDocker: !dockerEnabled,
            defaultWslUserName: InstallerConstants.DefaultWslUserName,
            installDotNet: options.ProvisionHostDotNet);
        var tempScript = Path.Combine(Path.GetTempPath(), $"ncf-provision-{Guid.NewGuid():N}.sh");

        try
        {
            await File.WriteAllTextAsync(tempScript, script.Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);

            var request = BuildLinuxElevatedScriptRequest(tempScript);
            var result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != InstallerConstants.ExitCodeSuccess)
            {
                var err = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
                var message = $"Linux toolchain provisioning failed: {err}".Trim();
                if (hostDotNetNeeded)
                {
                    RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Failed, message, InstallerLogLevel.Error, null);
                }

                if (toolchainNeeded)
                {
                    RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Failed, message, InstallerLogLevel.Error, null);
                }

                if (dockerNeeded)
                {
                    RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Failed, message, InstallerLogLevel.Error, null);
                }

                return;
            }

            if (hostDotNetNeeded)
            {
                RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Completed, ".NET 10 SDK provisioned on Linux.", InstallerLogLevel.Info, ProgressToolchainStart);
            }

            if (toolchainNeeded)
            {
                ReportItem(progress, StepToolchain, "Verifying Linux toolchain (ripgrep, git, ICU, locales)...", InstallerLogLevel.Info, ProgressToolchainStart, ProvisioningStatus.InProgress);
                if (!probe.HostGitInstalled)
                {
                    var (postGitSupported, postGitVersion) = await ProbeHostGitAsync(cancellationToken).ConfigureAwait(false);
                    if (!postGitSupported && !string.IsNullOrWhiteSpace(postGitVersion))
                    {
                        RecordStep(
                            steps,
                            progress,
                            StepToolchain,
                            ProvisioningStatus.Failed,
                            $"Installed Git version {postGitVersion} is older than required minimum {InstallerConstants.MinimumRequiredGitVersion}. Upgrade Git to >= {InstallerConstants.MinimumRequiredGitVersion} and re-run setup.",
                            InstallerLogLevel.Error,
                            null);
                    }
                    else
                    {
                        RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Completed, "Linux toolchain provisioned successfully.", InstallerLogLevel.Info, dockerNeeded ? ProgressToolchainComplete : ProgressComplete);
                    }
                }
                else
                {
                    RecordStep(steps, progress, StepToolchain, ProvisioningStatus.Completed, "Linux toolchain provisioned successfully.", InstallerLogLevel.Info, dockerNeeded ? ProgressToolchainComplete : ProgressComplete);
                }
            }

            if (dockerNeeded)
            {
                ReportItem(progress, StepDockerEngine, "Verifying Docker Engine on Linux...", InstallerLogLevel.Info, ProgressToolchainComplete, ProvisioningStatus.InProgress);
                RecordStep(steps, progress, StepDockerEngine, ProvisioningStatus.Completed, "Docker Engine provisioned successfully.", InstallerLogLevel.Info, ProgressComplete);
            }
        }
        finally
        {
            if (File.Exists(tempScript))
            {
                File.Delete(tempScript);
            }
        }
    }

    private ProcessRunRequest BuildLinuxElevatedScriptRequest(string tempScriptPath)
    {
        var isRoot = string.Equals(
            _platform.GetEnvironmentVariable(InstallerConstants.EnvUserUnix),
            InstallerConstants.RootUserUnix,
            StringComparison.OrdinalIgnoreCase);
        if (isRoot)
        {
            return new ProcessRunRequest { FileName = InstallerConstants.ShExecutable, Arguments = [tempScriptPath] };
        }

        var hasGuiSession = !string.IsNullOrWhiteSpace(_platform.GetEnvironmentVariable(InstallerConstants.EnvDisplayUnix)) ||
                            !string.IsNullOrWhiteSpace(_platform.GetEnvironmentVariable(InstallerConstants.EnvWaylandDisplayUnix));
        if (hasGuiSession && _platform.IsCommandOnPath(InstallerConstants.PkexecExecutable))
        {
            return new ProcessRunRequest
            {
                FileName = InstallerConstants.PkexecExecutable,
                Arguments = [InstallerConstants.ShExecutable, tempScriptPath]
            };
        }

        return new ProcessRunRequest
        {
            FileName = InstallerConstants.SudoExecutable,
            Arguments = ["-n", InstallerConstants.ShExecutable, tempScriptPath]
        };
    }

    private async Task ProvisionMacOsAsync(
        ProvisioningOptions options,
        EnvironmentProbeResult probe,
        List<ProvisioningStepResult> steps,
        IProgress<InstallerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        if (!options.ProvisionHostDotNet)
        {
            RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Skipped, "Host .NET 10+ SDK check skipped by options.", InstallerLogLevel.Info, null);
        }
        else if (probe.HostDotNet10Installed)
        {
            RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Verified, ".NET 10+ SDK is installed on macOS host.", InstallerLogLevel.Info, ProgressHostDotNetStart);
        }
        else
        {
            RecordStep(steps, progress, StepHostDotNet, ProvisioningStatus.Failed, "Missing macOS prerequisite: .NET 10+ SDK.", InstallerLogLevel.Error, null);
        }

        if (!options.ProvisionLinuxOrWslToolchain)
        {
            RecordStep(steps, progress, StepGit, ProvisioningStatus.Skipped, "Git check skipped by options.", InstallerLogLevel.Info, null);
            RecordStep(steps, progress, StepRipgrep, ProvisioningStatus.Skipped, "ripgrep check skipped by options.", InstallerLogLevel.Info, null);
            RecordStep(steps, progress, StepDockerRuntime, ProvisioningStatus.Skipped, "Docker runtime check skipped by options.", InstallerLogLevel.Info, null);
            return;
        }

        await VerifyOrBrewInstallMacToolAsync(
            StepGit,
            InstallerConstants.GitExecutable,
            InstallerConstants.GitExecutable,
            probe.HostGitInstalled,
            ProgressMacOsGitStart,
            ProgressMacOsGitComplete,
            steps,
            progress,
            cancellationToken).ConfigureAwait(false);

        await VerifyOrBrewInstallMacToolAsync(
            StepRipgrep,
            InstallerConstants.BrewRipgrepPackage,
            InstallerConstants.RipgrepExecutable,
            probe.HostRipgrepInstalled,
            ProgressMacOsRipgrepStart,
            ProgressMacOsRipgrepComplete,
            steps,
            progress,
            cancellationToken).ConfigureAwait(false);

        if (options.SkipDocker)
        {
            RecordStep(steps, progress, StepDockerRuntime, ProvisioningStatus.Skipped, "Docker runtime check skipped by options.", InstallerLogLevel.Info, null);
        }
        else if (probe.HostDockerAvailable)
        {
            RecordStep(steps, progress, StepDockerRuntime, ProvisioningStatus.Verified, "Docker runtime is running on macOS host.", InstallerLogLevel.Info, ProgressComplete);
        }
        else
        {
            RecordStep(steps, progress, StepDockerRuntime, ProvisioningStatus.Failed, "Missing macOS prerequisite: Docker runtime (Docker Desktop, Colima, or OrbStack).", InstallerLogLevel.Error, null);
        }
    }

    private async Task VerifyOrBrewInstallMacToolAsync(
        string stepName,
        string brewPackage,
        string binaryName,
        bool alreadyInstalled,
        double startProgressPercent,
        double completedProgressPercent,
        List<ProvisioningStepResult> steps,
        IProgress<InstallerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        if (alreadyInstalled)
        {
            RecordStep(steps, progress, stepName, ProvisioningStatus.Verified, $"{stepName} is already installed.", InstallerLogLevel.Info, completedProgressPercent);
            return;
        }

        if (!_platform.IsCommandOnPath(InstallerConstants.BrewExecutable))
        {
            var hint = string.Equals(binaryName, InstallerConstants.GitExecutable, StringComparison.Ordinal)
                ? "Install Xcode Command Line Tools ('xcode-select --install') or Homebrew (https://brew.sh) and re-run setup."
                : $"Install Homebrew (https://brew.sh) and run 'brew install {brewPackage}', then re-run setup.";
            RecordStep(steps, progress, stepName, ProvisioningStatus.Failed, $"Missing macOS prerequisite: {stepName}. {hint}", InstallerLogLevel.Error, null);
            return;
        }

        ReportItem(progress, stepName, $"Installing {brewPackage} via Homebrew...", InstallerLogLevel.Info, startProgressPercent, ProvisioningStatus.InProgress);
        var brewResult = await _processRunner.RunAsync(
            new ProcessRunRequest { FileName = InstallerConstants.BrewExecutable, Arguments = ["install", brewPackage] },
            cancellationToken).ConfigureAwait(false);

        if (brewResult.ExitCode != InstallerConstants.ExitCodeSuccess)
        {
            Report(progress, stepName, $"Warning: 'brew install {brewPackage}' exited with code {brewResult.ExitCode}: {brewResult.StandardError}".Trim(), InstallerLogLevel.Warning, null);
        }

        if (string.Equals(binaryName, InstallerConstants.GitExecutable, StringComparison.Ordinal))
        {
            var gitVersion = await ProbeGitExecutableVersionAsync(binaryName, cancellationToken).ConfigureAwait(false);
            if (IsGitVersionSupported(gitVersion))
            {
                RecordStep(steps, progress, stepName, ProvisioningStatus.Completed, $"Installed {stepName} {gitVersion} via Homebrew.", InstallerLogLevel.Info, completedProgressPercent);
            }
            else if (gitVersion is not null)
            {
                RecordStep(steps, progress, stepName, ProvisioningStatus.Failed, $"Installed Git version {gitVersion} is older than required minimum {InstallerConstants.MinimumRequiredGitVersion}.", InstallerLogLevel.Error, null);
            }
            else
            {
                RecordStep(steps, progress, stepName, ProvisioningStatus.Failed, $"Missing macOS prerequisite: {stepName}.", InstallerLogLevel.Error, null);
            }

            return;
        }

        var installedNow = await ProbeSimpleSuccessAsync(binaryName, ["--version"], cancellationToken).ConfigureAwait(false);
        if (installedNow)
        {
            RecordStep(steps, progress, stepName, ProvisioningStatus.Completed, $"Installed {stepName} via Homebrew.", InstallerLogLevel.Info, completedProgressPercent);
        }
        else
        {
            RecordStep(steps, progress, stepName, ProvisioningStatus.Failed, $"Missing macOS prerequisite: {stepName}.", InstallerLogLevel.Error, null);
        }
    }

    private async Task<ProcessExecutionResult> ExecuteWslRootBashScriptAsync(
        string distro,
        string scriptContent,
        CancellationToken cancellationToken)
    {
        var tempScript = Path.Combine(Path.GetTempPath(), $"ncf-wsl-provision-{Guid.NewGuid():N}.sh");
        try
        {
            var normalized = scriptContent.Replace("\r\n", "\n", StringComparison.Ordinal);
            await File.WriteAllTextAsync(tempScript, normalized, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

            var forwardPath = tempScript.Replace('\\', '/');
            var pathResult = await _processRunner.RunAsync(
                CreateWslRequest(["-d", distro, "-u", InstallerConstants.RootUserUnix, "--exec", "wslpath", "-u", forwardPath]),
                cancellationToken).ConfigureAwait(false);

            if (pathResult.ExitCode != InstallerConstants.ExitCodeSuccess)
            {
                return pathResult;
            }

            var wslPath = StripNullCharacters(pathResult.StandardOutput).Trim();
            return await _processRunner.RunAsync(
                CreateWslRequest(["-d", distro, "-u", InstallerConstants.RootUserUnix, "--exec", InstallerConstants.BashExecutable, wslPath]),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempScript))
            {
                File.Delete(tempScript);
            }
        }
    }

    private async Task<(bool WslInstalled, List<string> Distros)> ProbeWindowsWslAsync(CancellationToken cancellationToken)
    {
        var statusResult = await _processRunner.RunAsync(
            CreateWslRequest(["--status"]),
            cancellationToken).ConfigureAwait(false);

        var statusOutput = StripNullCharacters(statusResult.StandardOutput + statusResult.StandardError);
        var wslInstalled = statusResult.ExitCode == InstallerConstants.ExitCodeSuccess ||
                           statusOutput.Contains("Default Version", StringComparison.OrdinalIgnoreCase) ||
                           statusOutput.Contains("Version par d", StringComparison.OrdinalIgnoreCase);

        if (!wslInstalled)
        {
            var verboseResult = await _processRunner.RunAsync(
                CreateWslRequest(["--list", "--verbose"]),
                cancellationToken).ConfigureAwait(false);
            var verboseOutput = StripNullCharacters(verboseResult.StandardOutput + verboseResult.StandardError);
            wslInstalled = verboseResult.ExitCode == InstallerConstants.ExitCodeSuccess ||
                           (verboseOutput.Contains("NAME", StringComparison.OrdinalIgnoreCase) &&
                            verboseOutput.Contains("VERSION", StringComparison.OrdinalIgnoreCase));
        }

        if (!wslInstalled)
        {
            return (false, []);
        }

        var listResult = await _processRunner.RunAsync(
            CreateWslRequest(["-l", "-q"]),
            cancellationToken).ConfigureAwait(false);

        var distros = new List<string>();
        if (listResult.ExitCode == InstallerConstants.ExitCodeSuccess)
        {
            var cleaned = StripNullCharacters(listResult.StandardOutput);
            foreach (var rawLine in cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (!string.IsNullOrWhiteSpace(line) && !IsDockerDesktopHelperDistro(line))
                {
                    distros.Add(line);
                }
            }
        }

        return (true, distros);
    }

    private async Task<(bool DotNet10, bool Docker, bool Ripgrep)> ProbeWslToolchainAsync(
        string distro,
        CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            CreateWslRequest(["-d", distro, "--exec", InstallerConstants.BashExecutable, "-lc", WslProbeCommand]),
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != InstallerConstants.ExitCodeSuccess)
        {
            return (false, false, false);
        }

        var cleaned = StripNullCharacters(result.StandardOutput);
        var hasDotNet = DotNetCountRegex().Match(cleaned) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var count) && count > 0;
        var hasDocker = cleaned.Contains("DOCKER=1", StringComparison.Ordinal);
        var hasRipgrep = cleaned.Contains("RG=1", StringComparison.Ordinal);
        return (hasDotNet, hasDocker, hasRipgrep);
    }

    internal static bool HasSupportedDotNetSdk(string listSdksOutput)
    {
        if (string.IsNullOrWhiteSpace(listSdksOutput))
        {
            return false;
        }

        foreach (var rawLine in listSdksOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var match = DotNetSdkVersionLineRegex().Match(rawLine);
            if (match.Success &&
                int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major) &&
                major >= InstallerConstants.MinimumDotNetSdkMajorVersion)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> ProbeSupportedDotNetSdkAsync(string? workingDirectory, CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            new ProcessRunRequest
            {
                FileName = InstallerConstants.DotNetExecutable,
                Arguments = ["--list-sdks"],
                WorkingDirectory = workingDirectory
            },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != InstallerConstants.ExitCodeSuccess)
        {
            return false;
        }

        return HasSupportedDotNetSdk(result.StandardOutput);
    }

    private async Task<bool> ProbeDockerRuntimeAsync(HostPlatformType platform, CancellationToken cancellationToken)
    {
        if (await ProbeSimpleSuccessAsync(InstallerConstants.DockerExecutable, ["info"], cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (platform == HostPlatformType.Linux)
        {
            if (await ProbeSimpleSuccessAsync(InstallerConstants.PodmanExecutable, ["info"], cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        if (platform == HostPlatformType.MacOS)
        {
            if (await ProbeSimpleSuccessAsync(InstallerConstants.ColimaExecutable, ["status"], cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (await ProbeSimpleSuccessAsync(InstallerConstants.OrbExecutable, ["status"], cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    internal static string BuildNativeLinuxMultiDistroScript(bool skipDocker, bool installDotNet)
    {
        var sb = new StringBuilder();
        sb.Append("#!/usr/bin/env sh\n");
        sb.Append("set -eu\n\n");
        sb.Append("detect_pkg_mgr() {\n");
        sb.Append("    if [ -f /etc/os-release ]; then\n");
        sb.Append("        . /etc/os-release\n");
        sb.Append("        case \"${ID:-}\" in\n");
        sb.Append("            nixos|silverblue|bazzite|kinoite|sericea|aurora|bluefin)\n");
        sb.Append("                echo \"immutable\"; return 0 ;;\n");
        sb.Append("        esac\n");
        sb.Append("    fi\n");
        sb.Append("    if [ -f /run/ostree-booted ]; then\n");
        sb.Append("        echo \"immutable\"; return 0\n");
        sb.Append("    fi\n");
        sb.Append("    if command -v apt-get >/dev/null 2>&1; then echo \"apt-get\"\n");
        sb.Append("    elif command -v dnf >/dev/null 2>&1; then echo \"dnf\"\n");
        sb.Append("    elif command -v pacman >/dev/null 2>&1; then echo \"pacman\"\n");
        sb.Append("    elif command -v zypper >/dev/null 2>&1; then echo \"zypper\"\n");
        sb.Append("    elif command -v apk >/dev/null 2>&1; then echo \"apk\"\n");
        sb.Append("    else echo \"unknown\"\n");
        sb.Append("    fi\n");
        sb.Append("}\n\n");
        sb.Append("has_container_cli() {\n");
        sb.Append("    command -v docker >/dev/null 2>&1 || command -v podman >/dev/null 2>&1\n");
        sb.Append("}\n\n");
        sb.Append("PKG_MGR=\"$(detect_pkg_mgr)\"\n");
        sb.Append("echo \"--> Detected Linux package manager: ${PKG_MGR}\"\n\n");
        sb.Append("if [ \"$PKG_MGR\" = \"immutable\" ] || [ \"$PKG_MGR\" = \"unknown\" ]; then\n");
        sb.Append("    if command -v git >/dev/null 2>&1 && command -v rg >/dev/null 2>&1 && has_container_cli; then\n");
        sb.Append("        echo \"--> Immutable or unsupported distro detected, but git, ripgrep, and a container runtime (docker/podman) are already available on PATH.\"\n");
        sb.Append("        exit 0\n");
        sb.Append("    fi\n");
        sb.Append("    echo \"Manual provisioning required for this Linux distribution (e.g. NixOS, Fedora Silverblue, Bazzite).\" >&2\n");
        sb.Append("    echo \"Install git, ripgrep (rg), curl, ca-certificates, and either docker or podman (with rootless socket enabled via 'systemctl --user enable --now podman.socket').\" >&2\n");
        sb.Append("    exit 1\n");
        sb.Append("fi\n\n");

        sb.Append("case \"$PKG_MGR\" in\n");
        sb.Append("    apt-get)\n");
        sb.Append("        export DEBIAN_FRONTEND=noninteractive\n");
        sb.Append("        apt-get update -y\n");
        sb.Append("        apt-get install -y --no-install-recommends ca-certificates curl git ripgrep tar jq procps\n");
        sb.Append("        ;;\n");
        sb.Append("    dnf)\n");
        sb.Append("        dnf install -y ca-certificates curl git ripgrep tar jq procps-ng\n");
        sb.Append("        ;;\n");
        sb.Append("    pacman)\n");
        sb.Append("        pacman -Sy --noconfirm --needed ca-certificates curl git ripgrep tar jq procps-ng\n");
        sb.Append("        ;;\n");
        sb.Append("    zypper)\n");
        sb.Append("        zypper --non-interactive install ca-certificates curl git ripgrep tar jq procps\n");
        sb.Append("        ;;\n");
        sb.Append("    apk)\n");
        sb.Append("        apk add --no-cache ca-certificates curl git ripgrep tar jq procps bash\n");
        sb.Append("        ;;\n");
        sb.Append("esac\n\n");

        if (installDotNet)
        {
            var microsoftDebUrl = string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                InstallerConstants.MicrosoftPackagesConfigDebUrlFormat,
                "${DISTRO_ID}",
                "${DISTRO_VERSION}");

            sb.Append("install_dotnet_via_script() {\n");
            sb.Append("    echo \"--> Falling back to Microsoft dotnet-install.sh (channel " + InstallerConstants.DotNet10Channel + ")...\"\n");
            sb.Append("    DOTNET_SCRIPT_TMP=$(mktemp /tmp/dotnet-install.XXXXXX.sh)\n");
            sb.Append($"    if curl -fsSL \"{InstallerConstants.DotNetInstallUnixScriptUrl}\" -o \"$DOTNET_SCRIPT_TMP\"; then\n");
            sb.Append("        if command -v bash >/dev/null 2>&1; then\n");
            sb.Append($"            if bash \"$DOTNET_SCRIPT_TMP\" --channel {InstallerConstants.DotNet10Channel} --install-dir /usr/share/dotnet; then\n");
            sb.Append("                rm -f \"$DOTNET_SCRIPT_TMP\"\n");
            sb.Append("            else\n");
            sb.Append("                rm -f \"$DOTNET_SCRIPT_TMP\"\n");
            sb.Append("                return 1\n");
            sb.Append("            fi\n");
            sb.Append("        else\n");
            sb.Append($"            if sh \"$DOTNET_SCRIPT_TMP\" --channel {InstallerConstants.DotNet10Channel} --install-dir /usr/share/dotnet; then\n");
            sb.Append("                rm -f \"$DOTNET_SCRIPT_TMP\"\n");
            sb.Append("            else\n");
            sb.Append("                rm -f \"$DOTNET_SCRIPT_TMP\"\n");
            sb.Append("                return 1\n");
            sb.Append("            fi\n");
            sb.Append("        fi\n");
            sb.Append("        ln -sf /usr/share/dotnet/dotnet /usr/bin/dotnet\n");
            sb.Append("    else\n");
            sb.Append("        rm -f \"$DOTNET_SCRIPT_TMP\"\n");
            sb.Append("        echo \"Failed to download dotnet-install.sh.\" >&2\n");
            sb.Append("        return 1\n");
            sb.Append("    fi\n");
            sb.Append("}\n\n");
            sb.Append($"if command -v dotnet >/dev/null 2>&1 && dotnet --list-sdks 2>/dev/null | grep -qE '{InstallerConstants.DotNet10PlusGrepPattern}'; then\n");
            sb.Append("    echo \"--> .NET 10+ SDK is already installed.\"\n");
            sb.Append("else\n");
            sb.Append("    echo \"--> Installing optional host .NET 10 SDK...\"\n");
            sb.Append("    case \"$PKG_MGR\" in\n");
            sb.Append("        apt-get)\n");
            sb.Append("            if ! apt-get install -y --no-install-recommends dotnet-sdk-10.0; then\n");
            sb.Append("                echo \"--> Registering Microsoft package feed...\"\n");
            sb.Append("                DISTRO_ID=$([ -f /etc/os-release ] && . /etc/os-release 2>/dev/null && printf '%s' \"${ID:-ubuntu}\" || echo \"ubuntu\")\n");
            sb.Append("                DISTRO_VERSION=$([ -f /etc/os-release ] && . /etc/os-release 2>/dev/null && printf '%s' \"${VERSION_ID:-}\" || true)\n");
            sb.Append("                if [ -z \"$DISTRO_VERSION\" ] && command -v lsb_release >/dev/null 2>&1; then\n");
            sb.Append("                    DISTRO_VERSION=$(lsb_release -rs 2>/dev/null || true)\n");
            sb.Append("                fi\n");
            sb.Append("                if [ -z \"$DISTRO_VERSION\" ]; then\n");
            sb.Append($"                    DISTRO_VERSION=\"{InstallerConstants.DefaultUbuntuFallbackVersion}\"\n");
            sb.Append("                fi\n");
            sb.Append("                DEB_TMP=$(mktemp /tmp/packages-microsoft-prod.XXXXXX.deb)\n");
            sb.Append($"                if curl -fsSL \"{microsoftDebUrl}\" -o \"$DEB_TMP\" && dpkg -i \"$DEB_TMP\"; then\n");
            sb.Append("                    rm -f \"$DEB_TMP\"\n");
            sb.Append("                    if apt-get update -y && apt-get install -y --no-install-recommends dotnet-sdk-10.0; then\n");
            sb.Append("                        :\n");
            sb.Append("                    else\n");
            sb.Append("                        install_dotnet_via_script\n");
            sb.Append("                    fi\n");
            sb.Append("                else\n");
            sb.Append("                    rm -f \"$DEB_TMP\"\n");
            sb.Append("                    install_dotnet_via_script\n");
            sb.Append("                fi\n");
            sb.Append("            fi\n");
            sb.Append("            ;;\n");
            sb.Append("        dnf) dnf install -y dotnet-sdk-10.0 ;;\n");
            sb.Append("        pacman) pacman -S --noconfirm --needed dotnet-sdk ;;\n");
            sb.Append("        zypper)\n");
            sb.Append("            if ! zypper --non-interactive install dotnet-sdk-10.0; then\n");
            sb.Append("                install_dotnet_via_script\n");
            sb.Append("            fi\n");
            sb.Append("            ;;\n");
            sb.Append("        apk) apk add --no-cache dotnet10-sdk ;;\n");
            sb.Append("    esac\n");
            sb.Append("fi\n\n");
        }
        else
        {
            sb.Append("echo \"--> Skipping host .NET 10 SDK installation (ContainerSandbox uses self-contained stack images).\"\n\n");
        }

        if (!skipDocker)
        {
            sb.Append("if has_container_cli; then\n");
            sb.Append("    if command -v podman >/dev/null 2>&1 && ! command -v docker >/dev/null 2>&1; then\n");
            sb.Append("        echo \"--> Podman detected; keeping Podman as container runtime (enable socket with: systemctl --user enable --now podman.socket).\"\n");
            sb.Append("    else\n");
            sb.Append("        echo \"--> Container runtime CLI (docker/podman) is already installed.\"\n");
            sb.Append("    fi\n");
            sb.Append("else\n");
            sb.Append("    echo \"--> Installing container runtime...\"\n");
            sb.Append("    case \"$PKG_MGR\" in\n");
            sb.Append("        apt-get) apt-get install -y --no-install-recommends docker.io ;;\n");
            sb.Append("        dnf) dnf install -y podman ;;\n");
            sb.Append("        pacman) pacman -S --noconfirm --needed docker ;;\n");
            sb.Append("        zypper) zypper --non-interactive install docker ;;\n");
            sb.Append("        apk) apk add --no-cache docker ;;\n");
            sb.Append("    esac\n");
            sb.Append("fi\n\n");
            sb.Append("if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then\n");
            sb.Append("    if command -v docker >/dev/null 2>&1 && systemctl list-unit-files docker.service >/dev/null 2>&1; then\n");
            sb.Append("        systemctl enable --now docker\n");
            sb.Append("    elif command -v podman >/dev/null 2>&1; then\n");
            sb.Append("        echo \"--> For rootless Podman, run as your user: systemctl --user enable --now podman.socket\"\n");
            sb.Append("    fi\n");
            sb.Append("fi\n");
        }

        return sb.ToString();
    }

    private async Task<bool> ProbeSimpleSuccessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            new ProcessRunRequest
            {
                FileName = fileName,
                Arguments = arguments
            },
            cancellationToken).ConfigureAwait(false);

        return result.ExitCode == InstallerConstants.ExitCodeSuccess;
    }

    private static ProvisioningStatus DetermineOverallStatus(IReadOnlyList<ProvisioningStepResult> steps)
    {
        if (steps.Any(s => s.Status == ProvisioningStatus.RebootRequired))
        {
            return ProvisioningStatus.RebootRequired;
        }

        if (steps.Any(s => s.Status == ProvisioningStatus.Failed))
        {
            return ProvisioningStatus.Failed;
        }

        if (steps.Any(s => s.Status == ProvisioningStatus.Completed))
        {
            return ProvisioningStatus.Completed;
        }

        return steps.Any(s => s.Status == ProvisioningStatus.Verified)
            ? ProvisioningStatus.Verified
            : ProvisioningStatus.Skipped;
    }

    private static ProcessRunRequest CreateWslRequest(
        IReadOnlyList<string> arguments,
        bool useShellExecute = false,
        bool runAsAdmin = false) =>
        new()
        {
            FileName = InstallerConstants.WslExecutable,
            Arguments = arguments,
            UseShellExecute = useShellExecute,
            RunAsAdmin = runAsAdmin,
            EnvironmentVariables = useShellExecute || runAsAdmin
                ? null
                : new Dictionary<string, string> { [InstallerConstants.WslUtf8EnvVar] = "1" }
        };

    private static void RecordStep(
        List<ProvisioningStepResult> steps,
        IProgress<InstallerProgressEvent>? progress,
        string stepName,
        ProvisioningStatus status,
        string message,
        InstallerLogLevel level,
        double? percent)
    {
        steps.Add(new ProvisioningStepResult(stepName, status, message));
        ReportItem(progress, stepName, message, level, percent, status);
    }

    private static void ReportItem(
        IProgress<InstallerProgressEvent>? progress,
        string stepName,
        string message,
        InstallerLogLevel level,
        double? percent,
        ProvisioningStatus itemStatus)
    {
        progress?.Report(new InstallerProgressEvent(stepName, message, level, percent, stepName, itemStatus));
    }

    private static void Report(
        IProgress<InstallerProgressEvent>? progress,
        string step,
        string message,
        InstallerLogLevel level,
        double? percent)
    {
        progress?.Report(new InstallerProgressEvent(step, message, level, percent));
    }

    internal static bool IsWslDistroVersion2(string listVerboseOutput, string distroName)
    {
        if (string.IsNullOrWhiteSpace(listVerboseOutput) || string.IsNullOrWhiteSpace(distroName))
        {
            return false;
        }

        foreach (var rawLine in StripNullCharacters(listVerboseOutput).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim().TrimStart('*').Trim();
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 &&
                string.Equals(parts[0], distroName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parts[^1], "2", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> IsWslDistroVersion2Async(string distroName, CancellationToken cancellationToken)
    {
        var listResult = await _processRunner.RunAsync(
            CreateWslRequest(["--list", "--verbose"]),
            cancellationToken).ConfigureAwait(false);

        return listResult.ExitCode == InstallerConstants.ExitCodeSuccess &&
               IsWslDistroVersion2(listResult.StandardOutput, distroName);
    }

    internal static bool IsDockerDesktopShimFailure(string stdout, string stderr)
    {
        var combined = stdout + "\n" + stderr;
        return combined.Contains(DockerModeDockerDesktopMarker, StringComparison.OrdinalIgnoreCase) ||
               combined.Contains(InstallerConstants.DockerDesktopWslShimPathPrefix, StringComparison.OrdinalIgnoreCase) ||
               combined.Contains(DockerDesktopWslDistroMissingMarker, StringComparison.OrdinalIgnoreCase) ||
               combined.Contains(DockerDesktopBrandMarker, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"DOTNET=(\d+)")]
    private static partial Regex DotNetCountRegex();

    [GeneratedRegex(@"^\s*(\d+)\.\d+")]
    private static partial Regex DotNetSdkVersionLineRegex();

    [GeneratedRegex(@"(\d+)\.(\d+)(?:\.(\d+))?")]
    private static partial Regex GitVersionRegex();
}
