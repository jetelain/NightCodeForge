namespace NightCodeForge.Installer.Core.Services;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Installer.Core.Abstractions;
using NightCodeForge.Installer.Core.Constants;
using NightCodeForge.Installer.Core.Exceptions;
using NightCodeForge.Installer.Core.Models;
using NightCodeForge.Installer.Core.Serialization;

/// <summary>
/// Executes Forge Doctor self-tests for Host toolchain (Git, .NET 10 SDK), WSL2, Docker,
/// LLM provider (OllamaRouter / Ollama / OpenAI-compatible with AirGappedMode awareness),
/// NightCodeForge Web health endpoint, companion .NET global tools, and SQLite database integrity.
/// </summary>
public sealed class ForgeDoctorService : IForgeDoctorService
{
    private const int DatabaseReadBufferBytes = 4096;
    private readonly HttpClient _httpClient;
    private readonly IPlatformEnvironment _platform;
    private readonly IEnvironmentProvisioner _environmentProvisioner;
    private readonly ICompanionNuGetProvisioner _nuGetProvisioner;
    private readonly IInstallationDetector _installationDetector;
    private readonly IProcessControlService _processControl;
    private readonly IInstallerSecretStore _secretStore;

    public ForgeDoctorService(
        HttpClient httpClient,
        IPlatformEnvironment platform,
        IEnvironmentProvisioner environmentProvisioner,
        ICompanionNuGetProvisioner nuGetProvisioner,
        IInstallationDetector installationDetector,
        IProcessControlService processControl,
        IInstallerSecretStore secretStore)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _environmentProvisioner = environmentProvisioner ?? throw new ArgumentNullException(nameof(environmentProvisioner));
        _nuGetProvisioner = nuGetProvisioner ?? throw new ArgumentNullException(nameof(nuGetProvisioner));
        _installationDetector = installationDetector ?? throw new ArgumentNullException(nameof(installationDetector));
        _processControl = processControl ?? throw new ArgumentNullException(nameof(processControl));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
    }

    public async Task<ForgeDoctorReport> RunDiagnosticsAsync(
        string? installDirectory,
        string? wslDistroName,
        string? routerBaseUrl,
        CancellationToken cancellationToken = default)
    {
        var effectiveInstallDir = string.IsNullOrWhiteSpace(installDirectory)
            ? _installationDetector.Detect().NightCodeForge.InstallDirectory
            : NormalizeExplicitInstallDirectory(installDirectory);

        var effectiveDistro = InstalledAppConfigReader.ResolveEffectiveWslDistribution(wslDistroName, effectiveInstallDir);
        var llmConfig = InstalledAppConfigReader.ReadLlmProviderConfig(effectiveInstallDir);
        var airGappedMode = InstalledAppConfigReader.ReadAirGappedMode(effectiveInstallDir, _platform.GetEnvironmentVariable);

        var probeTask = _environmentProvisioner.ProbeAsync(effectiveDistro, cancellationToken);
        var llmTask = CheckLlmProviderAsync(llmConfig, routerBaseUrl, airGappedMode, effectiveInstallDir, cancellationToken);
        var webTask = CheckWebPortAsync(effectiveInstallDir, cancellationToken);
        var dbTask = CheckDatabaseHealthAsync(effectiveInstallDir, cancellationToken);

        var probe = await probeTask.ConfigureAwait(false);
        var companionTask = CheckCompanionToolsAsync(probe, effectiveDistro, cancellationToken);

        await Task.WhenAll(llmTask, webTask, companionTask, dbTask).ConfigureAwait(false);

        var checks = new List<ForgeDoctorCheckItem>(7)
        {
            CheckHostToolchain(probe),
            CheckWsl2(probe, effectiveDistro),
            CheckDocker(probe, effectiveDistro),
            await llmTask.ConfigureAwait(false),
            await webTask.ConfigureAwait(false),
            await companionTask.ConfigureAwait(false),
            await dbTask.ConfigureAwait(false)
        };

        var passed = checks.Count(static c => c.Status == DoctorCheckStatus.Pass);
        var warnings = checks.Count(static c => c.Status == DoctorCheckStatus.Warning);
        var failed = checks.Count(static c => c.Status == DoctorCheckStatus.Fail);
        var skipped = checks.Count(static c => c.Status == DoctorCheckStatus.Skipped);

        return new ForgeDoctorReport(
            CheckedAtUtc: DateTimeOffset.UtcNow,
            Checks: checks,
            PassedCount: passed,
            WarningCount: warnings,
            FailedCount: failed,
            SkippedCount: skipped);
    }

    private static string NormalizeExplicitInstallDirectory(string installDirectory)
    {
        var trimmed = installDirectory.Trim();
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Justification: Invalid explicit path is preserved so individual checks fail deterministically without throwing out of RunDiagnosticsAsync.
            _ = ex;
            return trimmed;
        }
    }

    private ForgeDoctorCheckItem CheckHostToolchain(EnvironmentProbeResult probe)
    {
        var isUnix = _platform.Platform != HostPlatformType.Windows;
        var missingRequired = new List<string>();
        var optionalWarnings = new List<string>();

        var hasUnsupportedGitVersion = !probe.HostGitInstalled && !string.IsNullOrWhiteSpace(probe.HostGitVersion);
        if (!probe.HostGitInstalled)
        {
            missingRequired.Add(hasUnsupportedGitVersion
                ? $"Git {probe.HostGitVersion} (< {InstallerConstants.MinimumRequiredGitVersion})"
                : "Git");
        }

        if (!probe.HostDotNet10Installed)
        {
            if (isUnix)
            {
                optionalWarnings.Add(".NET 10+ SDK (optional for ContainerSandbox; required only for host ncf/ncf-bench/nightcodeassay or BareHost)");
            }
            else
            {
                missingRequired.Add(".NET 10+ SDK");
            }
        }

        if (isUnix && !probe.HostRipgrepInstalled)
        {
            missingRequired.Add("ripgrep (rg)");
        }

        if (missingRequired.Count == 0 && optionalWarnings.Count == 0)
        {
            var gitVersionSuffix = string.IsNullOrWhiteSpace(probe.HostGitVersion)
                ? string.Empty
                : $" ({probe.HostGitVersion})";
            var detail = _platform.Platform == HostPlatformType.Windows
                ? $"Git for Windows{gitVersionSuffix} and .NET 10+ SDK detected on host."
                : $"Git{gitVersionSuffix}, .NET 10+ SDK, and ripgrep (rg) detected on host.";
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckHostToolchain,
                DoctorCheckStatus.Pass,
                "Host prerequisites ready.",
                detail);
        }

        if (missingRequired.Count == 0 && optionalWarnings.Count > 0)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckHostToolchain,
                DoctorCheckStatus.Warning,
                "Core host prerequisites ready; optional .NET 10+ SDK not installed.",
                $"Optional host tool(s): {string.Join("; ", optionalWarnings)}.");
        }

        var failDetail = hasUnsupportedGitVersion
            ? $"Detected Git {probe.HostGitVersion}; NightCodeForge requires Git >= {InstallerConstants.MinimumRequiredGitVersion}. Upgrade Git and run Setup Wizard Step 2 or re-run Forge Doctor."
            : "Run Setup Wizard Step 2 or install the missing host tools on PATH.";

        return new ForgeDoctorCheckItem(
            InstallerConstants.DoctorCheckHostToolchain,
            DoctorCheckStatus.Fail,
            $"Missing host prerequisite(s): {string.Join(", ", missingRequired)}.",
            failDetail);
    }

    private ForgeDoctorCheckItem CheckWsl2(EnvironmentProbeResult probe, string requestedDistro)
    {
        if (_platform.Platform != HostPlatformType.Windows)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckWsl2,
                DoctorCheckStatus.Pass,
                "Native Unix host; WSL2 not required.",
                $"Running on {_platform.Platform} ({_platform.CurrentRuntimeIdentifier}).");
        }

        if (!probe.WslInstalled)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckWsl2,
                DoctorCheckStatus.Fail,
                "WSL2 is not enabled or installed.",
                $"Run Setup Wizard Step 2 to enable WSL2 and install '{requestedDistro}'.");
        }

        if (!probe.WslDistroInstalled)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckWsl2,
                DoctorCheckStatus.Fail,
                $"WSL2 distro '{requestedDistro}' is missing.",
                "Run Setup Wizard Step 2 to provision the Linux distribution.");
        }

        var activeDistro = probe.ResolvedWslDistroName ?? requestedDistro;
        var missingInWsl = new List<string>();
        if (!probe.WslDotNet10Installed)
        {
            missingInWsl.Add(".NET 10+ SDK");
        }

        if (!probe.WslRipgrepInstalled)
        {
            missingInWsl.Add("ripgrep (rg)");
        }

        return missingInWsl.Count == 0
            ? new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckWsl2,
                DoctorCheckStatus.Pass,
                $"WSL2 active ({activeDistro}).",
                ".NET 10+ SDK and ripgrep (rg) present inside WSL2.")
            : new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckWsl2,
                DoctorCheckStatus.Warning,
                $"WSL2 active ({activeDistro}), missing {string.Join(" and ", missingInWsl)}.",
                $"Run Setup Wizard Step 2 to provision {string.Join(" and ", missingInWsl)} inside WSL2.");
    }

    private ForgeDoctorCheckItem CheckDocker(EnvironmentProbeResult probe, string requestedDistro)
    {
        var dockerReady = _platform.Platform == HostPlatformType.Windows
            ? probe.WslDockerInstalled
            : probe.HostDockerAvailable;

        return dockerReady
            ? new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDocker,
                DoctorCheckStatus.Pass,
                "Container runtime (Docker/Podman) available.",
                _platform.Platform == HostPlatformType.Windows
                    ? $"Available inside WSL2 ({probe.ResolvedWslDistroName ?? requestedDistro})."
                    : "Host container runtime (Docker or Podman) responded.")
            : new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDocker,
                DoctorCheckStatus.Fail,
                "Container runtime (Docker/Podman) not detected.",
                _platform.Platform == HostPlatformType.Windows
                    ? "Install and enable native Docker Engine (docker.io) with systemd inside WSL2 (disable Docker Desktop WSL2 integration if a conflicting shim is present)."
                    : "Ensure Docker Engine / Podman (systemctl --user enable --now podman.socket or docker.service) on Linux, or Docker Desktop / OrbStack / Colima on macOS, is running.");
    }

    private Task<ForgeDoctorCheckItem> CheckLlmProviderAsync(
        InstalledLlmProviderConfig llmConfig,
        string? explicitRouterBaseUrl,
        bool airGappedMode,
        string effectiveInstallDir,
        CancellationToken cancellationToken)
    {
        if (string.Equals(llmConfig.ProviderType, InstallerConstants.OpenAiCompatibleProviderTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return CheckOpenAiCompatibleAsync(llmConfig.OpenAiCompatibleEndpoint, airGappedMode, effectiveInstallDir, cancellationToken);
        }

        var rawEndpoint = !string.IsNullOrWhiteSpace(explicitRouterBaseUrl)
            ? explicitRouterBaseUrl.Trim().TrimEnd('/')
            : (!string.IsNullOrWhiteSpace(llmConfig.Endpoint)
                ? llmConfig.Endpoint.Trim().TrimEnd('/')
                : InstallerConstants.DefaultOllamaRouterEndpoint);

        if (string.Equals(llmConfig.ProviderType, InstallerConstants.OllamaProviderTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return CheckStandaloneOllamaAsync(rawEndpoint, airGappedMode, cancellationToken);
        }

        if (string.Equals(llmConfig.ProviderType, InstallerConstants.OllamaRouterProviderTypeName, StringComparison.OrdinalIgnoreCase))
        {
            return CheckOllamaRouterAsync(rawEndpoint, airGappedMode, cancellationToken);
        }

        return Task.FromResult(new ForgeDoctorCheckItem(
            InstallerConstants.DoctorCheckOllamaRouter,
            DoctorCheckStatus.Fail,
            $"Unsupported LLM provider type '{llmConfig.ProviderType}'.",
            $"Expected '{InstallerConstants.OllamaRouterProviderTypeName}', '{InstallerConstants.OllamaProviderTypeName}', or '{InstallerConstants.OpenAiCompatibleProviderTypeName}' in LlmProvider:ProviderType."));
    }

    private async Task<ForgeDoctorCheckItem> CheckOpenAiCompatibleAsync(
        string? configuredEndpoint,
        bool airGappedMode,
        string effectiveInstallDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuredEndpoint) ||
            !InstallerEndpointNormalizer.TryNormalizeEndpoint(configuredEndpoint, out var normalizedEndpoint) ||
            !Uri.TryCreate(normalizedEndpoint.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOpenAiCompatible,
                DoctorCheckStatus.Fail,
                "OpenAI-compatible endpoint is missing or invalid.",
                "Configure LlmProvider:OpenAiCompatible:Endpoint in Step 4 or config/config.json.");
        }

        if (airGappedMode && !InstalledAppConfigReader.IsExplicitLoopbackHttpUrl(normalizedEndpoint))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOpenAiCompatible,
                DoctorCheckStatus.Skipped,
                $"Outbound probe skipped for {normalizedEndpoint} (Air-Gapped mode).",
                "Security:AirGappedMode is enabled; non-loopback network checks are skipped.");
        }

        var preset = OpenAiProviderPresetCatalog.FindByEndpoint(normalizedEndpoint);
        string? effectiveApiKey;
        try
        {
            effectiveApiKey = _secretStore.ResolveEffectiveOpenAiApiKey(normalizedEndpoint);
        }
        catch (InstallerSecretStoreException ex)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOpenAiCompatible,
                DoctorCheckStatus.Fail,
                $"Failed to read API key for {normalizedEndpoint}.",
                ex.Message);
        }

        if (!string.IsNullOrWhiteSpace(effectiveApiKey) &&
            !KeySharpInstallerSecretStore.TryValidateApiKeyHeaderValue(effectiveApiKey, out effectiveApiKey))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOpenAiCompatible,
                DoctorCheckStatus.Fail,
                $"Configured API key for {normalizedEndpoint} is invalid.",
                "Stored API key contains unsupported header characters or line breaks.");
        }

        if (preset.RequiresApiKey && string.IsNullOrWhiteSpace(effectiveApiKey))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOpenAiCompatible,
                DoctorCheckStatus.Fail,
                $"Missing API key for {preset.Name} ({normalizedEndpoint}).",
                $"Store an API key in OS Keyring via Setup Wizard Step 4 or set {InstallerConstants.EnvOpenAiApiKey}.");
        }

        var orgId = InstalledAppConfigReader.ReadFirstNonEmptyString(
            effectiveInstallDir,
            InstallerConstants.LlmProviderSectionName,
            InstallerConstants.LlmOpenAiCompatibleSectionName,
            InstallerConstants.LlmOpenAiOrganizationIdKey);

        var candidates = OpenAiProviderConfigurationService.GetCandidateUris(baseUri);
        var notFoundOrUnimplementedCount = 0;
        var probedCount = 0;
        string? lastError = null;

        foreach (var uri in candidates)
        {
            probedCount++;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(InstallerConstants.DoctorProbeTimeoutSeconds));

            try
            {
                using var request = OpenAiProviderConfigurationService.CreateProbeRequest(uri, effectiveApiKey, orgId);
                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
                    if (!OpenAiProviderConfigurationService.TryParseModelsJson(json, out var models))
                    {
                        lastError = $"Endpoint at {uri} returned HTTP {(int)response.StatusCode} without a valid OpenAI-compatible JSON models list.";
                        continue;
                    }

                    var keyNote = string.IsNullOrWhiteSpace(effectiveApiKey)
                        ? "unauthenticated local access"
                        : "API key verified";
                    return new ForgeDoctorCheckItem(
                        InstallerConstants.DoctorCheckOpenAiCompatible,
                        DoctorCheckStatus.Pass,
                        $"{preset.Name} reachable at {normalizedEndpoint} ({models.Count} model(s)).",
                        $"Verified {uri} ({keyNote}).");
                }

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
                {
                    notFoundOrUnimplementedCount++;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    return new ForgeDoctorCheckItem(
                        InstallerConstants.DoctorCheckOpenAiCompatible,
                        DoctorCheckStatus.Fail,
                        $"Authentication failed at {normalizedEndpoint} (HTTP 401).",
                        "Check your API key in OS Keyring or OPENAI_API_KEY.");
                }

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    return new ForgeDoctorCheckItem(
                        InstallerConstants.DoctorCheckOpenAiCompatible,
                        DoctorCheckStatus.Fail,
                        $"Access forbidden at {normalizedEndpoint} (HTTP 403).",
                        "Verify API key permissions and Organization ID.");
                }

                lastError = $"Endpoint returned HTTP {(int)response.StatusCode} at {uri}.";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = $"Timed out connecting to {uri}.";
            }
            catch (HttpRequestException ex)
            {
                lastError = $"Connection failed at {uri}: {ex.Message}";
            }
        }

        if (probedCount > 0 && notFoundOrUnimplementedCount == probedCount)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOpenAiCompatible,
                DoctorCheckStatus.Pass,
                $"{preset.Name} reachable at {normalizedEndpoint} (/models discovery not implemented).",
                "Endpoint responded with HTTP 404/501 on /models; manual model IDs are supported.");
        }

        return new ForgeDoctorCheckItem(
            InstallerConstants.DoctorCheckOpenAiCompatible,
            DoctorCheckStatus.Fail,
            $"Unable to reach {preset.Name} at {normalizedEndpoint}.",
            lastError ?? "Check endpoint URL, network connectivity, and provider status.");
    }

    private async Task<ForgeDoctorCheckItem> CheckStandaloneOllamaAsync(
        string ollamaBaseUrl,
        bool airGappedMode,
        CancellationToken cancellationToken)
    {
        if (!InstalledAppConfigReader.TryNormalizeHttpBaseUrl(ollamaBaseUrl, out var normalizedUrl))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllama,
                DoctorCheckStatus.Fail,
                $"Invalid Ollama base URL '{ollamaBaseUrl}'.",
                "Expected an absolute HTTP or HTTPS URL without query or fragment.");
        }

        if (airGappedMode && !InstalledAppConfigReader.IsExplicitLoopbackHttpUrl(normalizedUrl))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllama,
                DoctorCheckStatus.Skipped,
                $"Outbound probe skipped for {normalizedUrl} (Air-Gapped mode).",
                "Security:AirGappedMode is enabled; non-loopback network checks are skipped.");
        }

        var tagsUri = $"{normalizedUrl}{InstallerConstants.OllamaTagsApiPath}";
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(InstallerConstants.DoctorProbeTimeoutSeconds));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, tagsUri);
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckOllama,
                    DoctorCheckStatus.Pass,
                    $"Ollama reachable at {normalizedUrl}.",
                    "Verified standalone Ollama /api/tags endpoint.");
            }

            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllama,
                DoctorCheckStatus.Fail,
                $"Ollama at {normalizedUrl} returned HTTP {(int)response.StatusCode}.",
                $"GET {tagsUri} failed; ensure standalone Ollama is running at this endpoint.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllama,
                DoctorCheckStatus.Fail,
                $"Timed out connecting to {normalizedUrl}.",
                "Start the Ollama server or verify LlmProvider:Endpoint.");
        }
        catch (HttpRequestException ex)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllama,
                DoctorCheckStatus.Fail,
                $"Unreachable at {normalizedUrl}.",
                ex.Message);
        }
    }

    private async Task<ForgeDoctorCheckItem> CheckOllamaRouterAsync(
        string routerBaseUrl,
        bool airGappedMode,
        CancellationToken cancellationToken)
    {
        if (!InstalledAppConfigReader.TryNormalizeHttpBaseUrl(routerBaseUrl, out var normalizedUrl))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllamaRouter,
                DoctorCheckStatus.Fail,
                $"Invalid OllamaRouter base URL '{routerBaseUrl}'.",
                "Expected an absolute HTTP or HTTPS URL without query or fragment.");
        }

        if (airGappedMode && !InstalledAppConfigReader.IsExplicitLoopbackHttpUrl(normalizedUrl))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllamaRouter,
                DoctorCheckStatus.Skipped,
                $"Outbound probe skipped for {normalizedUrl} (Air-Gapped mode).",
                "Security:AirGappedMode is enabled; non-loopback network checks are skipped.");
        }

        var infoUri = $"{normalizedUrl}{InstallerConstants.OllamaRouterInfoApiPath}";
        var probeUri = $"{normalizedUrl}{InstallerConstants.OllamaRouterRecommendationsApiPath}";
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(InstallerConstants.DoctorProbeTimeoutSeconds));

        try
        {
            using var infoRequest = new HttpRequestMessage(HttpMethod.Get, infoUri);
            using var infoResponse = await _httpClient
                .SendAsync(infoRequest, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);

            if (!infoResponse.IsSuccessStatusCode)
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckOllamaRouter,
                    DoctorCheckStatus.Fail,
                    $"Endpoint at {normalizedUrl} did not identify as OllamaRouter (HTTP {(int)infoResponse.StatusCode}).",
                    $"GET {infoUri} failed; ensure OllamaRouter (not standalone Ollama) is running on this port.");
            }

            RouterInfoProbeDto? infoDto;
            try
            {
                await using var infoStream = await infoResponse.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
                infoDto = await JsonSerializer.DeserializeAsync(
                    infoStream,
                    InstallerJsonContext.Default.RouterInfoProbeDto,
                    linkedCts.Token).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckOllamaRouter,
                    DoctorCheckStatus.Fail,
                    $"Invalid OllamaRouter identity response from {normalizedUrl}.",
                    ex.Message);
            }

            if (infoDto is not { IsRouter: true })
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckOllamaRouter,
                    DoctorCheckStatus.Fail,
                    $"Service at {normalizedUrl} is not OllamaRouter.",
                    $"GET {infoUri} returned isRouter=false.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, probeUri);
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckOllamaRouter,
                    DoctorCheckStatus.Pass,
                    $"OllamaRouter reachable at {normalizedUrl}.",
                    "Verified OllamaRouter identity and role recommendations endpoint.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckOllamaRouter,
                    DoctorCheckStatus.Warning,
                    "Reachable; run Setup Wizard to generate role recommendations.",
                    $"GET {probeUri} returned HTTP 404 (no recommendations saved yet).");
            }

            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllamaRouter,
                DoctorCheckStatus.Fail,
                $"OllamaRouter returned HTTP {(int)response.StatusCode}.",
                $"Endpoint: {probeUri}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllamaRouter,
                DoctorCheckStatus.Fail,
                $"Timed out connecting to {normalizedUrl}.",
                "Start OllamaRouter server or run the OllamaRouter Setup Wizard.");
        }
        catch (HttpRequestException ex)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckOllamaRouter,
                DoctorCheckStatus.Fail,
                $"Unreachable at {normalizedUrl}.",
                ex.Message);
        }
    }

    private async Task<ForgeDoctorCheckItem> CheckWebPortAsync(
        string installDirectory,
        CancellationToken cancellationToken)
    {
        var isProcessRunning = _processControl.IsAnyProcessRunning(InstallerConstants.NightCodeForgeWebProcesses) ||
                               _processControl.IsAnyProcessRunning(InstallerConstants.NightCodeForgeLauncherProcesses);

        var configuredRawUrls = Directory.Exists(installDirectory)
            ? InstalledAppConfigReader.ReadFirstNonEmptyString(installDirectory, InstallerConstants.KeyUrls)
            : null;
        var configuredUrl = string.IsNullOrWhiteSpace(configuredRawUrls)
            ? InstallerConstants.DefaultWebUrls
            : HostAppControlService.NormalizeListeningUrlToLocalhost(configuredRawUrls);
        var normalizedBaseUrl = configuredUrl.TrimEnd('/');
        var checkName = InstallerConstants.FormatDoctorWebPortCheckName(InstallerConstants.ExtractPortOrDefault(normalizedBaseUrl));
        var healthUrl = $"{normalizedBaseUrl}{InstallerConstants.WebHealthApiPath}";

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(InstallerConstants.DoctorProbeTimeoutSeconds));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, healthUrl);
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token)
                .ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;

            if (response.IsSuccessStatusCode)
            {
                HandoffHealthProbeDto? dto;
                try
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(linkedCts.Token).ConfigureAwait(false);
                    dto = await JsonSerializer.DeserializeAsync(
                        stream,
                        InstallerJsonContext.Default.HandoffHealthProbeDto,
                        linkedCts.Token).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    return new ForgeDoctorCheckItem(
                        checkName,
                        DoctorCheckStatus.Fail,
                        $"Endpoint {healthUrl} returned non-NightCodeForge JSON.",
                        ex.Message);
                }

                if (dto is { Ready: true } &&
                    !string.IsNullOrWhiteSpace(dto.BootId) &&
                    !string.IsNullOrWhiteSpace(dto.OwnershipState))
                {
                    return isProcessRunning
                        ? new ForgeDoctorCheckItem(
                            checkName,
                            DoctorCheckStatus.Pass,
                            $"Listening at {normalizedBaseUrl} ({dto.OwnershipState}).",
                            "NightCodeForge.Web health endpoint verified.")
                        : new ForgeDoctorCheckItem(
                            checkName,
                            DoctorCheckStatus.Warning,
                            $"Health endpoint responded at {normalizedBaseUrl}, but NightCodeForge.Web process was not detected.",
                            $"Verified {healthUrl} ({dto.OwnershipState}).");
                }

                return new ForgeDoctorCheckItem(
                    checkName,
                    DoctorCheckStatus.Fail,
                    $"Endpoint {healthUrl} returned HTTP {statusCode} without a valid NightCodeForge health payload.",
                    "Another service may be listening on this port.");
            }

            return new ForgeDoctorCheckItem(
                checkName,
                isProcessRunning ? DoctorCheckStatus.Warning : DoctorCheckStatus.Fail,
                $"Unexpected HTTP {statusCode} from {healthUrl}.",
                "Inspect NightCodeForge Web logs in logs/.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ForgeDoctorCheckItem(
                checkName,
                isProcessRunning ? DoctorCheckStatus.Warning : DoctorCheckStatus.Fail,
                isProcessRunning
                    ? $"Process running, but {healthUrl} timed out."
                    : $"NightCodeForge Web is stopped ({healthUrl} timed out).",
                "Click Start Server in Maintenance Hub.");
        }
        catch (HttpRequestException ex)
        {
            return new ForgeDoctorCheckItem(
                checkName,
                isProcessRunning ? DoctorCheckStatus.Warning : DoctorCheckStatus.Fail,
                isProcessRunning
                    ? $"Process running, but {normalizedBaseUrl} is not yet accepting HTTP requests."
                    : $"Stopped / unreachable at {normalizedBaseUrl}.",
                ex.Message);
        }
    }

    private async Task<ForgeDoctorCheckItem> CheckCompanionToolsAsync(
        EnvironmentProbeResult probe,
        string requestedDistro,
        CancellationToken cancellationToken)
    {
        var wslDistro = _platform.Platform == HostPlatformType.Windows &&
                        probe.WslInstalled &&
                        probe.WslDistroInstalled
            ? probe.ResolvedWslDistroName ?? requestedDistro
            : null;

        var statuses = await _nuGetProvisioner.ProbeToolsAsync(wslDistro, cancellationToken).ConfigureAwait(false);
        var missing = new List<string>();

        foreach (var status in statuses)
        {
            if (status.Spec.InstallOnHost && !status.InstalledOnHost)
            {
                missing.Add($"{status.Spec.ToolCommand} (Host)");
            }

            if (wslDistro is not null && status.Spec.InstallInWsl && !status.InstalledInWsl)
            {
                missing.Add($"{status.Spec.ToolCommand} (WSL2)");
            }
        }

        if (missing.Count == 0)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckCompanionTools,
                DoctorCheckStatus.Pass,
                $"All {statuses.Count} companion tools installed.",
                wslDistro is not null ? $"Verified on Host and WSL2 ({wslDistro})." : "Verified on Host.");
        }

        return new ForgeDoctorCheckItem(
            InstallerConstants.DoctorCheckCompanionTools,
            DoctorCheckStatus.Fail,
            $"Missing {missing.Count} companion tool installation(s).",
            string.Join(", ", missing));
    }

    private static async Task<ForgeDoctorCheckItem> CheckDatabaseHealthAsync(
        string installDirectory,
        CancellationToken cancellationToken)
    {
        string dbPath;
        try
        {
            dbPath = InstalledAppConfigReader.ReadDefaultDatabasePath(installDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDatabase,
                DoctorCheckStatus.Fail,
                "Invalid database configuration or install path.",
                ex.Message);
        }

        var dbDirectory = Path.GetDirectoryName(dbPath) ?? Path.Combine(installDirectory, InstallerConstants.DataDirectoryName);
        if (!Directory.Exists(dbDirectory))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDatabase,
                DoctorCheckStatus.Fail,
                "Data directory is missing.",
                $"Expected directory: {dbDirectory}");
        }

        if (!File.Exists(dbPath))
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDatabase,
                DoctorCheckStatus.Warning,
                "Will initialize on first server launch.",
                $"Data directory exists ({dbDirectory}); database file not created yet.");
        }

        try
        {
            var expectedMagic = Encoding.ASCII.GetBytes(InstallerConstants.SqliteFileHeaderMagic);
            var buffer = new byte[expectedMagic.Length];

            await using var stream = new FileStream(
                dbPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: DatabaseReadBufferBytes,
                useAsync: true);
            var bytesRead = await stream
                .ReadAtLeastAsync(buffer.AsMemory(0, expectedMagic.Length), expectedMagic.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);

            if (bytesRead < expectedMagic.Length || !buffer.AsSpan().SequenceEqual(expectedMagic))
            {
                return new ForgeDoctorCheckItem(
                    InstallerConstants.DoctorCheckDatabase,
                    DoctorCheckStatus.Fail,
                    "SQLite database header is invalid or corrupt.",
                    $"File: {dbPath}");
            }

            var sizeKb = Math.Max(1L, stream.Length / InstallerConstants.BytesPerKilobyte);
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDatabase,
                DoctorCheckStatus.Pass,
                string.Format(CultureInfo.InvariantCulture, "SQLite database valid ({0:N0} KB).", sizeKb),
                dbPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ForgeDoctorCheckItem(
                InstallerConstants.DoctorCheckDatabase,
                DoctorCheckStatus.Fail,
                "Unable to read SQLite database file.",
                ex.Message);
        }
    }
}
