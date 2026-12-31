using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Cohesive collaborator grouping global and workspace security settings read/write operations
/// (both SQLite <see cref="SecuritySettings"/> and <c>config/config.json</c> <see cref="SecurityOptions"/>)
/// so <see cref="ControlPlaneSettingsService"/> stays comfortably below the constructor ceiling.
/// </summary>
public sealed class ControlPlaneSecuritySettingsFacade
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private readonly ISecuritySettingsService _securitySettingsService;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;
    private readonly ISecurityOptionsConfigurationWriter _securityOptionsWriter;
    private readonly IWorkspaceRepository _workspaceRepository;

    public ControlPlaneSecuritySettingsFacade(
        ISecuritySettingsService securitySettingsService,
        IOptionsMonitor<SecurityOptions> securityOptions,
        ISecurityOptionsConfigurationWriter securityOptionsWriter,
        IWorkspaceRepository workspaceRepository)
    {
        _securitySettingsService = securitySettingsService ?? throw new ArgumentNullException(nameof(securitySettingsService));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _securityOptionsWriter = securityOptionsWriter ?? throw new ArgumentNullException(nameof(securityOptionsWriter));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
    }

    public async Task EnsureWorkspaceExistsAsync(int workspaceId, CancellationToken cancellationToken)
    {
        _ = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);
    }

    public ControlPlaneSettingsResponse GetGlobalSecurity()
    {
        var settings = _securitySettingsService.GetSettings(workspaceId: null);
        var opts = _securityOptions.CurrentValue;
        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.Security,
            WorkspaceId: null,
            Settings: new ControlPlaneGlobalSecuritySettingsDto(
                Sast: settings.Sast,
                Guardrail: settings.Guardrail,
                Options: new ControlPlaneSecurityOptionsDto(
                    AirGappedMode: opts.AirGappedMode,
                    EnableContentSecurityPolicy: opts.EnableContentSecurityPolicy,
                    AllowUnauthenticatedLoopback: opts.AllowUnauthenticatedLoopback)));
    }

    public async Task<ControlPlaneSettingsResponse> GetWorkspaceSecurityAsync(int workspaceId, CancellationToken cancellationToken)
    {
        await EnsureWorkspaceExistsAsync(workspaceId, cancellationToken);
        var settings = _securitySettingsService.GetSettings(workspaceId);
        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.Security,
            WorkspaceId: workspaceId,
            Settings: new ControlPlaneWorkspaceSecuritySettingsDto(
                HasOverride: _securitySettingsService.HasWorkspaceOverride(workspaceId),
                Sast: settings.Sast,
                Guardrail: settings.Guardrail));
    }

    public async Task<ControlPlaneSettingsResponse> PatchGlobalSecurityAsync(
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Security settings patch must be a JSON object.");
        }

        var working = _securitySettingsService.GetSettings(workspaceId: null).Clone();
        var hasSecuritySettingsMutation = ApplySecuritySettingsPatch(working, patch);
        if (hasSecuritySettingsMutation)
        {
            SecuritySettingsValidator.ValidateOrThrow(working);
        }

        bool? airGapped = null;
        bool? enableCsp = null;
        bool? allowUnauthLoopback = null;
        var hasOptionsMutation = false;

        if (TryGetPropertyIgnoreCase(patch, "options", out var optionsEl))
        {
            if (optionsEl.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("'options' must be a JSON object.");
            }

            if (TryGetPropertyIgnoreCase(optionsEl, "airGappedMode", out var agEl))
            {
                airGapped = ReadBool(agEl, "options.airGappedMode");
                hasOptionsMutation = true;
            }
            if (TryGetPropertyIgnoreCase(optionsEl, "enableContentSecurityPolicy", out var cspEl))
            {
                enableCsp = ReadBool(cspEl, "options.enableContentSecurityPolicy");
                hasOptionsMutation = true;
            }
            if (TryGetPropertyIgnoreCase(optionsEl, "allowUnauthenticatedLoopback", out var lbEl))
            {
                allowUnauthLoopback = ReadBool(lbEl, "options.allowUnauthenticatedLoopback");
                hasOptionsMutation = true;
            }
        }

        if (hasSecuritySettingsMutation)
        {
            await _securitySettingsService.UpdateSettingsAsync(working, workspaceId: null, cancellationToken);
        }

        if (hasOptionsMutation)
        {
            await _securityOptionsWriter.SaveSecurityOptionsAsync(opts =>
            {
                if (airGapped.HasValue) opts.AirGappedMode = airGapped.Value;
                if (enableCsp.HasValue) opts.EnableContentSecurityPolicy = enableCsp.Value;
                if (allowUnauthLoopback.HasValue) opts.AllowUnauthenticatedLoopback = allowUnauthLoopback.Value;
            }, cancellationToken);
        }

        var currentOpts = _securityOptions.CurrentValue;
        var effectiveOpts = new ControlPlaneSecurityOptionsDto(
            AirGappedMode: airGapped ?? currentOpts.AirGappedMode,
            EnableContentSecurityPolicy: enableCsp ?? currentOpts.EnableContentSecurityPolicy,
            AllowUnauthenticatedLoopback: allowUnauthLoopback ?? currentOpts.AllowUnauthenticatedLoopback);

        var updatedSettings = _securitySettingsService.GetSettings(workspaceId: null);
        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.Security,
            WorkspaceId: null,
            Settings: new ControlPlaneGlobalSecuritySettingsDto(
                Sast: updatedSettings.Sast,
                Guardrail: updatedSettings.Guardrail,
                Options: effectiveOpts),
            RestartRequired: hasOptionsMutation ? true : null,
            Message: hasOptionsMutation
                ? "Security options persisted to config/config.json; restart the host to apply SecurityOptions changes."
                : null);
    }

    public async Task<ControlPlaneSettingsResponse> PatchWorkspaceSecurityAsync(
        int workspaceId,
        JsonElement patch,
        CancellationToken cancellationToken)
    {
        await EnsureWorkspaceExistsAsync(workspaceId, cancellationToken);
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Security settings patch must be a JSON object.");
        }

        if (TryGetPropertyIgnoreCase(patch, "resetToInherit", out var resetEl) &&
            resetEl.ValueKind == JsonValueKind.True)
        {
            await _securitySettingsService.ResetToDefaultsAsync(workspaceId, cancellationToken);
            return await GetWorkspaceSecurityAsync(workspaceId, cancellationToken);
        }

        var working = _securitySettingsService.GetSettings(workspaceId).Clone();
        ApplySecuritySettingsPatch(working, patch);
        SecuritySettingsValidator.ValidateOrThrow(working);

        await _securitySettingsService.UpdateSettingsAsync(working, workspaceId, cancellationToken);
        return await GetWorkspaceSecurityAsync(workspaceId, cancellationToken);
    }

    private static bool ApplySecuritySettingsPatch(SecuritySettings working, JsonElement patch)
    {
        var mutated = false;
        if (TryGetPropertyIgnoreCase(patch, "sast", out var sastEl))
        {
            if (sastEl.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("'sast' must be a JSON object.");
            }

            working.Sast = MergeObject<SecuritySastOptions>(working.Sast ?? new SecuritySastOptions(), sastEl, "sast");
            mutated = true;
        }

        if (TryGetPropertyIgnoreCase(patch, "guardrail", out var guardrailEl))
        {
            if (guardrailEl.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("'guardrail' must be a JSON object.");
            }

            working.Guardrail = MergeObject<SecurityGuardrailOptions>(working.Guardrail ?? new SecurityGuardrailOptions(), guardrailEl, "guardrail");
            mutated = true;
        }

        return mutated;
    }

    private static T MergeObject<T>(T baseline, JsonElement patchElement, string sectionName)
    {
        var baseNode = JsonSerializer.SerializeToNode(baseline, JsonOptions) as JsonObject
            ?? new JsonObject();
        var patchNode = JsonNode.Parse(patchElement.GetRawText()) as JsonObject
            ?? throw new ArgumentException($"Invalid '{sectionName}' configuration object.");

        foreach (var (key, value) in patchNode)
        {
            var existingKey = baseNode
                .Select(kvp => kvp.Key)
                .FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            baseNode[existingKey ?? key] = value?.DeepClone();
        }

        return baseNode.Deserialize<T>(JsonOptions)
            ?? throw new ArgumentException($"Invalid '{sectionName}' configuration object.");
    }

    internal static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool ReadBool(JsonElement el, string path) =>
        el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException($"'{path}' must be a boolean.")
        };
}
