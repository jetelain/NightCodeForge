using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Resolves inference provider flags, OS keyring credentials, cross-model judge candidates,
/// model family diversity warnings, and WSL2 host gateway IP translations for <c>diffguard</c>.
/// </summary>
public class DiffGuardEndpointResolver : IDiffGuardEndpointResolver
{
    private const int GatewayProbeTimeoutSeconds = 10;
    private const int LoopbackProbeTimeoutSeconds = 3;
    private const string HostDockerInternal = "host.docker.internal";
    private const string IpRouteGatewayCommand = "ip route show default | awk '$2==\"via\"{print $3}'";
    private const string ResolvConfNameserverCommand = "awk '/^nameserver/{print $2}' /etc/resolv.conf";
    private const string AirGappedBlockedJudgeEndpointLogTemplate =
        "Air-Gapped mode (Security:AirGappedMode) blocks DiffGuard LLM judge endpoint '{Endpoint}'; degrading cleanly to static analysis (--no-llm).";

    private readonly IOptionsMonitor<LlmProviderOptions> _llmProviderOptions;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly IApiKeySecretStore _apiKeySecretStore;
    private readonly ILlmModelCatalogService _modelCatalogService;
    private readonly ITaskRepository _taskRepository;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<DiffGuardEndpointResolver> _logger;

    public DiffGuardEndpointResolver(
        IOptionsMonitor<LlmProviderOptions> llmProviderOptions,
        IOptionsMonitor<SecurityOptions> securityOptions,
        IApiKeySecretStore apiKeySecretStore,
        ILlmModelCatalogService modelCatalogService,
        ITaskRepository taskRepository,
        IProcessRunner processRunner,
        ILogger<DiffGuardEndpointResolver> logger)
    {
        _llmProviderOptions = llmProviderOptions ?? throw new ArgumentNullException(nameof(llmProviderOptions));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _apiKeySecretStore = apiKeySecretStore ?? throw new ArgumentNullException(nameof(apiKeySecretStore));
        _modelCatalogService = modelCatalogService ?? throw new ArgumentNullException(nameof(modelCatalogService));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<DiffGuardEndpointResolution> ResolveAsync(
        DiffGuardEndpointResolutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Options);

        if (!request.Options.EnableLlmJudge)
        {
            return new DiffGuardEndpointResolution(
                UseLlmJudge: false,
                LlmProvider: null,
                LlmModel: null,
                LlmEndpoint: null,
                ApiKey: null,
                JudgeModelUnavailable: false,
                ImplementationModelId: request.ImplementationModelId,
                ModelFamilyWarningNotice: null);
        }

        var llmOptions = _llmProviderOptions.CurrentValue
            ?? throw new SecurityGuardrailExecutionException("LLM provider options are unavailable for DiffGuard endpoint resolution.");

        var preCheckEndpoint = ResolveRawEndpointCandidate(llmOptions);
        if (_securityOptions.CurrentValue.AirGappedMode &&
            !string.IsNullOrWhiteSpace(preCheckEndpoint) &&
            !SecurityOptions.IsExplicitLoopbackHttpUrl(preCheckEndpoint))
        {
            _logger.LogWarning(
                AirGappedBlockedJudgeEndpointLogTemplate,
                preCheckEndpoint);
            return CreateStaticOnlyResolution(llmOptions.ProviderType, request.ImplementationModelId, judgeModelUnavailable: true);
        }

        var selectedJudgeModel = await ResolveJudgeModelAsync(request.Options, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(selectedJudgeModel))
        {
            return CreateStaticOnlyResolution(llmOptions.ProviderType, request.ImplementationModelId, judgeModelUnavailable: true);
        }

        var (providerName, rawEndpoint, apiKey) = ResolveProviderAndEndpoint(llmOptions);
        if (_securityOptions.CurrentValue.AirGappedMode &&
            !SecurityOptions.IsExplicitLoopbackHttpUrl(rawEndpoint))
        {
            _logger.LogWarning(
                AirGappedBlockedJudgeEndpointLogTemplate,
                rawEndpoint);
            return CreateStaticOnlyResolution(llmOptions.ProviderType, request.ImplementationModelId, judgeModelUnavailable: true);
        }

        var effectiveEndpoint = request.UseWsl
            ? await TranslateWslLoopbackEndpointAsync(rawEndpoint, request.WslDistribution, cancellationToken).ConfigureAwait(false)
            : rawEndpoint;

        var implementationModelId = await ResolveImplementationModelIdAsync(
            request.TaskId,
            request.ImplementationModelId,
            llmOptions,
            cancellationToken).ConfigureAwait(false);

        string? familyWarning = null;
        if (ModelFamilyNormalizer.IsSameFamily(selectedJudgeModel, implementationModelId))
        {
            var family = ModelFamilyNormalizer.ExtractFamily(selectedJudgeModel);
            familyWarning =
                $"DiffGuard LLM judge model '{selectedJudgeModel}' shares base model family '{family}' with implementation model '{implementationModelId}'. Consider configuring a distinct model family for cross-model review.";
            _logger.LogWarning("{Warning}", familyWarning);
        }

        return new DiffGuardEndpointResolution(
            UseLlmJudge: true,
            LlmProvider: providerName,
            LlmModel: selectedJudgeModel,
            LlmEndpoint: effectiveEndpoint,
            ApiKey: apiKey,
            JudgeModelUnavailable: false,
            ImplementationModelId: implementationModelId,
            ModelFamilyWarningNotice: familyWarning);
    }

