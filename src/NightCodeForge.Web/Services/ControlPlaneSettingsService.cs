using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Raised when an unknown or deferred settings section name is requested via <c>/api/v1/settings/{section}</c>
/// or <c>/api/v1/workspaces/{id}/settings/{section}</c>.
/// </summary>
public sealed class UnknownSettingsSectionException : InvalidOperationException
{
    public UnknownSettingsSectionException(string section, int? workspaceId)
        : base(workspaceId.HasValue
            ? $"Unknown workspace settings section '{section}'. Supported sections: {string.Join(", ", ControlPlaneSettingsSections.WorkspaceSections)}."
            : $"Unknown global settings section '{section}'. Supported sections: {string.Join(", ", ControlPlaneSettingsSections.GlobalSections)}.")
    {
        Section = section;
        WorkspaceId = workspaceId;
    }

    public string Section { get; }
    public int? WorkspaceId { get; }
}

/// <summary>
/// Application service backing secret-safe global and workspace-scoped <c>/api/v1/*</c> settings endpoints.
/// Never returns plaintext secrets on GET; persists write-only secrets strictly via OS keyring stores.
/// </summary>
public interface IControlPlaneSettingsService
{
    Task<ControlPlaneSettingsResponse> GetGlobalAsync(string section, CancellationToken cancellationToken);
    Task<ControlPlaneSettingsResponse> PatchGlobalAsync(string section, JsonElement patch, string actor, CancellationToken cancellationToken);
    Task<ControlPlaneSettingsResponse> GetWorkspaceAsync(int workspaceId, string section, CancellationToken cancellationToken);
    Task<ControlPlaneSettingsResponse> PatchWorkspaceAsync(int workspaceId, string section, JsonElement patch, CancellationToken cancellationToken);
}

