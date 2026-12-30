using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Cohesive probe dependencies for <see cref="HandoffReadinessChecklistService"/>.
/// </summary>
public sealed class HandoffReadinessProbeContext
{
    public HandoffReadinessProbeContext(
        IHostEnvironment hostEnvironment,
        IShowcaseOverlayProvider showcaseOverlay,
        IWorkspaceRepository workspaceRepository,
        IHandoffWslPreflightVerifier wslPreflightVerifier,
        ILlmGatewayService llmGatewayService,
        IOptionsMonitor<LlmProviderOptions> llmOptionsMonitor,
        IWebSearchSettingsService webSearchSettings,
        IGitHubTokenStore gitHubTokenStore,
        IApiKeySecretStore apiKeySecretStore)
    {
        HostEnvironment = hostEnvironment ?? throw new ArgumentNullException(nameof(hostEnvironment));
        ShowcaseOverlay = showcaseOverlay ?? throw new ArgumentNullException(nameof(showcaseOverlay));
        WorkspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        WslPreflightVerifier = wslPreflightVerifier ?? throw new ArgumentNullException(nameof(wslPreflightVerifier));
        LlmGatewayService = llmGatewayService ?? throw new ArgumentNullException(nameof(llmGatewayService));
        LlmOptionsMonitor = llmOptionsMonitor ?? throw new ArgumentNullException(nameof(llmOptionsMonitor));
        WebSearchSettings = webSearchSettings ?? throw new ArgumentNullException(nameof(webSearchSettings));
        GitHubTokenStore = gitHubTokenStore ?? throw new ArgumentNullException(nameof(gitHubTokenStore));
        ApiKeySecretStore = apiKeySecretStore ?? throw new ArgumentNullException(nameof(apiKeySecretStore));
    }

    public IHostEnvironment HostEnvironment { get; }
    public IShowcaseOverlayProvider ShowcaseOverlay { get; }
    public IWorkspaceRepository WorkspaceRepository { get; }
    public IHandoffWslPreflightVerifier WslPreflightVerifier { get; }
    public ILlmGatewayService LlmGatewayService { get; }
    public IOptionsMonitor<LlmProviderOptions> LlmOptionsMonitor { get; }
    public IWebSearchSettingsService WebSearchSettings { get; }
    public IGitHubTokenStore GitHubTokenStore { get; }
    public IApiKeySecretStore ApiKeySecretStore { get; }
}

public interface IHandoffReadinessChecklistService
{
    HandoffPostImportBannerState? GetActiveBannerState();

    Task<HandoffReadinessReport?> EvaluateChecklistAsync(CancellationToken cancellationToken = default);

    void DismissBanner();
}

/// <summary>
/// Evaluates the 6 post-import machine readiness checks shown after a handoff takeover while operations are paused.
/// Bypassed completely in Frozen Showcase Mode.
/// </summary>
public sealed class HandoffReadinessChecklistService : IHandoffReadinessChecklistService
{
    private const int DockerProbeTimeoutSeconds = 5;
    public const string SandboxCheckTitle = "Sandbox Secrets & Reference Mounts";

    private readonly HandoffReadinessProbeContext _context;
    private readonly ITailscaleServeService _tailscaleServeService;
    private readonly IProcessRunner _processRunner;
    private readonly IOperationsControlService _operationsControl;
    private readonly ISandboxCustomizationHandoffReadinessService _sandboxReadinessService;
    private readonly IMachineBindingsStore _machineBindingsStore;
    private readonly ILogger<HandoffReadinessChecklistService> _logger;

