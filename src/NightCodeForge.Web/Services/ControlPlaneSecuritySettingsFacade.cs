using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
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
    private readonly IContainerEgressSettingsService _egressSettingsService;
    private readonly IEnvoyConfigGenerator _envoyConfigGenerator;
    private readonly IMarkdownFetchSafetyService _markdownFetchSafetyService;

    public ControlPlaneSecuritySettingsFacade(
        ISecuritySettingsService securitySettingsService,
        IOptionsMonitor<SecurityOptions> securityOptions,
        ISecurityOptionsConfigurationWriter securityOptionsWriter,
        IWorkspaceRepository workspaceRepository,
        IContainerEgressSettingsService egressSettingsService,
        IEnvoyConfigGenerator envoyConfigGenerator,
        IMarkdownFetchSafetyService markdownFetchSafetyService)
    {
        _securitySettingsService = securitySettingsService ?? throw new ArgumentNullException(nameof(securitySettingsService));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
        _securityOptionsWriter = securityOptionsWriter ?? throw new ArgumentNullException(nameof(securityOptionsWriter));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _egressSettingsService = egressSettingsService ?? throw new ArgumentNullException(nameof(egressSettingsService));
        _envoyConfigGenerator = envoyConfigGenerator ?? throw new ArgumentNullException(nameof(envoyConfigGenerator));
        _markdownFetchSafetyService = markdownFetchSafetyService ?? throw new ArgumentNullException(nameof(markdownFetchSafetyService));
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

    public async Task<ControlPlaneSettingsResponse> GetGlobalEgressAsync(CancellationToken cancellationToken)
    {
        var config = await _egressSettingsService.GetConfigAsync(cancellationToken).ConfigureAwait(false);
        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.Egress,
            WorkspaceId: null,
            Settings: new ControlPlaneEgressSettingsDto(
                Enabled: config.Enabled,
                Profile: config.Profile.ToString(),
                RedirectionMode: config.RedirectionMode.ToString(),
                AllowedDomains: [.. config.AllowedDomains],
                EnterpriseIntranetDomains: [.. config.EnterpriseIntranetDomains],
                EnvoyImage: config.EnvoyImage,
                IptablesInitImage: config.IptablesInitImage,
                IsFilteringActive: config.IsFilteringActive));
    }

    public async Task<ControlPlaneSettingsResponse> PatchGlobalEgressAsync(JsonElement patch, CancellationToken cancellationToken)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Egress settings patch must be a JSON object.");
        }

        var working = (await _egressSettingsService.GetConfigAsync(cancellationToken).ConfigureAwait(false)).Clone();

        if (TryGetPropertyIgnoreCase(patch, "enabled", out var enabledEl))
        {
            working.Enabled = ReadBool(enabledEl, "enabled");
        }

        if (TryGetPropertyIgnoreCase(patch, "profile", out var profileEl))
        {
            var rawProfile = ReadRequiredString(profileEl, "profile");
            if (!Enum.TryParse<EgressProfile>(rawProfile, ignoreCase: true, out var parsedProfile) ||
                !Enum.IsDefined(parsedProfile))
            {
                throw new ArgumentException($"Invalid egress profile '{rawProfile}'.");
            }

            working.Profile = parsedProfile;
        }

        if (TryGetPropertyIgnoreCase(patch, "redirectionMode", out var modeEl))
        {
            var rawMode = ReadRequiredString(modeEl, "redirectionMode");
            if (!Enum.TryParse<EgressRedirectionMode>(rawMode, ignoreCase: true, out var parsedMode) ||
                !Enum.IsDefined(parsedMode))
            {
                throw new ArgumentException($"Invalid egress redirectionMode '{rawMode}'.");
            }

            working.RedirectionMode = parsedMode;
        }

        if (TryGetPropertyIgnoreCase(patch, "allowedDomains", out var allowedEl))
        {
            working.AllowedDomains = ReadStringArray(allowedEl, "allowedDomains");
        }

        if (TryGetPropertyIgnoreCase(patch, "enterpriseIntranetDomains", out var intranetEl))
        {
            working.EnterpriseIntranetDomains = ReadStringArray(intranetEl, "enterpriseIntranetDomains");
        }

        if (TryGetPropertyIgnoreCase(patch, "envoyImage", out var imageEl))
        {
            working.EnvoyImage = ReadRequiredString(imageEl, "envoyImage");
        }

        if (TryGetPropertyIgnoreCase(patch, "iptablesInitImage", out var initImageEl))
        {
            working.IptablesInitImage = initImageEl.ValueKind == JsonValueKind.Null
                ? null
                : ReadString(initImageEl, "iptablesInitImage")?.Trim();
        }

        _envoyConfigGenerator.ValidateOptions(working);
        await _egressSettingsService.SaveConfigAsync(working, cancellationToken).ConfigureAwait(false);
        return await GetGlobalEgressAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ControlPlaneSettingsResponse> GetGlobalMarkdownFetchSafetyAsync(CancellationToken cancellationToken)
    {
        var config = await _markdownFetchSafetyService.GetConfigAsync(cancellationToken).ConfigureAwait(false);
        return new ControlPlaneSettingsResponse(
            Section: ControlPlaneSettingsSections.MarkdownFetchSafety,
            WorkspaceId: null,
            Settings: new ControlPlaneMarkdownFetchSafetySettingsDto(
                EnforceWhitelist: config.EnforceWhitelist,
                AllowedUrlPatterns: [.. config.AllowedUrlPatterns],
                BlockedCidrRanges: [.. config.BlockedCidrRanges],
                AllowPrivateIpAccess: config.AllowPrivateIpAccess,
                SanitizeMarkdown: config.SanitizeMarkdown,
                MaxContentLengthBytes: config.MaxContentLengthBytes,
                HardcodedMetadataDeny: OverwatchConstants.HardcodedMetadataDenyEndpoints));
    }

    public async Task<ControlPlaneSettingsResponse> PatchGlobalMarkdownFetchSafetyAsync(JsonElement patch, CancellationToken cancellationToken)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("mdfetch-safety settings patch must be a JSON object.");
        }

        if (TryGetPropertyIgnoreCase(patch, "disableMetadataDeny", out var disableMetaEl) &&
            ReadBool(disableMetaEl, "disableMetadataDeny"))
        {
            throw new MetadataDenyImmutableException(
                $"Hardcoded cloud metadata deny ({string.Join(", ", OverwatchConstants.HardcodedMetadataDenyEndpoints)}) is immutable and cannot be disabled.");
        }

        if (TryGetPropertyIgnoreCase(patch, "allowMetadataAccess", out var allowMetaEl) &&
            ReadBool(allowMetaEl, "allowMetadataAccess"))
        {
            throw new MetadataDenyImmutableException(
                $"Hardcoded cloud metadata deny ({string.Join(", ", OverwatchConstants.HardcodedMetadataDenyEndpoints)}) is immutable and cannot be bypassed.");
        }

        if (TryGetPropertyIgnoreCase(patch, "hardcodedMetadataDeny", out var metaDenyEl))
        {
            var requestedDeny = ReadStringArray(metaDenyEl, "hardcodedMetadataDeny");
            var expectedSet = new HashSet<string>(OverwatchConstants.HardcodedMetadataDenyEndpoints, StringComparer.OrdinalIgnoreCase);
            var requestedSet = new HashSet<string>(requestedDeny, StringComparer.OrdinalIgnoreCase);
            if (!expectedSet.SetEquals(requestedSet) || requestedDeny.Count != expectedSet.Count)
            {
                throw new MetadataDenyImmutableException(
                    $"hardcodedMetadataDeny is read-only and immutable. Expected exactly: {string.Join(", ", OverwatchConstants.HardcodedMetadataDenyEndpoints)}.");
            }
        }

        var current = await _markdownFetchSafetyService.GetConfigAsync(cancellationToken).ConfigureAwait(false);
        var enforceWhitelist = current.EnforceWhitelist;
        var allowedPatterns = current.AllowedUrlPatterns.ToList();
        var blockedCidrs = current.BlockedCidrRanges.ToList();
        var allowPrivate = current.AllowPrivateIpAccess;
        var sanitize = current.SanitizeMarkdown;
        var maxBytes = current.MaxContentLengthBytes;

        if (TryGetPropertyIgnoreCase(patch, "enforceWhitelist", out var enfEl))
        {
            enforceWhitelist = ReadBool(enfEl, "enforceWhitelist");
        }

        if (TryGetPropertyIgnoreCase(patch, "allowedUrlPatterns", out var patEl))
        {
            allowedPatterns = ReadStringArray(patEl, "allowedUrlPatterns");
        }

        if (TryGetPropertyIgnoreCase(patch, "blockedCidrRanges", out var cidrEl))
        {
            blockedCidrs = ReadStringArray(cidrEl, "blockedCidrRanges");
            if (!blockedCidrs.Any(c => string.Equals(c.Trim(), MarkdownFetchSafetyConstants.CloudMetadataCidr, StringComparison.OrdinalIgnoreCase)))
            {
                throw new MetadataDenyImmutableException(
                    $"blockedCidrRanges must always include '{MarkdownFetchSafetyConstants.CloudMetadataCidr}' (cloud metadata deny is immutable).");
            }
        }

        if (TryGetPropertyIgnoreCase(patch, "allowPrivateIpAccess", out var privEl))
        {
            allowPrivate = ReadBool(privEl, "allowPrivateIpAccess");
        }

        if (TryGetPropertyIgnoreCase(patch, "sanitizeMarkdown", out var sanEl))
        {
            sanitize = ReadBool(sanEl, "sanitizeMarkdown");
        }

        if (TryGetPropertyIgnoreCase(patch, "maxContentLengthBytes", out var maxEl))
        {
            if (maxEl.ValueKind != JsonValueKind.Number || !maxEl.TryGetInt64(out var parsedMax) || parsedMax <= 0)
            {
                throw new ArgumentException("'maxContentLengthBytes' must be a positive integer.");
            }

            maxBytes = parsedMax;
        }

        var updated = new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = enforceWhitelist,
            AllowedUrlPatterns = allowedPatterns,
            BlockedCidrRanges = blockedCidrs,
            AllowPrivateIpAccess = allowPrivate,
            SanitizeMarkdown = sanitize,
            MaxContentLengthBytes = maxBytes
        };

        _markdownFetchSafetyService.ValidateConfig(updated);
        await _markdownFetchSafetyService.SaveConfigAsync(updated, cancellationToken).ConfigureAwait(false);
        return await GetGlobalMarkdownFetchSafetyAsync(cancellationToken).ConfigureAwait(false);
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

    private static string? ReadString(JsonElement el, string path) =>
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : throw new ArgumentException($"'{path}' must be a string.");

    private static string ReadRequiredString(JsonElement el, string path)
    {
        var value = ReadString(el, path);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"'{path}' cannot be empty.");
        }

        return value.Trim();
    }

    private static List<string> ReadStringArray(JsonElement el, string path)
    {
        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"'{path}' must be a JSON array of strings.");
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            var value = ReadString(item, $"{path}[]");
            if (!string.IsNullOrWhiteSpace(value))
            {
                list.Add(value.Trim());
            }
        }

        return list;
    }
}