public sealed class ControlPlaneSettingsService : IControlPlaneSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private readonly IOptionsMonitor<LlmProviderOptions> _llmOptions;
    private readonly ILlmConfigurationWriter _llmConfigWriter;
    private readonly IApiKeySecretStore _apiKeySecretStore;
    private readonly IAgentProfileSettingsService _profileSettingsService;
    private readonly ControlPlaneSecuritySettingsFacade _securityFacade;
    private readonly IWebSearchSettingsService _webSearchSettingsService;
    private readonly IGlobalOptimizationSettingsService _optimizationSettingsService;
    private readonly ISandboxCustomizationUiService _sandboxUiService;
    private readonly ILlmWorkerConcurrencyManager _concurrencyManager;
    private readonly ControlPlaneGitHubSettingsFacade _gitHubFacade;

    public ControlPlaneSettingsService(
        IOptionsMonitor<LlmProviderOptions> llmOptions,
        ILlmConfigurationWriter llmConfigWriter,
        IApiKeySecretStore apiKeySecretStore,
        IAgentProfileSettingsService profileSettingsService,
        ControlPlaneSecuritySettingsFacade securityFacade,
        IWebSearchSettingsService webSearchSettingsService,
        IGlobalOptimizationSettingsService optimizationSettingsService,
        ISandboxCustomizationUiService sandboxUiService,
        ILlmWorkerConcurrencyManager concurrencyManager,
        ControlPlaneGitHubSettingsFacade gitHubFacade)
    {
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _llmConfigWriter = llmConfigWriter ?? throw new ArgumentNullException(nameof(llmConfigWriter));
        _apiKeySecretStore = apiKeySecretStore ?? throw new ArgumentNullException(nameof(apiKeySecretStore));
        _profileSettingsService = profileSettingsService ?? throw new ArgumentNullException(nameof(profileSettingsService));
        _securityFacade = securityFacade ?? throw new ArgumentNullException(nameof(securityFacade));
        _webSearchSettingsService = webSearchSettingsService ?? throw new ArgumentNullException(nameof(webSearchSettingsService));
        _optimizationSettingsService = optimizationSettingsService ?? throw new ArgumentNullException(nameof(optimizationSettingsService));
        _sandboxUiService = sandboxUiService ?? throw new ArgumentNullException(nameof(sandboxUiService));
        _concurrencyManager = concurrencyManager ?? throw new ArgumentNullException(nameof(concurrencyManager));
        _gitHubFacade = gitHubFacade ?? throw new ArgumentNullException(nameof(gitHubFacade));
    }

    public async Task<ControlPlaneSettingsResponse> GetGlobalAsync(string section, CancellationToken cancellationToken)
    {
        var normalized = NormalizeSection(section);
        return normalized switch
        {
            ControlPlaneSettingsSections.Llm => BuildLlmResponse(_llmOptions.CurrentValue, restartRequired: null, message: null),
            ControlPlaneSettingsSections.Profiles => new ControlPlaneSettingsResponse(
                ControlPlaneSettingsSections.Profiles,
                null,
                new ControlPlaneAgentProfilesSettingsDto(
                    HasWorkspaceOverrides: false,
                    Profiles: (await _profileSettingsService.GetGlobalProfilesAsync(cancellationToken)).Select(ToProfileDto).ToList())),
            ControlPlaneSettingsSections.Security => _securityFacade.GetGlobalSecurity(),
            ControlPlaneSettingsSections.WebSearch => BuildWebSearchResponse(_webSearchSettingsService.GetSettings()),
            ControlPlaneSettingsSections.Optimization => BuildOptimizationResponse(_optimizationSettingsService.GetFlags()),
            ControlPlaneSettingsSections.Sandbox => await BuildGlobalSandboxResponseAsync(cancellationToken),
            ControlPlaneSettingsSections.Egress => await _securityFacade.GetGlobalEgressAsync(cancellationToken),
            ControlPlaneSettingsSections.MarkdownFetchSafety => await _securityFacade.GetGlobalMarkdownFetchSafetyAsync(cancellationToken),
            _ => throw new UnknownSettingsSectionException(section, null)
        };
    }

    public async Task<ControlPlaneSettingsResponse> PatchGlobalAsync(string section, JsonElement patch, string actor, CancellationToken cancellationToken)
    {
        var normalized = NormalizeSection(section);
        return normalized switch
        {
            ControlPlaneSettingsSections.Llm => await PatchLlmAsync(patch, actor, cancellationToken),
            ControlPlaneSettingsSections.Profiles => await PatchGlobalProfilesAsync(patch, cancellationToken),
            ControlPlaneSettingsSections.Security => await _securityFacade.PatchGlobalSecurityAsync(patch, cancellationToken),
            ControlPlaneSettingsSections.WebSearch => await PatchWebSearchAsync(patch, cancellationToken),
            ControlPlaneSettingsSections.Optimization => await PatchOptimizationAsync(patch, cancellationToken),
            ControlPlaneSettingsSections.Sandbox => await PatchGlobalSandboxAsync(patch, cancellationToken),
            ControlPlaneSettingsSections.Egress => await _securityFacade.PatchGlobalEgressAsync(patch, cancellationToken),
            ControlPlaneSettingsSections.MarkdownFetchSafety => await _securityFacade.PatchGlobalMarkdownFetchSafetyAsync(patch, cancellationToken),
            _ => throw new UnknownSettingsSectionException(section, null)
        };
    }

    public async Task<ControlPlaneSettingsResponse> GetWorkspaceAsync(int workspaceId, string section, CancellationToken cancellationToken)
    {
        var normalized = NormalizeSection(section);
        return normalized switch
        {
            ControlPlaneSettingsSections.Profiles => await GetWorkspaceProfilesResponseAsync(workspaceId, cancellationToken),
            ControlPlaneSettingsSections.Security => await _securityFacade.GetWorkspaceSecurityAsync(workspaceId, cancellationToken),
            ControlPlaneSettingsSections.Sandbox => await BuildWorkspaceSandboxResponseAsync(workspaceId, cancellationToken),
            ControlPlaneSettingsSections.GitHub => await _gitHubFacade.GetWorkspaceGitHubAsync(workspaceId, cancellationToken),
            _ => throw new UnknownSettingsSectionException(section, workspaceId)
        };
    }

    public async Task<ControlPlaneSettingsResponse> PatchWorkspaceAsync(int workspaceId, string section, JsonElement patch, CancellationToken cancellationToken)
    {
        var normalized = NormalizeSection(section);
        return normalized switch
        {
            ControlPlaneSettingsSections.Profiles => await PatchWorkspaceProfilesAsync(workspaceId, patch, cancellationToken),
            ControlPlaneSettingsSections.Security => await _securityFacade.PatchWorkspaceSecurityAsync(workspaceId, patch, cancellationToken),
            ControlPlaneSettingsSections.Sandbox => await PatchWorkspaceSandboxAsync(workspaceId, patch, cancellationToken),
            ControlPlaneSettingsSections.GitHub => await _gitHubFacade.PatchWorkspaceGitHubAsync(workspaceId, patch, cancellationToken),
            _ => throw new UnknownSettingsSectionException(section, workspaceId)
        };
    }

    // ---- LLM Settings ----

    private ControlPlaneSettingsResponse BuildLlmResponse(LlmProviderOptions opts, bool? restartRequired, string? message)
    {
        var openAiEndpoint = opts.OpenAiCompatible?.Endpoint ?? string.Empty;
        var hasOpenAiKey = !string.IsNullOrWhiteSpace(openAiEndpoint) && _apiKeySecretStore.HasOpenAiApiKey(openAiEndpoint);
        var hasEffectiveKey = opts.ProviderType == LlmProviderType.OpenAiCompatible
            ? hasOpenAiKey
            : (!string.IsNullOrWhiteSpace(opts.Endpoint) && _apiKeySecretStore.HasOpenAiApiKey(opts.Endpoint));

        var dto = new ControlPlaneLlmSettingsDto(
            ProviderType: opts.ProviderType.ToString(),
            Endpoint: opts.Endpoint ?? string.Empty,
            RequestTimeoutMinutes: opts.RequestTimeoutMinutes,
            MaxConcurrentInferenceTasks: opts.MaxConcurrentInferenceTasks,
            ContextWindowTokens: opts.ContextWindowTokens,
            StreamIdleTimeoutMinutes: opts.StreamIdleTimeoutMinutes,
            DefaultModelId: opts.DefaultModelId,
            DefaultThinkingEffort: opts.DefaultThinkingEffort.ToString(),
            ReasoningEffort: opts.ReasoningEffort,
            CoderModelId: opts.CoderModelId,
            CoderThinkingEffort: opts.CoderThinkingEffort?.ToString(),
            ArchitectModelId: opts.ArchitectModelId,
            ArchitectThinkingEffort: opts.ArchitectThinkingEffort?.ToString(),
            ExpertHarnessId: opts.ExpertHarnessId,
            ExpertModelId: opts.ExpertModelId,
            ExpertThinkingEffort: opts.ExpertThinkingEffort?.ToString(),
            OpenAiCompatible: new ControlPlaneOpenAiCompatibleSettingsDto(
                Endpoint: openAiEndpoint,
                OrganizationId: opts.OpenAiCompatible?.OrganizationId,
                HasApiKey: hasOpenAiKey),
            HasApiKey: hasEffectiveKey,
            ApiKey: null);

        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.Llm,
            WorkspaceId: null,
            Settings: dto,
            RestartRequired: restartRequired,
            Message: message);
    }

    private async Task<ControlPlaneSettingsResponse> PatchLlmAsync(JsonElement patch, string actor, CancellationToken cancellationToken)
    {
        RequireObject(patch, "llm");
        var current = _llmOptions.CurrentValue;

        LlmProviderType? newProviderType = null;
        string? newEndpoint = null;
        double? newRequestTimeout = null;
        int? newConcurrency = null;
        int? newContextWindow = null;
        double? newIdleTimeout = null;
        string? newDefaultModel = null;
        var hasDefaultModel = false;
        ThinkingEffort? newDefaultEffort = null;
        string? newReasoningEffort = null;
        string? newCoderModel = null;
        var hasCoderModel = false;
        ThinkingEffort? newCoderEffort = null;
        string? newArchitectModel = null;
        var hasArchitectModel = false;
        ThinkingEffort? newArchitectEffort = null;
        string? newExpertHarness = null;
        string? newExpertModel = null;
        ThinkingEffort? newExpertEffort = null;
        string? newOpenAiEndpoint = null;
        string? newOpenAiOrgId = null;
        var hasOpenAiOrgId = false;
        string? writeOnlyApiKey = null;
        var clearApiKey = false;

        if (TryProp(patch, "providerType", out var ptEl))
        {
            var raw = ReadString(ptEl, "providerType");
            if (!Enum.TryParse<LlmProviderType>(raw, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            {
                throw new ArgumentException($"Invalid providerType '{raw}'.");
            }
            newProviderType = parsed;
        }

        if (TryProp(patch, "endpoint", out var epEl))
        {
            var raw = ReadString(epEl, "endpoint");
            ValidateHttpUrl(raw, "endpoint");
            newEndpoint = raw!.Trim();
        }

        if (TryProp(patch, "requestTimeoutMinutes", out var rtEl))
        {
            var val = ReadDouble(rtEl, "requestTimeoutMinutes");
            if (!double.IsFinite(val) || val <= 0 || val > 180)
            {
                throw new ArgumentException("requestTimeoutMinutes must be between 0 (exclusive) and 180.");
            }
            newRequestTimeout = val;
        }

        if (TryProp(patch, "maxConcurrentInferenceTasks", out var mcEl))
        {
            var val = ReadInt(mcEl, "maxConcurrentInferenceTasks");
            newConcurrency = LlmWorkerConcurrencyValidation.ValidateWorkerCount(val);
        }

        if (TryProp(patch, "contextWindowTokens", out var cwEl))
        {
            var val = ReadInt(cwEl, "contextWindowTokens");
            if (val < 1024 || val > 2_000_000)
            {
                throw new ArgumentException("contextWindowTokens must be between 1024 and 2000000.");
            }
            newContextWindow = val;
        }

        if (TryProp(patch, "streamIdleTimeoutMinutes", out var siEl))
        {
            var val = ReadDouble(siEl, "streamIdleTimeoutMinutes");
            if (!double.IsFinite(val) || val <= 0 || val > 180)
            {
                throw new ArgumentException("streamIdleTimeoutMinutes must be between 0 (exclusive) and 180.");
            }
            newIdleTimeout = val;
        }

        if (TryProp(patch, "defaultModelId", out var dmEl))
        {
            hasDefaultModel = true;
            newDefaultModel = dmEl.ValueKind == JsonValueKind.Null ? null : ReadString(dmEl, "defaultModelId")?.Trim();
        }

        if (TryProp(patch, "defaultThinkingEffort", out var deEl))
        {
            newDefaultEffort = ParseThinkingEffort(ReadString(deEl, "defaultThinkingEffort"), "defaultThinkingEffort");
        }

        if (TryProp(patch, "reasoningEffort", out var reEl))
        {
            newReasoningEffort = reEl.ValueKind == JsonValueKind.Null ? null : ReadString(reEl, "reasoningEffort")?.Trim();
        }

        if (TryProp(patch, "coderModelId", out var cmEl))
        {
            hasCoderModel = true;
            newCoderModel = cmEl.ValueKind == JsonValueKind.Null ? null : ReadString(cmEl, "coderModelId")?.Trim();
        }

        if (TryProp(patch, "coderThinkingEffort", out var ceEl) && ceEl.ValueKind != JsonValueKind.Null)
        {
            newCoderEffort = ParseThinkingEffort(ReadString(ceEl, "coderThinkingEffort"), "coderThinkingEffort");
        }

        if (TryProp(patch, "architectModelId", out var amEl))
        {
            hasArchitectModel = true;
            newArchitectModel = amEl.ValueKind == JsonValueKind.Null ? null : ReadString(amEl, "architectModelId")?.Trim();
        }

        if (TryProp(patch, "architectThinkingEffort", out var aeEl) && aeEl.ValueKind != JsonValueKind.Null)
        {
            newArchitectEffort = ParseThinkingEffort(ReadString(aeEl, "architectThinkingEffort"), "architectThinkingEffort");
        }

        if (TryProp(patch, "expertHarnessId", out var ehEl))
        {
            newExpertHarness = ehEl.ValueKind == JsonValueKind.Null ? null : ReadString(ehEl, "expertHarnessId")?.Trim();
        }

        if (TryProp(patch, "expertModelId", out var emEl))
        {
            newExpertModel = emEl.ValueKind == JsonValueKind.Null ? null : ReadString(emEl, "expertModelId")?.Trim();
        }

        if (TryProp(patch, "expertThinkingEffort", out var eeEl) && eeEl.ValueKind != JsonValueKind.Null)
        {
            newExpertEffort = ParseThinkingEffort(ReadString(eeEl, "expertThinkingEffort"), "expertThinkingEffort");
        }

        if (TryProp(patch, "openAiCompatible", out var oaEl))
        {
            RequireObject(oaEl, "openAiCompatible");
            if (TryProp(oaEl, "endpoint", out var oaEpEl))
            {
                var raw = ReadString(oaEpEl, "openAiCompatible.endpoint");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    ValidateHttpUrl(raw, "openAiCompatible.endpoint");
                }
                newOpenAiEndpoint = raw?.Trim() ?? string.Empty;
            }
            if (TryProp(oaEl, "organizationId", out var orgEl))
            {
                hasOpenAiOrgId = true;
                newOpenAiOrgId = orgEl.ValueKind == JsonValueKind.Null ? null : ReadString(orgEl, "openAiCompatible.organizationId")?.Trim();
            }
            if (TryProp(oaEl, "apiKey", out var oaKeyEl))
            {
                writeOnlyApiKey = oaKeyEl.ValueKind == JsonValueKind.Null ? null : ReadString(oaKeyEl, "openAiCompatible.apiKey");
                if (oaKeyEl.ValueKind == JsonValueKind.Null || string.IsNullOrEmpty(writeOnlyApiKey))
                {
                    clearApiKey = true;
                }
            }
        }

        if (TryProp(patch, "apiKey", out var keyEl))
        {
            writeOnlyApiKey = keyEl.ValueKind == JsonValueKind.Null ? null : ReadString(keyEl, "apiKey");
            if (keyEl.ValueKind == JsonValueKind.Null || string.IsNullOrEmpty(writeOnlyApiKey))
            {
                clearApiKey = true;
            }
        }

        var effectiveProvider = newProviderType ?? current.ProviderType;
        var effectiveEndpoint = newEndpoint ?? current.Endpoint;
        var effectiveOpenAiEndpoint = newOpenAiEndpoint ?? current.OpenAiCompatible?.Endpoint ?? string.Empty;
        var secretEndpoint = effectiveProvider == LlmProviderType.OpenAiCompatible && !string.IsNullOrWhiteSpace(effectiveOpenAiEndpoint)
            ? effectiveOpenAiEndpoint
            : effectiveEndpoint;

        var hasOtherConfigMutation =
            newProviderType.HasValue || newEndpoint is not null || newRequestTimeout.HasValue ||
            newContextWindow.HasValue || newIdleTimeout.HasValue ||
            hasDefaultModel || newDefaultEffort.HasValue || newReasoningEffort is not null ||
            hasCoderModel || newCoderEffort.HasValue || hasArchitectModel || newArchitectEffort.HasValue ||
            newExpertHarness is not null || newExpertModel is not null || newExpertEffort.HasValue ||
            newOpenAiEndpoint is not null || hasOpenAiOrgId;

        var hasSecretMutation = !string.IsNullOrEmpty(writeOnlyApiKey) || clearApiKey;
        var isConcurrencyOnlyChange = newConcurrency.HasValue && !hasOtherConfigMutation && !hasSecretMutation;

        if (isConcurrencyOnlyChange)
        {
            var changeResult = await _concurrencyManager.RequestConcurrencyChangeAsync(
                newConcurrency!.Value,
                applyWhenIdle: false,
                string.IsNullOrWhiteSpace(actor) ? AuditActors.Cli : actor,
                cancellationToken);

            var liveSnapshot = new LlmProviderOptions
            {
                ProviderType = effectiveProvider,
                Endpoint = effectiveEndpoint,
                RequestTimeoutMinutes = current.RequestTimeoutMinutes,
                MaxConcurrentInferenceTasks = newConcurrency.Value,
                ContextWindowTokens = current.ContextWindowTokens,
                StreamIdleTimeoutMinutes = current.StreamIdleTimeoutMinutes,
                DefaultModelId = current.DefaultModelId,
                DefaultThinkingEffort = current.DefaultThinkingEffort,
                ReasoningEffort = current.ReasoningEffort,
                CoderModelId = current.CoderModelId,
                CoderThinkingEffort = current.CoderThinkingEffort,
                ArchitectModelId = current.ArchitectModelId,
                ArchitectThinkingEffort = current.ArchitectThinkingEffort,
                ExpertHarnessId = current.ExpertHarnessId,
                ExpertModelId = current.ExpertModelId,
                ExpertThinkingEffort = current.ExpertThinkingEffort,
                OpenAiCompatible = new OpenAiCompatibleOptions
                {
                    Endpoint = effectiveOpenAiEndpoint,
                    OrganizationId = current.OpenAiCompatible?.OrganizationId
                }
            };

            return BuildLlmResponse(
                liveSnapshot,
                restartRequired: false,
                message: changeResult.Message);
        }

        // Persist write-only secret strictly in Pmad.KeySharp OS keyring — never config.json.
        if (!string.IsNullOrEmpty(writeOnlyApiKey))
        {
            ValidateHttpUrl(secretEndpoint, "endpoint");
            _apiKeySecretStore.SetOpenAiApiKey(secretEndpoint, writeOnlyApiKey);
        }
        else if (clearApiKey && !string.IsNullOrWhiteSpace(secretEndpoint))
        {
            _apiKeySecretStore.DeleteOpenAiApiKey(secretEndpoint);
        }

        var restartRequired =
            (newProviderType.HasValue && newProviderType.Value != current.ProviderType) ||
            (newEndpoint is not null && !string.Equals(newEndpoint, current.Endpoint, StringComparison.OrdinalIgnoreCase)) ||
            (newOpenAiEndpoint is not null && !string.Equals(newOpenAiEndpoint, current.OpenAiCompatible?.Endpoint ?? string.Empty, StringComparison.OrdinalIgnoreCase)) ||
            (newConcurrency.HasValue && newConcurrency.Value != current.MaxConcurrentInferenceTasks);

        var hasConfigMutation = hasOtherConfigMutation || newConcurrency.HasValue;

        if (hasConfigMutation)
        {
            await _llmConfigWriter.SaveProviderConfigurationAsync(opts =>
            {
                if (newProviderType.HasValue) opts.ProviderType = newProviderType.Value;
                if (newEndpoint is not null) opts.Endpoint = newEndpoint;
                if (newRequestTimeout.HasValue) opts.RequestTimeoutMinutes = newRequestTimeout.Value;
                if (newConcurrency.HasValue) opts.MaxConcurrentInferenceTasks = newConcurrency.Value;
                if (newContextWindow.HasValue) opts.ContextWindowTokens = newContextWindow.Value;
                if (newIdleTimeout.HasValue) opts.StreamIdleTimeoutMinutes = newIdleTimeout.Value;
                if (hasDefaultModel) opts.DefaultModelId = newDefaultModel;
                if (newDefaultEffort.HasValue) opts.DefaultThinkingEffort = newDefaultEffort.Value;
                if (newReasoningEffort is not null) opts.ReasoningEffort = newReasoningEffort;
                if (hasCoderModel) opts.CoderModelId = newCoderModel;
                if (newCoderEffort.HasValue) opts.CoderThinkingEffort = newCoderEffort.Value;
                if (hasArchitectModel) opts.ArchitectModelId = newArchitectModel;
                if (newArchitectEffort.HasValue) opts.ArchitectThinkingEffort = newArchitectEffort.Value;
                if (newExpertHarness is not null) opts.ExpertHarnessId = newExpertHarness;
                if (newExpertModel is not null) opts.ExpertModelId = newExpertModel;
                if (newExpertEffort.HasValue) opts.ExpertThinkingEffort = newExpertEffort.Value;
                if (newOpenAiEndpoint is not null)
                {
                    opts.OpenAiCompatible ??= new OpenAiCompatibleOptions();
                    opts.OpenAiCompatible.Endpoint = newOpenAiEndpoint;
                }
                if (hasOpenAiOrgId)
                {
                    opts.OpenAiCompatible ??= new OpenAiCompatibleOptions();
                    opts.OpenAiCompatible.OrganizationId = newOpenAiOrgId;
                }
            }, cancellationToken);
        }

        // Reflect patched values in response even before host restart reloads IOptionsMonitor.
        var snapshot = new LlmProviderOptions
        {
            ProviderType = effectiveProvider,
            Endpoint = effectiveEndpoint,
            RequestTimeoutMinutes = newRequestTimeout ?? current.RequestTimeoutMinutes,
            MaxConcurrentInferenceTasks = newConcurrency ?? current.MaxConcurrentInferenceTasks,
            ContextWindowTokens = newContextWindow ?? current.ContextWindowTokens,
            StreamIdleTimeoutMinutes = newIdleTimeout ?? current.StreamIdleTimeoutMinutes,
            DefaultModelId = hasDefaultModel ? newDefaultModel : current.DefaultModelId,
            DefaultThinkingEffort = newDefaultEffort ?? current.DefaultThinkingEffort,
            ReasoningEffort = newReasoningEffort ?? current.ReasoningEffort,
            CoderModelId = hasCoderModel ? newCoderModel : current.CoderModelId,
            CoderThinkingEffort = newCoderEffort ?? current.CoderThinkingEffort,
            ArchitectModelId = hasArchitectModel ? newArchitectModel : current.ArchitectModelId,
            ArchitectThinkingEffort = newArchitectEffort ?? current.ArchitectThinkingEffort,
            ExpertHarnessId = newExpertHarness ?? current.ExpertHarnessId,
            ExpertModelId = newExpertModel ?? current.ExpertModelId,
            ExpertThinkingEffort = newExpertEffort ?? current.ExpertThinkingEffort,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = effectiveOpenAiEndpoint,
                OrganizationId = hasOpenAiOrgId ? newOpenAiOrgId : current.OpenAiCompatible?.OrganizationId
            }
        };

        return BuildLlmResponse(
            snapshot,
            restartRequired: restartRequired,
            message: restartRequired
                ? "LLM provider changes persisted to config/config.json; restart the host to apply provider/endpoint/concurrency changes."
                : null);
    }

    // ---- Agent Profiles ----

    private async Task<ControlPlaneSettingsResponse> PatchGlobalProfilesAsync(JsonElement patch, CancellationToken cancellationToken)
    {
        RequireObject(patch, "profiles");
        if (!TryProp(patch, "profiles", out var listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("Global profiles patch must contain a 'profiles' array.");
        }

        var profiles = DeserializeProfiles(listEl);
        var saved = await _profileSettingsService.ReplaceGlobalProfilesAsync(profiles, cancellationToken);
        return new ControlPlaneSettingsResponse(
            ControlPlaneSettingsSections.Profiles,
            null,
            new ControlPlaneAgentProfilesSettingsDto(
                HasWorkspaceOverrides: false,
                Profiles: saved.Select(ToProfileDto).ToList()));
    }

    private async Task<ControlPlaneSettingsResponse> GetWorkspaceProfilesResponseAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var hasOverrides = await _profileSettingsService.HasWorkspaceOverridesAsync(workspaceId, cancellationToken);
        var profiles = hasOverrides
            ? await _profileSettingsService.GetWorkspaceProfilesAsync(workspaceId, cancellationToken)
            : await _profileSettingsService.GetGlobalProfilesAsync(cancellationToken);

        return new ControlPlaneSettingsResponse(
            ControlPlaneSettingsSections.Profiles,
            workspaceId,
            new ControlPlaneAgentProfilesSettingsDto(
                HasWorkspaceOverrides: hasOverrides,
                Profiles: profiles.Select(ToProfileDto).ToList()));
    }

    private async Task<ControlPlaneSettingsResponse> PatchWorkspaceProfilesAsync(int workspaceId, JsonElement patch, CancellationToken cancellationToken)
    {
        RequireObject(patch, "profiles");
        if (TryProp(patch, "resetToInherit", out var resetEl) && resetEl.ValueKind == JsonValueKind.True)
        {
            await _profileSettingsService.ResetWorkspaceProfilesToInheritAsync(workspaceId, cancellationToken);
            return await GetWorkspaceProfilesResponseAsync(workspaceId, cancellationToken);
        }

        if (!TryProp(patch, "profiles", out var listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("Workspace profiles patch must contain a 'profiles' array or 'resetToInherit: true'.");
        }

        var profiles = DeserializeProfiles(listEl);
        var saved = await _profileSettingsService.ReplaceWorkspaceProfilesAsync(workspaceId, profiles, cancellationToken);
        return new ControlPlaneSettingsResponse(
            ControlPlaneSettingsSections.Profiles,
            workspaceId,
            new ControlPlaneAgentProfilesSettingsDto(
                HasWorkspaceOverrides: true,
                Profiles: saved.Select(ToProfileDto).ToList()));
    }

    // ---- Web Search Settings ----

    private ControlPlaneSettingsResponse BuildWebSearchResponse(WebSearchSettings settings) =>
        new(
            ControlPlaneSettingsSections.WebSearch,
            null,
            new ControlPlaneWebSearchSettingsDto(
                Provider: settings.Provider,
                Endpoint: settings.Endpoint,
                DefaultMaxResults: settings.DefaultMaxResults,
                HasApiKey: _apiKeySecretStore.HasOllamaWebSearchApiKey()));

    private async Task<ControlPlaneSettingsResponse> PatchWebSearchAsync(JsonElement patch, CancellationToken cancellationToken)
    {
        RequireObject(patch, "web-search");
        var working = _webSearchSettingsService.GetSettings().Clone();
        string? writeOnlyKey = null;
        var clearKey = false;
        var hasSettingsMutation = false;

        if (TryProp(patch, "provider", out var providerEl))
        {
            var provider = ReadString(providerEl, "provider");
            if (string.IsNullOrWhiteSpace(provider))
            {
                throw new ArgumentException("Web search provider cannot be empty.");
            }
            working.Provider = provider.Trim();
            hasSettingsMutation = true;
        }

        if (TryProp(patch, "endpoint", out var epEl))
        {
            var ep = ReadString(epEl, "endpoint");
            ValidateHttpUrl(ep, "endpoint");
            working.Endpoint = ep!.Trim();
            hasSettingsMutation = true;
        }

        if (TryProp(patch, "defaultMaxResults", out var maxEl))
        {
            var maxResults = ReadInt(maxEl, "defaultMaxResults");
            if (maxResults < WebSearchSettings.MinMaxResultsCount || maxResults > WebSearchSettings.MaxMaxResultsCount)
            {
                throw new ArgumentException(
                    $"defaultMaxResults must be between {WebSearchSettings.MinMaxResultsCount} and {WebSearchSettings.MaxMaxResultsCount}.");
            }
            working.DefaultMaxResults = maxResults;
            hasSettingsMutation = true;
        }

        if (TryProp(patch, "apiKey", out var keyEl))
        {
            writeOnlyKey = keyEl.ValueKind == JsonValueKind.Null ? null : ReadString(keyEl, "apiKey");
            if (keyEl.ValueKind == JsonValueKind.Null || string.IsNullOrEmpty(writeOnlyKey))
            {
                clearKey = true;
            }
        }

        // Persist write-only secret before mutating SQLite settings so a keyring failure (503) leaves state clean.
        if (!string.IsNullOrEmpty(writeOnlyKey))
        {
            _apiKeySecretStore.SetOllamaWebSearchApiKey(writeOnlyKey);
        }
        else if (clearKey)
        {
            _apiKeySecretStore.DeleteOllamaWebSearchApiKey();
        }

        if (hasSettingsMutation)
        {
            await _webSearchSettingsService.UpdateSettingsAsync(working, cancellationToken);
        }

        return BuildWebSearchResponse(_webSearchSettingsService.GetSettings());
    }

    // ---- Optimization Settings ----

    private static ControlPlaneSettingsResponse BuildOptimizationResponse(LocalOptimizationFlags flags) =>
        new(
            ControlPlaneSettingsSections.Optimization,
            null,
            new ControlPlaneOptimizationSettingsDto(
                GuidedGrammarDecoding: flags.GuidedGrammarDecoding,
                DeterministicSymbolMap: flags.DeterministicSymbolMap,
                SmartCliOutputFiltering: flags.SmartCliOutputFiltering,
                JitModelPreload: flags.JitModelPreload,
                SyntheticConversationPriming: flags.SyntheticConversationPriming));

    private async Task<ControlPlaneSettingsResponse> PatchOptimizationAsync(JsonElement patch, CancellationToken cancellationToken)
    {
        RequireObject(patch, "optimization");
        var working = _optimizationSettingsService.GetFlags().Clone();

        if (TryProp(patch, "guidedGrammarDecoding", out var g)) working.GuidedGrammarDecoding = ReadBool(g, "guidedGrammarDecoding");
        if (TryProp(patch, "deterministicSymbolMap", out var d)) working.DeterministicSymbolMap = ReadBool(d, "deterministicSymbolMap");
        if (TryProp(patch, "smartCliOutputFiltering", out var s)) working.SmartCliOutputFiltering = ReadBool(s, "smartCliOutputFiltering");
        if (TryProp(patch, "jitModelPreload", out var j)) working.JitModelPreload = ReadBool(j, "jitModelPreload");
        if (TryProp(patch, "syntheticConversationPriming", out var c)) working.SyntheticConversationPriming = ReadBool(c, "syntheticConversationPriming");

        await _optimizationSettingsService.UpdateFlagsAsync(working, cancellationToken);
        return BuildOptimizationResponse(_optimizationSettingsService.GetFlags());
    }

    // ---- Sandbox Settings ----

    private async Task<ControlPlaneSettingsResponse> BuildGlobalSandboxResponseAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _sandboxUiService.GetGlobalSnapshotAsync(cancellationToken);
        return new ControlPlaneSettingsResponse(
            ControlPlaneSettingsSections.Sandbox,
            null,
            new ControlPlaneGlobalSandboxSettingsDto(
                IsKeyringAvailable: snapshot.IsKeyringAvailable,
                EnvVars: snapshot.EnvVars.Select(e => new ControlPlaneSandboxEnvVarDto(
                    Id: e.Id,
                    Name: e.Name,
                    IsSecret: e.IsSecret,
                    Value: e.IsSecret ? null : e.PlainValue,
                    IsSecretSet: e.IsSecretSet,
                    Description: e.Description,
                    ExposurePolicy: e.ExposurePolicy.ToString())).ToList(),
                ReferenceMounts: snapshot.ReferenceMounts.Select(m => new ControlPlaneSandboxRefMountDto(
                    Id: m.Id,
                    Uid: m.Uid,
                    Alias: m.Alias,
                    SourceKind: m.SourceKind.ToString(),
                    ContainerPath: m.VirtualMountPath,
                    Description: m.Description,
                    IsBound: m.TargetExists)).ToList()));
    }

    private async Task<ControlPlaneSettingsResponse> BuildWorkspaceSandboxResponseAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await _securityFacade.EnsureWorkspaceExistsAsync(workspaceId, cancellationToken);
        var snapshot = await _sandboxUiService.GetWorkspaceSnapshotAsync(workspaceId, cancellationToken);
        return new ControlPlaneSettingsResponse(
            ControlPlaneSettingsSections.Sandbox,
            workspaceId,
            new ControlPlaneWorkspaceSandboxSettingsDto(
                WorkspaceId: workspaceId,
                IsKeyringAvailable: snapshot.IsKeyringAvailable,
                GlobalEnvVars: snapshot.GlobalEnvBindings.Select(b => new ControlPlaneSandboxEnvVarDto(
                    Id: b.GlobalDefinition.Id,
                    Name: b.GlobalDefinition.Name,
                    IsSecret: b.GlobalDefinition.IsSecret,
                    Value: b.GlobalDefinition.IsSecret ? null : b.GlobalDefinition.PlainValue,
                    IsSecretSet: b.GlobalDefinition.IsSecretSet,
                    Description: b.GlobalDefinition.Description,
                    ExposurePolicy: b.GlobalDefinition.ExposurePolicy.ToString(),
                    IsEnabled: b.IsEnabledForWorkspace,
                    BindingStatus: b.Status.ToString())).ToList(),
                WorkspaceEnvVars: snapshot.LocalEnvVars.Select(e => new ControlPlaneSandboxEnvVarDto(
                    Id: e.Id,
                    Name: e.Name,
                    IsSecret: e.IsSecret,
                    Value: e.IsSecret ? null : e.PlainValue,
                    IsSecretSet: e.IsSecretSet,
                    Description: e.Description,
                    ExposurePolicy: null)).ToList(),
                ReferenceMounts: snapshot.ReferenceMounts.Select(m => new ControlPlaneSandboxRefMountDto(
                    Id: m.MountId,
                    Uid: m.MountUid,
                    Alias: m.Alias,
                    SourceKind: m.SourceKind.ToString(),
                    ContainerPath: m.VirtualMountPath,
                    Description: m.Description,
                    IsBound: m.TargetExists)).ToList()));
    }

    private async Task<ControlPlaneSettingsResponse> PatchGlobalSandboxAsync(JsonElement patch, CancellationToken cancellationToken)
    {
        RequireObject(patch, "sandbox");
        if (TryProp(patch, "envVars", out var envVarsEl))
        {
            if (envVarsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("'envVars' must be an array.");
            }

            var existing = (await _sandboxUiService.GetGlobalSnapshotAsync(cancellationToken)).EnvVars;
            foreach (var item in envVarsEl.EnumerateArray())
            {
                RequireObject(item, "envVars[]");
                var name = ReadRequiredString(item, "name");
                var hasIsSecret = TryProp(item, "isSecret", out var secEl);
                var isSecret = hasIsSecret && ReadBool(secEl, "isSecret");
                var value = TryProp(item, "value", out var valEl) && valEl.ValueKind != JsonValueKind.Null
                    ? ReadString(valEl, "value")
                    : null;
                var description = TryProp(item, "description", out var descEl) && descEl.ValueKind != JsonValueKind.Null
                    ? ReadString(descEl, "description")
                    : null;
                bool? explicitAllowIdeation = TryProp(item, "allowInReadOnlyIdeation", out var ideaEl)
                    ? ReadBool(ideaEl, "allowInReadOnlyIdeation")
                    : null;
                SandboxEnvExposurePolicy? explicitPolicy = null;
                if (TryProp(item, "exposurePolicy", out var polEl) && polEl.ValueKind != JsonValueKind.Null)
                {
                    var rawPol = ReadString(polEl, "exposurePolicy");
                    if (!Enum.TryParse<SandboxEnvExposurePolicy>(rawPol, ignoreCase: true, out var parsedPolicy) ||
                        !Enum.IsDefined(parsedPolicy))
                    {
                        throw new ArgumentException($"Invalid exposurePolicy '{rawPol}'.");
                    }
                    explicitPolicy = parsedPolicy;
                }

                var match = existing.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
                if (match is null)
                {
                    var defaultPolicy = isSecret ? SandboxEnvExposurePolicy.OptIn : SandboxEnvExposurePolicy.AllWorkspaces;
                    var created = await _sandboxUiService.CreateGlobalEnvVarAsync(
                        new CreateSandboxEnvVarRequest(
                            name,
                            isSecret,
                            value,
                            explicitPolicy ?? defaultPolicy,
                            explicitAllowIdeation ?? false,
                            description),
                        cancellationToken);
                    EnsureSandboxSuccess(created);
                }
                else
                {
                    var effectivePolicy = explicitPolicy ?? match.ExposurePolicy;
                    var effectiveAllowIdeation = explicitAllowIdeation ?? match.AllowInReadOnlyIdeation;
                    var effectiveDescription = description ?? match.Description;

                    if (match.IsSecret)
                    {
                        var updated = await _sandboxUiService.UpdateGlobalEnvVarAsync(
                            new UpdateSandboxEnvVarRequest(match.Id, name, null, effectivePolicy, effectiveAllowIdeation, effectiveDescription),
                            cancellationToken);
                        EnsureSandboxSuccess(updated);
                        if (value is not null)
                        {
                            var secretResult = value.Length == 0
                                ? await _sandboxUiService.ClearGlobalSecretAsync(match.Id, cancellationToken)
                                : await _sandboxUiService.SetGlobalSecretAsync(match.Id, value, cancellationToken);
                            EnsureSandboxSuccess(secretResult);
                        }
                    }
                    else
                    {
                        var updated = await _sandboxUiService.UpdateGlobalEnvVarAsync(
                            new UpdateSandboxEnvVarRequest(match.Id, name, value ?? match.PlainValue, effectivePolicy, effectiveAllowIdeation, effectiveDescription),
                            cancellationToken);
                        EnsureSandboxSuccess(updated);
                    }
                }
            }
        }

        return await BuildGlobalSandboxResponseAsync(cancellationToken);
    }

    private async Task<ControlPlaneSettingsResponse> PatchWorkspaceSandboxAsync(int workspaceId, JsonElement patch, CancellationToken cancellationToken)
    {
        await _securityFacade.EnsureWorkspaceExistsAsync(workspaceId, cancellationToken);
        RequireObject(patch, "sandbox");

        var hasEnvVars = TryProp(patch, "workspaceEnvVars", out var envVarsEl) ||
                         TryProp(patch, "envVars", out envVarsEl);
        if (hasEnvVars)
        {
            if (envVarsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("'envVars'/'workspaceEnvVars' must be an array.");
            }

            var snapshot = await _sandboxUiService.GetWorkspaceSnapshotAsync(workspaceId, cancellationToken);
            foreach (var item in envVarsEl.EnumerateArray())
            {
                RequireObject(item, "envVars[]");
                var name = ReadRequiredString(item, "name");
                var isSecret = TryProp(item, "isSecret", out var secEl) && ReadBool(secEl, "isSecret");
                var value = TryProp(item, "value", out var valEl) && valEl.ValueKind != JsonValueKind.Null
                    ? ReadString(valEl, "value")
                    : null;
                var description = TryProp(item, "description", out var descEl) && descEl.ValueKind != JsonValueKind.Null
                    ? ReadString(descEl, "description")
                    : null;
                bool? explicitAllowIdeation = TryProp(item, "allowInReadOnlyIdeation", out var ideaEl)
                    ? ReadBool(ideaEl, "allowInReadOnlyIdeation")
                    : null;

                var match = snapshot.LocalEnvVars.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
                if (match is null)
                {
                    var created = await _sandboxUiService.CreateWorkspaceEnvVarAsync(
                        workspaceId,
                        new CreateSandboxEnvVarRequest(
                            name,
                            isSecret,
                            value,
                            SandboxEnvExposurePolicy.OptIn,
                            explicitAllowIdeation ?? false,
                            description),
                        cancellationToken);
                    EnsureSandboxSuccess(created);
                }
                else
                {
                    var effectiveAllowIdeation = explicitAllowIdeation ?? match.AllowInReadOnlyIdeation;
                    var effectiveDescription = description ?? match.Description;

                    if (match.IsSecret)
                    {
                        var updated = await _sandboxUiService.UpdateWorkspaceEnvVarAsync(
                            workspaceId,
                            new UpdateSandboxEnvVarRequest(match.Id, name, null, SandboxEnvExposurePolicy.OptIn, effectiveAllowIdeation, effectiveDescription),
                            cancellationToken);
                        EnsureSandboxSuccess(updated);
                        if (value is not null)
                        {
                            var secretResult = value.Length == 0
                                ? await _sandboxUiService.ClearWorkspaceSecretAsync(workspaceId, match.Id, cancellationToken)
                                : await _sandboxUiService.SetWorkspaceSecretAsync(workspaceId, match.Id, value, cancellationToken);
                            EnsureSandboxSuccess(secretResult);
                        }
                    }
                    else
                    {
                        var updated = await _sandboxUiService.UpdateWorkspaceEnvVarAsync(
                            workspaceId,
                            new UpdateSandboxEnvVarRequest(match.Id, name, value ?? match.PlainValue, SandboxEnvExposurePolicy.OptIn, effectiveAllowIdeation, effectiveDescription),
                            cancellationToken);
                        EnsureSandboxSuccess(updated);
                    }
                }
            }
        }

        return await BuildWorkspaceSandboxResponseAsync(workspaceId, cancellationToken);
    }

    private static void EnsureSandboxSuccess(SandboxCustomizationActionResult result)
    {
        if (!result.Succeeded)
        {
            throw new ArgumentException(result.ErrorMessage ?? "Sandbox customization update failed.");
        }
    }

    private static ControlPlaneAgentProfileDto ToProfileDto(AgentProfile p) => new(
        Id: p.Id,
        WorkspaceId: p.WorkspaceId,
        Name: p.Name,
        HarnessId: p.HarnessId,
        ModelName: p.ModelName,
        ThinkingEffort: p.ThinkingEffort.ToString(),
        Temperature: p.Temperature,
        Mode: p.Mode.ToString(),
        SecurityTier: p.SecurityTier.ToString(),
        SystemPrompt: p.SystemPrompt,
        MaxTurns: p.MaxTurns,
        AllowNoTests: p.AllowNoTests,
        ContextWindowTokens: p.ContextWindowTokens,
        RoutingTarget: p.RoutingTarget.ToString(),
        PermittedTools: p.PermittedTools,
        StageDirectives: p.StageDirectives,
        DifficultyOverrides: p.DifficultyOverrides is { Count: > 0 }
            ? p.DifficultyOverrides.ToDictionary(
                kvp => kvp.Key.ToString(),
                kvp => new ControlPlaneDifficultyOverrideDto(
                    HarnessId: kvp.Value.HarnessId,
                    ModelName: kvp.Value.ModelName,
                    ThinkingEffort: kvp.Value.ThinkingEffort.ToString(),
                    RoutingTarget: kvp.Value.RoutingTarget.ToString(),
                    ContextWindowTokens: kvp.Value.ContextWindowTokens,
                    HarnessConfigurationJson: kvp.Value.HarnessConfigurationJson))
            : null);

    private static List<AgentProfile> DeserializeProfiles(JsonElement arrayEl)
    {
        var result = new List<AgentProfile>();
        foreach (var item in arrayEl.EnumerateArray())
        {
            var dto = JsonSerializer.Deserialize<ControlPlaneAgentProfileDto>(item.GetRawText(), JsonOptions)
                ?? throw new ArgumentException("Invalid agent profile entry.");

            if (!Enum.TryParse<ThinkingEffort>(dto.ThinkingEffort, ignoreCase: true, out var effort) || !Enum.IsDefined(effort))
            {
                throw new ArgumentException($"Invalid thinkingEffort '{dto.ThinkingEffort}' on profile '{dto.Id}'.");
            }
            if (!Enum.TryParse<AgentMode>(dto.Mode, ignoreCase: true, out var mode) || !Enum.IsDefined(mode))
            {
                throw new ArgumentException($"Invalid mode '{dto.Mode}' on profile '{dto.Id}'.");
            }
            if (!Enum.TryParse<SandboxSecurityTier>(dto.SecurityTier, ignoreCase: true, out var tier) || !Enum.IsDefined(tier))
            {
                throw new ArgumentException($"Invalid securityTier '{dto.SecurityTier}' on profile '{dto.Id}'.");
            }
            if (!Enum.TryParse<OllamaRoutingTarget>(dto.RoutingTarget, ignoreCase: true, out var routing) || !Enum.IsDefined(routing))
            {
                throw new ArgumentException($"Invalid routingTarget '{dto.RoutingTarget}' on profile '{dto.Id}'.");
            }

            Dictionary<TaskDifficulty, DifficultyStageOverride>? difficultyOverrides = null;
            if (dto.DifficultyOverrides is { Count: > 0 })
            {
                difficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>(dto.DifficultyOverrides.Count);
                foreach (var (rawDiff, ov) in dto.DifficultyOverrides)
                {
                    if (!Enum.TryParse<TaskDifficulty>(rawDiff, ignoreCase: true, out var parsedDiff) || !Enum.IsDefined(parsedDiff))
                    {
                        throw new ArgumentException($"Invalid difficultyOverrides key '{rawDiff}' on profile '{dto.Id}'.");
                    }
                    if (ov is null)
                    {
                        throw new ArgumentException($"difficultyOverrides entry '{rawDiff}' on profile '{dto.Id}' cannot be null.");
                    }
                    if (!Enum.TryParse<ThinkingEffort>(ov.ThinkingEffort, ignoreCase: true, out var ovEffort) || !Enum.IsDefined(ovEffort))
                    {
                        throw new ArgumentException($"Invalid thinkingEffort '{ov.ThinkingEffort}' in difficultyOverrides['{rawDiff}'] on profile '{dto.Id}'.");
                    }
                    if (!Enum.TryParse<OllamaRoutingTarget>(ov.RoutingTarget, ignoreCase: true, out var ovRouting) || !Enum.IsDefined(ovRouting))
                    {
                        throw new ArgumentException($"Invalid routingTarget '{ov.RoutingTarget}' in difficultyOverrides['{rawDiff}'] on profile '{dto.Id}'.");
                    }

                    difficultyOverrides[parsedDiff] = new DifficultyStageOverride
                    {
                        HarnessId = string.IsNullOrWhiteSpace(ov.HarnessId) ? dto.HarnessId : ov.HarnessId.Trim(),
                        ModelName = ov.ModelName?.Trim() ?? string.Empty,
                        ThinkingEffort = ovEffort,
                        RoutingTarget = ovRouting,
                        ContextWindowTokens = ov.ContextWindowTokens,
                        HarnessConfigurationJson = ov.HarnessConfigurationJson
                    };
                }
            }

            result.Add(new AgentProfile
            {
                Id = dto.Id,
                Name = dto.Name,
                HarnessId = dto.HarnessId,
                ModelName = dto.ModelName,
                ThinkingEffort = effort,
                Temperature = dto.Temperature,
                Mode = mode,
                SecurityTier = tier,
                SystemPrompt = dto.SystemPrompt,
                MaxTurns = dto.MaxTurns,
                AllowNoTests = dto.AllowNoTests,
                ContextWindowTokens = dto.ContextWindowTokens,
                RoutingTarget = routing,
                PermittedTools = dto.PermittedTools,
                StageDirectives = dto.StageDirectives,
                DifficultyOverrides = difficultyOverrides
            });
        }

        return result;
    }

    private static string NormalizeSection(string section) =>
        (section ?? string.Empty).Trim().ToLowerInvariant();

    private static bool TryProp(JsonElement obj, string name, out JsonElement value) =>
        ControlPlaneSecuritySettingsFacade.TryGetPropertyIgnoreCase(obj, name, out value);

    private static void RequireObject(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"'{name}' payload must be a JSON object.");
        }
    }

    private static string? ReadString(JsonElement el, string path) =>
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : throw new ArgumentException($"'{path}' must be a string.");

    private static string ReadRequiredString(JsonElement obj, string name)
    {
        if (!TryProp(obj, name, out var el))
        {
            throw new ArgumentException($"'{name}' is required.");
        }

        var value = ReadString(el, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"'{name}' cannot be empty.");
        }

        return value.Trim();
    }

    private static bool ReadBool(JsonElement el, string path) =>
        el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException($"'{path}' must be a boolean.")
        };

    private static int ReadInt(JsonElement el, string path) =>
        el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
            ? v
            : throw new ArgumentException($"'{path}' must be an integer.");

    private static double ReadDouble(JsonElement el, string path) =>
        el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v)
            ? v
            : throw new ArgumentException($"'{path}' must be a number.");

    private static ThinkingEffort ParseThinkingEffort(string? raw, string path) =>
        Enum.TryParse<ThinkingEffort>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new ArgumentException($"Invalid {path} value '{raw}'.");

    private static void ValidateHttpUrl(string? raw, string path)
    {
        if (string.IsNullOrWhiteSpace(raw) ||
            !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"'{path}' must be a valid absolute http:// or https:// URL.");
        }
    }
}