    private static DiffGuardEndpointResolution CreateStaticOnlyResolution(
        LlmProviderType providerType,
        string? implementationModelId,
        bool judgeModelUnavailable) =>
        new(
            UseLlmJudge: false,
            LlmProvider: ResolveProviderName(providerType),
            LlmModel: null,
            LlmEndpoint: null,
            ApiKey: null,
            JudgeModelUnavailable: judgeModelUnavailable,
            ImplementationModelId: implementationModelId,
            ModelFamilyWarningNotice: null);

    private static string? ResolveRawEndpointCandidate(LlmProviderOptions llmOptions)
    {
        if (llmOptions.ProviderType == LlmProviderType.OpenAiCompatible)
        {
            var rawOpenAiEndpoint = llmOptions.EffectiveEndpoint;
            if (string.IsNullOrWhiteSpace(rawOpenAiEndpoint))
            {
                return null;
            }

            return ApiKeyEndpointNormalizer.TryNormalizeEndpoint(rawOpenAiEndpoint, out var normalized)
                ? normalized
                : rawOpenAiEndpoint.Trim().TrimEnd('/');
        }

        return string.IsNullOrWhiteSpace(llmOptions.EffectiveEndpoint)
            ? LlmProviderOptions.DefaultEndpoint
            : llmOptions.EffectiveEndpoint.Trim();
    }

    private static string ResolveProviderName(LlmProviderType providerType) =>
        providerType == LlmProviderType.OpenAiCompatible
            ? SecurityConstants.DiffGuardProviderOpenAi
            : SecurityConstants.DiffGuardProviderOllama;

    private (string ProviderName, string RawEndpoint, string? ApiKey) ResolveProviderAndEndpoint(LlmProviderOptions llmOptions)
    {
        if (llmOptions.ProviderType == LlmProviderType.OpenAiCompatible)
        {
            var rawOpenAiEndpoint = llmOptions.EffectiveEndpoint;
            if (string.IsNullOrWhiteSpace(rawOpenAiEndpoint))
            {
                throw new SecurityGuardrailExecutionException(
                    "OpenAI-compatible endpoint is not configured for DiffGuard LLM judge.");
            }

            var endpoint = ApiKeyEndpointNormalizer.TryNormalizeEndpoint(rawOpenAiEndpoint, out var normalized)
                ? normalized
                : rawOpenAiEndpoint.Trim().TrimEnd('/');
            var apiKey = _apiKeySecretStore.ResolveEffectiveOpenAiApiKey(endpoint);
            return (SecurityConstants.DiffGuardProviderOpenAi, endpoint, apiKey);
        }

        var ollamaEndpoint = string.IsNullOrWhiteSpace(llmOptions.EffectiveEndpoint)
            ? LlmProviderOptions.DefaultEndpoint
            : llmOptions.EffectiveEndpoint;

        return (SecurityConstants.DiffGuardProviderOllama, ollamaEndpoint, null);
    }