    public HandoffReadinessChecklistService(
        HandoffReadinessProbeContext context,
        ITailscaleServeService tailscaleServeService,
        IProcessRunner processRunner,
        IOperationsControlService operationsControl,
        ISandboxCustomizationHandoffReadinessService sandboxReadinessService,
        IMachineBindingsStore machineBindingsStore,
        ILogger<HandoffReadinessChecklistService> logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _tailscaleServeService = tailscaleServeService ?? throw new ArgumentNullException(nameof(tailscaleServeService));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _operationsControl = operationsControl ?? throw new ArgumentNullException(nameof(operationsControl));
        _sandboxReadinessService = sandboxReadinessService ?? throw new ArgumentNullException(nameof(sandboxReadinessService));
        _machineBindingsStore = machineBindingsStore ?? throw new ArgumentNullException(nameof(machineBindingsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public HandoffPostImportBannerState? GetActiveBannerState()
    {
        if (_context.ShowcaseOverlay.IsShowcaseEnabled)
        {
            return null;
        }

        return HandoffStartupCoordinator.TryReadPostImportBanner(_context.HostEnvironment.ContentRootPath, _logger);
    }

    public void DismissBanner()
    {
        if (_context.ShowcaseOverlay.IsShowcaseEnabled)
        {
            return;
        }

        HandoffStartupCoordinator.DismissPostImportBanner(_context.HostEnvironment.ContentRootPath, _logger);
    }

    public async Task<HandoffReadinessReport?> EvaluateChecklistAsync(CancellationToken cancellationToken = default)
    {
        var banner = GetActiveBannerState();
        if (banner == null)
        {
            return null;
        }

        var workspaces = await _context.WorkspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var sandboxCheckTask = CheckSandboxCustomizationsAsync(workspaces, cancellationToken);
        var coreChecksTask = Task.WhenAll(
            CheckWorkspacesAndWslAsync(workspaces, cancellationToken),
            CheckLlmEndpointAsync(cancellationToken),
            CheckSandboxRuntimeAsync(workspaces, cancellationToken),
            CheckMachineCredentialsAsync(workspaces, cancellationToken),
            CheckTailscaleStatusAsync(cancellationToken));

        await Task.WhenAll(coreChecksTask, sandboxCheckTask).ConfigureAwait(false);

        var (sandboxCheck, sandboxDetails) = await sandboxCheckTask.ConfigureAwait(false);
        var coreChecks = await coreChecksTask.ConfigureAwait(false);
        var allChecks = new HandoffReadinessCheckItem[coreChecks.Length + 1];
        Array.Copy(coreChecks, allChecks, coreChecks.Length);
        allChecks[^1] = sandboxCheck;

        return new HandoffReadinessReport(
            BannerState: banner,
            Checks: allChecks,
            IsOperationsPaused: _operationsControl.IsPaused,
            SandboxDetails: sandboxDetails);
    }

    private async Task<(HandoffReadinessCheckItem Check, HandoffSandboxReadinessDetails Details)> CheckSandboxCustomizationsAsync(
        IReadOnlyList<Workspace> workspaces,
        CancellationToken cancellationToken)
    {
        try
        {
            var readiness = await _sandboxReadinessService
                .EvaluateCurrentDatabaseAsync(cancellationToken)
                .ConfigureAwait(false);

            var workspaceIdsByUid = workspaces.ToDictionary(w => w.Uid, w => w.Id);
            var missingSecrets = readiness.MissingSecrets
                .Select(item =>
                {
                    int? wsId = item.WorkspaceUid.HasValue && workspaceIdsByUid.TryGetValue(item.WorkspaceUid.Value, out var resolvedId)
                        ? resolvedId
                        : null;
                    var deepLink = wsId.HasValue
                        ? SandboxCustomizationUiConstants.BuildWorkspaceSettingsDeepLink(wsId.Value)
                        : SandboxCustomizationUiConstants.GlobalSettingsDeepLink;

                    return new HandoffMissingSandboxSecretItem(
                        DefinitionUid: item.DefinitionUid,
                        Name: item.Name,
                        Scope: item.Scope,
                        WorkspaceUid: item.WorkspaceUid,
                        WorkspaceId: wsId,
                        WorkspaceName: item.WorkspaceName,
                        Description: item.Description,
                        SettingsDeepLink: deepLink);
                })
                .ToList();

            var unboundRefs = readiness.UnboundHostReferenceMounts
                .Select(item =>
                {
                    var liveOverride = _machineBindingsStore.GetSandboxReferencePath(item.MountUid);
                    return liveOverride is not null && string.IsNullOrWhiteSpace(item.MachineBindingOverridePath)
                        ? item with { MachineBindingOverridePath = liveOverride }
                        : item;
                })
                .ToList();

            var details = new HandoffSandboxReadinessDetails(missingSecrets, unboundRefs);
            if (details.IsReady)
            {
                return (
                    new HandoffReadinessCheckItem(
                        SandboxCheckTitle,
                        ReadinessCheckSeverity.Pass,
                        "All sandbox secrets and HostDirectory reference mounts are ready."),
                    details);
            }

            var parts = new List<string>();
            if (missingSecrets.Count > 0)
            {
                parts.Add($"{missingSecrets.Count} missing keyring secret(s)");
            }

            if (unboundRefs.Count > 0)
            {
                parts.Add($"{unboundRefs.Count} unbound HostDirectory reference mount(s)");
            }

            return (
                new HandoffReadinessCheckItem(
                    SandboxCheckTitle,
                    ReadinessCheckSeverity.Warning,
                    string.Join(" and ", parts) + " require attention on this machine."),
                details);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Sandbox customization readiness probe failed.");
            var emptyDetails = new HandoffSandboxReadinessDetails(
                Array.Empty<HandoffMissingSandboxSecretItem>(),
                Array.Empty<UnboundHostReferenceMountReadinessItem>());
            return (
                new HandoffReadinessCheckItem(
                    SandboxCheckTitle,
                    ReadinessCheckSeverity.Warning,
                    "Could not evaluate sandbox secrets and reference mounts.",
                    ex.Message),
                emptyDetails);
        }
    }

    private async Task<HandoffReadinessCheckItem> CheckWorkspacesAndWslAsync(
        IReadOnlyList<Workspace> workspaces,
        CancellationToken cancellationToken)
    {
        if (workspaces.Count == 0)
        {
            return new HandoffReadinessCheckItem(
                "Workspaces & WSL2 Mirrors",
                ReadinessCheckSeverity.Pass,
                "No workspaces in imported database.");
        }

        var missingPaths = workspaces
            .Where(w => string.IsNullOrWhiteSpace(w.RepositoryPath) || !Directory.Exists(w.RepositoryPath))
            .Select(w => $"{w.Name} ({w.RepositoryPath})")
            .ToList();

        if (missingPaths.Count > 0)
        {
            return new HandoffReadinessCheckItem(
                "Workspaces & WSL2 Mirrors",
                ReadinessCheckSeverity.Fail,
                $"{missingPaths.Count} workspace path(s) missing on disk.",
                string.Join("; ", missingPaths));
        }

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var wslDistros = workspaces
            .Where(w => (isWindows && w.ExecutionMode != ExecutionMode.BareHost) ||
                        !string.IsNullOrWhiteSpace(w.WslDistribution))
            .Select(w => w.WslDistribution)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (wslDistros.Count > 0)
        {
            try
            {
                foreach (var distro in wslDistros)
                {
                    await _context.WslPreflightVerifier.VerifyWslDistributionAsync(distro, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (HandoffWslUnavailableException ex)
            {
                return new HandoffReadinessCheckItem(
                    "Workspaces & WSL2 Mirrors",
                    ReadinessCheckSeverity.Fail,
                    $"WSL2 pre-flight check failed for '{ex.DistributionName}'.",
                    ex.Message);
            }
        }

        return new HandoffReadinessCheckItem(
            "Workspaces & WSL2 Mirrors",
            ReadinessCheckSeverity.Pass,
            $"All {workspaces.Count} workspace repository path(s) and WSL2 targets verified.");
    }

    private async Task<HandoffReadinessCheckItem> CheckLlmEndpointAsync(CancellationToken cancellationToken)
    {
        try
        {
            var status = await _context.LlmGatewayService.GetGatewayStatusAsync(cancellationToken).ConfigureAwait(false);
            if (status.IsConnected)
            {
                return new HandoffReadinessCheckItem(
                    "LLM Provider Reachability",
                    ReadinessCheckSeverity.Pass,
                    $"Connected to {status.ProviderType} at {status.BaseUrl}.");
            }

            return new HandoffReadinessCheckItem(
                "LLM Provider Reachability",
                ReadinessCheckSeverity.Warning,
                $"LLM provider {status.ProviderType} at {status.BaseUrl} did not report connected.",
                "Verify OllamaRouter / OpenAI endpoint settings before resuming.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "LLM readiness probe failed.");
            var endpoint = _context.LlmOptionsMonitor.CurrentValue.EffectiveEndpoint;
            return new HandoffReadinessCheckItem(
                "LLM Provider Reachability",
                ReadinessCheckSeverity.Warning,
                $"Could not reach LLM endpoint '{endpoint}'.",
                ex.Message);
        }
    }

    private async Task<HandoffReadinessCheckItem> CheckSandboxRuntimeAsync(
        IReadOnlyList<Workspace> workspaces,
        CancellationToken cancellationToken)
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var needsContainer = workspaces.Any(w => w.ExecutionMode == ExecutionMode.ContainerSandbox);
        var usesWslDocker = isWindows &&
                            (needsContainer ||
                             workspaces.Any(w => w.ExecutionMode == ExecutionMode.WslDirect ||
                                                 !string.IsNullOrWhiteSpace(w.WslDistribution)));
        var wslDistro = workspaces
            .Where(w => w.ExecutionMode != ExecutionMode.BareHost && !string.IsNullOrWhiteSpace(w.WslDistribution))
            .Select(w => w.WslDistribution)
            .FirstOrDefault()
            ?? workspaces
                .Where(w => !string.IsNullOrWhiteSpace(w.WslDistribution))
                .Select(w => w.WslDistribution)
                .FirstOrDefault();

        try
        {
            ProcessExecutionResult result;
            if (usesWslDocker)
            {
                var wslArgs = string.IsNullOrWhiteSpace(wslDistro)
                    ? new[] { "sh", "-lc", "command -v docker >/dev/null && docker info >/dev/null 2>&1" }
                    : new[] { "-d", wslDistro, "sh", "-lc", "command -v docker >/dev/null && docker info >/dev/null 2>&1" };

                result = await _processRunner.RunAsync(
                    new ProcessStartSpec
                    {
                        FileName = "wsl.exe",
                        ArgumentList = wslArgs,
                        TimeoutSeconds = DockerProbeTimeoutSeconds
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                result = await _processRunner.RunAsync(
                    new ProcessStartSpec
                    {
                        FileName = "docker",
                        ArgumentList = ["info", "--format", "{{.ServerVersion}}"],
                        TimeoutSeconds = DockerProbeTimeoutSeconds
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            if (result.ExitCode == 0)
            {
                return new HandoffReadinessCheckItem(
                    "Container & Sandbox Runtime",
                    ReadinessCheckSeverity.Pass,
                    "Docker daemon is reachable.");
            }

            return new HandoffReadinessCheckItem(
                "Container & Sandbox Runtime",
                needsContainer ? ReadinessCheckSeverity.Warning : ReadinessCheckSeverity.Pass,
                needsContainer ? "Docker daemon is not currently reachable." : "No ContainerSandbox workspaces configured (Docker not active).",
                string.IsNullOrWhiteSpace(result.StandardError) ? null : result.StandardError.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Container runtime readiness probe failed.");
            return new HandoffReadinessCheckItem(
                "Container & Sandbox Runtime",
                needsContainer ? ReadinessCheckSeverity.Warning : ReadinessCheckSeverity.Pass,
                needsContainer ? "Could not probe Docker runtime." : "No ContainerSandbox workspaces configured.",
                ex.Message);
        }
    }

    private async Task<HandoffReadinessCheckItem> CheckMachineCredentialsAsync(
        IReadOnlyList<Workspace> workspaces,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();

        if (workspaces.Any(w => w.GitHubSettings?.Enabled == true))
        {
            var hasGitHubToken = await _context.GitHubTokenStore.HasTokenAsync(cancellationToken).ConfigureAwait(false);
            if (!hasGitHubToken)
            {
                warnings.Add("GitHub integration is enabled on imported workspace(s), but no GitHub OAuth token is stored in this machine's OS keyring.");
            }
        }

        var llmOptions = _context.LlmOptionsMonitor.CurrentValue;
        if (llmOptions.ProviderType == LlmProviderType.OpenAiCompatible &&
            Uri.TryCreate(llmOptions.EffectiveEndpoint, UriKind.Absolute, out var llmUri) &&
            !PrivateNetworkEndpointClassifier.IsLoopbackOrPrivateNetworkUri(llmUri) &&
            string.IsNullOrWhiteSpace(_context.ApiKeySecretStore.ResolveEffectiveOpenAiApiKey(llmOptions.EffectiveEndpoint)))
        {
            warnings.Add($"Remote OpenAI-compatible endpoint '{llmOptions.EffectiveEndpoint}' has no API key configured in Pmad.KeySharp or OPENAI_API_KEY.");
        }

        var searchSettings = _context.WebSearchSettings.GetSettings();
        if (string.Equals(searchSettings.Provider, WebSearchSettings.DefaultProvider, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(_context.ApiKeySecretStore.ResolveEffectiveOllamaWebSearchApiKey()))
        {
            warnings.Add("Ollama Web Search is selected, but no Ollama Cloud API key is configured in Pmad.KeySharp or OLLAMA_API_KEY.");
        }

        if (warnings.Count > 0)
        {
            return new HandoffReadinessCheckItem(
                "Machine-Local Credentials (Pmad.KeySharp)",
                ReadinessCheckSeverity.Warning,
                $"{warnings.Count} missing machine-local credential(s) detected.",
                string.Join(" ", warnings));
        }

        return new HandoffReadinessCheckItem(
            "Machine-Local Credentials (Pmad.KeySharp)",
            ReadinessCheckSeverity.Pass,
            "All required machine-local credentials are configured (or none required).");
    }

    private async Task<HandoffReadinessCheckItem> CheckTailscaleStatusAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _tailscaleServeService.GetStatusSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var options = _tailscaleServeService.GetCurrentOptions();

        if (!options.AutoServe)
        {
            return new HandoffReadinessCheckItem(
                "Tailscale Remote Access",
                ReadinessCheckSeverity.Pass,
                "Tailscale AutoServe is disabled (local-only mode).");
        }

        return snapshot.State switch
        {
            TailscaleDaemonState.Active => new HandoffReadinessCheckItem(
                "Tailscale Remote Access",
                ReadinessCheckSeverity.Pass,
                $"Route active ({options.GetNormalizedServiceName() ?? "Device Mode"}) at {snapshot.MagicDnsUrl ?? snapshot.NodeDnsName ?? "tailnet"}.") ,
            TailscaleDaemonState.Applying => new HandoffReadinessCheckItem(
                "Tailscale Remote Access",
                ReadinessCheckSeverity.Pass,
                "Tailscale serve route is currently applying."),
            _ => new HandoffReadinessCheckItem(
                "Tailscale Remote Access",
                ReadinessCheckSeverity.Warning,
                $"Tailscale AutoServe is enabled but state is {snapshot.State}.",
                snapshot.LastErrorMessage)
        };
    }
}