    private async Task<string?> ResolveJudgeModelAsync(
        SecurityGuardrailOptions options,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.ExplicitJudgeModelId))
        {
            return options.ExplicitJudgeModelId.Trim();
        }

        var preferredModels = (options.PreferredJudgeModels ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .ToList();

        if (preferredModels.Count == 0)
        {
            return null;
        }

        IReadOnlyList<AvailableModelInfo> availableModels;
        try
        {
            availableModels = await _modelCatalogService.GetAvailableModelsAsync(cancellationToken).ConfigureAwait(false)
                ?? Array.Empty<AvailableModelInfo>();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed querying LLM model catalog for DiffGuard judge resolution; falling back to static scan with --no-llm.");
            return null;
        }

        foreach (var preferred in preferredModels)
        {
            var matched = TryMatchModelCandidate(availableModels, preferred);
            if (matched != null)
            {
                return matched;
            }

            var slashIdx = preferred.LastIndexOf('/');
            if (slashIdx >= 0 && slashIdx + 1 < preferred.Length)
            {
                var shortName = preferred[(slashIdx + 1)..].Trim();
                if (!string.IsNullOrEmpty(shortName))
                {
                    var shortMatched = TryMatchModelCandidate(availableModels, shortName);
                    if (shortMatched != null)
                    {
                        return shortMatched;
                    }
                }
            }
        }

        return null;
    }

    private static string? TryMatchModelCandidate(
        IReadOnlyList<AvailableModelInfo> availableModels,
        string candidate)
    {
        var trimmedIds = availableModels
            .Select(m => m.ModelId?.Trim())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => id!)
            .ToList();

        var exactMatch = trimmedIds.FirstOrDefault(id =>
            string.Equals(id, candidate, StringComparison.OrdinalIgnoreCase));
        if (exactMatch != null)
        {
            return exactMatch;
        }

        const string latestSuffix = ":latest";
        var baseCandidate = candidate.EndsWith(latestSuffix, StringComparison.OrdinalIgnoreCase)
            ? candidate[..^latestSuffix.Length]
            : candidate;

        if (!string.Equals(baseCandidate, candidate, StringComparison.OrdinalIgnoreCase))
        {
            var untaggedMatch = trimmedIds.FirstOrDefault(id =>
                string.Equals(id, baseCandidate, StringComparison.OrdinalIgnoreCase));
            if (untaggedMatch != null)
            {
                return untaggedMatch;
            }
        }

        if (!candidate.Contains(':', StringComparison.Ordinal))
        {
            var taggedCandidates = trimmedIds
                .Where(id => id.StartsWith(baseCandidate + ":", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (taggedCandidates.Count > 0)
            {
                var latest = taggedCandidates.FirstOrDefault(id =>
                    string.Equals(id, $"{baseCandidate}:latest", StringComparison.OrdinalIgnoreCase));
                return latest ?? taggedCandidates[0];
            }
        }

        // Match registry-prefixed model IDs (e.g., "hf.co/org/security-judge:latest" matching "org/security-judge")
        var registryMatches = trimmedIds
            .Where(id => id.EndsWith("/" + candidate, StringComparison.OrdinalIgnoreCase) ||
                         id.EndsWith("/" + baseCandidate, StringComparison.OrdinalIgnoreCase) ||
                         (!candidate.Contains(':', StringComparison.Ordinal) &&
                          id.Contains("/" + baseCandidate + ":", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (registryMatches.Count > 0)
        {
            var latestRegistry = registryMatches.FirstOrDefault(id =>
                id.EndsWith("/" + baseCandidate + ":latest", StringComparison.OrdinalIgnoreCase) ||
                id.EndsWith("/" + baseCandidate, StringComparison.OrdinalIgnoreCase));
            return latestRegistry ?? registryMatches[0];
        }

        return null;
    }

    private async Task<string?> ResolveImplementationModelIdAsync(
        int taskId,
        string? explicitImplementationModelId,
        LlmProviderOptions llmOptions,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitImplementationModelId))
        {
            return explicitImplementationModelId.Trim();
        }

        if (taskId > 0)
        {
            var conversations = await _taskRepository.GetConversationsAsync(taskId, cancellationToken).ConfigureAwait(false);
            var latestImplConv = (conversations ?? Array.Empty<Conversation>())
                .Where(c => string.Equals(c.StageId, StandardStageIds.Implementation, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(c.ModelName))
                .OrderByDescending(c => c.AttemptIndex)
                .ThenByDescending(c => c.StartedAt)
                .ThenByDescending(c => c.Id)
                .FirstOrDefault();

            if (latestImplConv != null)
            {
                return latestImplConv.ModelName!.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(llmOptions.CoderModelId))
        {
            return llmOptions.CoderModelId.Trim();
        }

        return string.IsNullOrWhiteSpace(llmOptions.DefaultModelId) ? null : llmOptions.DefaultModelId.Trim();
    }

    private async Task<string> TranslateWslLoopbackEndpointAsync(
        string endpoint,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !IsLoopbackHost(uri.DnsSafeHost))
        {
            return endpoint;
        }

        if (uri.Port > 0 && await IsWslLoopbackPortReachableAsync(uri.DnsSafeHost, uri.Port, wslDistribution, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug(
                "Loopback endpoint '{OriginalEndpoint}' is directly reachable from WSL2 (mirrored networking); keeping unchanged.",
                endpoint);
            return endpoint;
        }

        var gatewayHost = await ResolveWslHostGatewayAsync(wslDistribution, cancellationToken).ConfigureAwait(false);
        var builder = new UriBuilder(uri)
        {
            Host = gatewayHost
        };

        if (uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        var rebuilt = builder.Uri.ToString();
        if (!endpoint.EndsWith("/", StringComparison.Ordinal) &&
            uri.AbsolutePath == "/" &&
            rebuilt.EndsWith("/", StringComparison.Ordinal))
        {
            rebuilt = rebuilt.TrimEnd('/');
        }

        _logger.LogDebug(
            "Translated loopback endpoint '{OriginalEndpoint}' to WSL host gateway endpoint '{TranslatedEndpoint}'.",
            endpoint,
            rebuilt);
        return rebuilt;
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var trimmed = host.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2)
        {
            trimmed = trimmed[1..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out var ip) && IPAddress.IsLoopback(ip);
    }

    private async Task<string> ResolveWslHostGatewayAsync(string? wslDistribution, CancellationToken cancellationToken)
    {
        var routeIp = await ProbeWslIpCommandAsync(wslDistribution, IpRouteGatewayCommand, cancellationToken).ConfigureAwait(false);
        if (routeIp != null)
        {
            return routeIp;
        }

        var resolvIp = await ProbeWslIpCommandAsync(wslDistribution, ResolvConfNameserverCommand, cancellationToken).ConfigureAwait(false);
        if (resolvIp != null)
        {
            return resolvIp;
        }

        _logger.LogWarning(
            "Unable to resolve Windows host IP from WSL default route or /etc/resolv.conf; falling back to '{FallbackHost}'.",
            HostDockerInternal);
        return HostDockerInternal;
    }

    private async Task<bool> IsWslLoopbackPortReachableAsync(
        string host,
        int port,
        string? wslDistribution,
        CancellationToken cancellationToken)
    {
        var trimmedHost = host.Trim().Trim('[', ']');
        var isIpv6 = IPAddress.TryParse(trimmedHost, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6;
        var probeHost = isIpv6 ? "::1" : "127.0.0.1";
        var args = BuildWslBashArgs(wslDistribution, $"exec 3<>/dev/tcp/{probeHost}/{port}");
        try
        {
            var result = await _processRunner.RunAsync(new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = args,
                TimeoutSeconds = LoopbackProbeTimeoutSeconds
            }, cancellationToken).ConfigureAwait(false);

            return result?.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WSL loopback TCP probe on {Host}:{Port} failed.", probeHost, port);
            return false;
        }
    }

    private async Task<string?> ProbeWslIpCommandAsync(
        string? wslDistribution,
        string shellCommand,
        CancellationToken cancellationToken)
    {
        var args = BuildWslBashArgs(wslDistribution, shellCommand);

        try
        {
            var result = await _processRunner.RunAsync(new ProcessStartSpec
            {
                FileName = "wsl.exe",
                ArgumentList = args,
                TimeoutSeconds = GatewayProbeTimeoutSeconds
            }, cancellationToken).ConfigureAwait(false);

            if (result == null || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                return null;
            }

            var candidates = result.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var candidate in candidates)
            {
                if (!IPAddress.TryParse(candidate, out var ip) || IPAddress.IsLoopback(ip))
                {
                    continue;
                }

                if (ip.AddressFamily == AddressFamily.InterNetworkV6 && (ip.IsIPv6LinkLocal || ip.ScopeId != 0))
                {
                    continue;
                }

                return ip.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WSL host gateway probe command '{Command}' failed.", shellCommand);
        }

        return null;
    }

    private static List<string> BuildWslBashArgs(string? wslDistribution, string shellCommand)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(wslDistribution))
        {
            args.Add("-d");
            args.Add(wslDistribution.Trim());
        }

        args.Add("--exec");
        args.Add("bash");
        args.Add("-c");
        args.Add(shellCommand);
        return args;
    }
}
