using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Infrastructure.Data;

/// <summary>
/// Singleton service managing unified security settings (SAST &amp; Guardrails) globally and per workspace,
/// with thread-safe in-memory caching and persistence to <see cref="AppDbContext.SystemSettings"/>.
/// </summary>
public class SecuritySettingsService : ISecuritySettingsService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SecuritySettingsService> _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private SecuritySettings _globalSettings = new();
    private readonly Dictionary<int, SecuritySettings> _workspaceOverrides = new();

    public event Action<int?, SecuritySettings>? OnSettingsChanged;

    public SecuritySettingsService(
        IServiceScopeFactory scopeFactory,
        ILogger<SecuritySettingsService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public SecuritySettings GetSettings(int? workspaceId = null)
    {
        lock (_lock)
        {
            if (workspaceId.HasValue && _workspaceOverrides.TryGetValue(workspaceId.Value, out var wsSettings))
            {
                return wsSettings.Clone();
            }

            return _globalSettings.Clone();
        }
    }

    public bool HasWorkspaceOverride(int workspaceId)
    {
        lock (_lock)
        {
            return _workspaceOverrides.ContainsKey(workspaceId);
        }
    }

    public SecuritySastOptions ResolveEffectiveSastOptions(
        int? workspaceId,
        WorkspaceProjectConfig? repoConfig = null,
        DeterministicStageConfig? stageConfig = null,
        PipelineDataBag? dataBag = null,
        string? constructorCommandOverride = null)
    {
        SecuritySastOptions globalCopy;
        SecuritySastOptions? workspaceCopy = null;

        lock (_lock)
        {
            globalCopy = _globalSettings.Sast.Clone();
            if (workspaceId.HasValue && _workspaceOverrides.TryGetValue(workspaceId.Value, out var wsOverride))
            {
                workspaceCopy = wsOverride.Sast.Clone();
            }
        }

        return SecuritySastOptionsResolver.Resolve(
            globalCopy,
            workspaceCopy,
            repoConfig,
            stageConfig,
            dataBag,
            constructorCommandOverride);
    }

    public async Task<SecuritySettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var rows = await dbContext.SystemSettings
                .AsNoTracking()
                .Where(s => s.Key == SecurityConstants.GlobalSecuritySettingsKey ||
                            s.Key.StartsWith(SecurityConstants.WorkspaceSecuritySettingsKeyPrefix))
                .ToListAsync(cancellationToken);

            SecuritySettings? loadedGlobal = null;
            var loadedWorkspaceOverrides = new Dictionary<int, SecuritySettings>();

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Value))
                {
                    continue;
                }

                if (string.Equals(row.Key, SecurityConstants.GlobalSecuritySettingsKey, StringComparison.Ordinal))
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<SecuritySettings>(row.Value, (JsonSerializerOptions?)null);
                        if (parsed != null)
                        {
                            loadedGlobal = parsed.Clone();
                        }
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogWarning(ex, "Ignoring corrupted global security settings JSON for key '{Key}'.", row.Key);
                    }
                }
                else if (row.Key.StartsWith(SecurityConstants.WorkspaceSecuritySettingsKeyPrefix, StringComparison.Ordinal))
                {
                    var idPart = row.Key[SecurityConstants.WorkspaceSecuritySettingsKeyPrefix.Length..];
                    if (int.TryParse(idPart, out var wsId) && wsId > 0)
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<SecuritySettings>(row.Value, (JsonSerializerOptions?)null);
                            if (parsed != null)
                            {
                                loadedWorkspaceOverrides[wsId] = parsed.Clone();
                            }
                        }
                        catch (JsonException ex)
                        {
                            _logger.LogWarning(ex, "Ignoring corrupted workspace security settings JSON for key '{Key}'.", row.Key);
                        }
                    }
                }
            }

            lock (_lock)
            {
                _globalSettings = loadedGlobal ?? new SecuritySettings();

                _workspaceOverrides.Clear();
                foreach (var kvp in loadedWorkspaceOverrides)
                {
                    _workspaceOverrides[kvp.Key] = kvp.Value;
                }
            }

            _logger.LogInformation(
                "Loaded security settings from database (hasGlobal={HasGlobal}, workspaceOverrides={OverrideCount}).",
                loadedGlobal != null,
                loadedWorkspaceOverrides.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load security settings from database; retaining current in-memory configuration.");
        }

        return GetSettings();
    }

    public async Task UpdateSettingsAsync(
        SecuritySettings settings,
        int? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        SecuritySettings updated;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            updated = await UpdateSettingsCoreAsync(settings, workspaceId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        RaiseSettingsChanged(workspaceId, updated);
    }

    public async Task AddSastIgnoredRuleAsync(
        string ruleId,
        int? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        await AddAllowlistEntryAsync(
            ruleId.Trim(),
            settings => settings.Sast.IgnoreRules,
            workspaceId,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task AddWellKnownDomainAsync(
        string domain,
        int? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        await AddAllowlistEntryAsync(
            domain.Trim().ToLowerInvariant(),
            settings => settings.Guardrail.WellKnownSafeDomains,
            workspaceId,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task AddWellKnownPackageAsync(
        string packagePattern,
        int? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePattern);
        await AddAllowlistEntryAsync(
            packagePattern.Trim(),
            settings => settings.Guardrail.WellKnownSafePackages,
            workspaceId,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task AddAllowlistEntryAsync(
        string normalizedValue,
        Func<SecuritySettings, List<string>> targetSelector,
        int? workspaceId,
        CancellationToken cancellationToken)
    {
        ResolveStorageKey(workspaceId);

        SecuritySettings? updated = null;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = GetSettings(workspaceId);
            var list = targetSelector(settings);
            if (!list.Contains(normalizedValue, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(normalizedValue);
                updated = await UpdateSettingsCoreAsync(settings, workspaceId, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }

        if (updated != null)
        {
            RaiseSettingsChanged(workspaceId, updated);
        }
    }

    public async Task ResetToDefaultsAsync(
        int? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        SecuritySettings? changedSettings = null;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (workspaceId.HasValue)
            {
                var key = ResolveStorageKey(workspaceId);
                using var scope = _scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var existing = await dbContext.SystemSettings
                    .FirstOrDefaultAsync(s => s.Key == key, cancellationToken).ConfigureAwait(false);

                if (existing != null)
                {
                    dbContext.SystemSettings.Remove(existing);
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    _workspaceOverrides.Remove(workspaceId.Value);
                    changedSettings = _globalSettings.Clone();
                }

                _logger.LogInformation("Reset workspace #{WorkspaceId} security settings to inherit global defaults.", workspaceId.Value);
            }
            else
            {
                changedSettings = await UpdateSettingsCoreAsync(new SecuritySettings(), workspaceId: null, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }

        if (changedSettings != null)
        {
            RaiseSettingsChanged(workspaceId, changedSettings);
        }
    }

    private async Task<SecuritySettings> UpdateSettingsCoreAsync(
        SecuritySettings settings,
        int? workspaceId,
        CancellationToken cancellationToken)
    {
        var cloned = settings.Clone();
        ValidateSettingsOrThrow(cloned);

        var key = ResolveStorageKey(workspaceId);
        var json = JsonSerializer.Serialize(cloned, (JsonSerializerOptions?)null);

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var existing = await dbContext.SystemSettings
            .FirstOrDefaultAsync(s => s.Key == key, cancellationToken).ConfigureAwait(false);

        if (existing != null)
        {
            existing.Value = json;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            dbContext.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = json,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        lock (_lock)
        {
            if (workspaceId.HasValue)
            {
                _workspaceOverrides[workspaceId.Value] = cloned.Clone();
            }
            else
            {
                _globalSettings = cloned.Clone();
            }
        }

        _logger.LogInformation("Updated and persisted security settings (workspaceId={WorkspaceId}).", workspaceId);
        return cloned;
    }

    private static void ValidateSettingsOrThrow(SecuritySettings settings)
    {
        if (settings.Sast.TimeoutSeconds <= 0)
        {
            throw new SecurityConfigurationException(
                $"Invalid SAST timeout '{settings.Sast.TimeoutSeconds}' for '{nameof(SecuritySastOptions.TimeoutSeconds)}'. Timeout must be greater than 0 seconds.");
        }

        if (!Enum.IsDefined(typeof(SecurityFindingSeverity), settings.Sast.FailSeverity))
        {
            throw new SecurityConfigurationException(
                $"Invalid SAST severity '{settings.Sast.FailSeverity}' for '{nameof(SecuritySastOptions.FailSeverity)}'.");
        }

        var g = settings.Guardrail;
        if (g.TimeoutSeconds <= 0)
        {
            throw new SecurityConfigurationException(
                $"Invalid guardrail timeout '{g.TimeoutSeconds}' for '{nameof(SecurityGuardrailOptions.TimeoutSeconds)}'. Timeout must be greater than 0 seconds.");
        }

        if (!Enum.IsDefined(typeof(SecurityFindingSeverity), g.MinimumRiskSeverity))
        {
            throw new SecurityConfigurationException(
                $"Invalid guardrail severity '{g.MinimumRiskSeverity}' for '{nameof(SecurityGuardrailOptions.MinimumRiskSeverity)}'.");
        }

        if (!double.IsFinite(g.MaxCodebaseImpactPercent) || g.MaxCodebaseImpactPercent <= 0 || g.MaxCodebaseImpactPercent > 100)
        {
            throw new SecurityConfigurationException(
                $"Invalid '{nameof(SecurityGuardrailOptions.MaxCodebaseImpactPercent)}' value '{g.MaxCodebaseImpactPercent}'. Value must be in (0, 100].");
        }

        if (!double.IsFinite(g.MaxFileImpactPercent) || g.MaxFileImpactPercent <= 0 || g.MaxFileImpactPercent > 100)
        {
            throw new SecurityConfigurationException(
                $"Invalid '{nameof(SecurityGuardrailOptions.MaxFileImpactPercent)}' value '{g.MaxFileImpactPercent}'. Value must be in (0, 100].");
        }

        if (g.MaxChangedFiles <= 0 || g.MaxChangedLines <= 0)
        {
            throw new SecurityConfigurationException(
                "Blast radius limits (MaxChangedFiles and MaxChangedLines) must be greater than 0.");
        }

        if (!double.IsFinite(g.ShannonEntropyThreshold) || g.ShannonEntropyThreshold <= 0 ||
            g.EntropyMinStringLength <= 0 || g.MinSuspiciousBase64Length <= 0 ||
            g.MinSuspiciousHexLength <= 0 || g.MaxLineLength <= 0)
        {
            throw new SecurityConfigurationException(
                "Payload and entropy thresholds must be positive.");
        }

        if (g.MaxJudgeChunkBytes <= 0 || g.MaxConsecutiveDeletedLines < 0)
        {
            throw new SecurityConfigurationException(
                "LLM judge chunk limit must be positive and MaxConsecutiveDeletedLines must be non-negative.");
        }
    }

    private static string ResolveStorageKey(int? workspaceId)
    {
        if (!workspaceId.HasValue)
        {
            return SecurityConstants.GlobalSecuritySettingsKey;
        }

        if (workspaceId.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workspaceId), "Workspace ID must be positive when specified.");
        }

        return SecurityConstants.WorkspaceSecuritySettingsKey(workspaceId.Value);
    }

    private void RaiseSettingsChanged(int? workspaceId, SecuritySettings settings)
    {
        try
        {
            OnSettingsChanged?.Invoke(workspaceId, settings.Clone());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error invoking OnSettingsChanged callback.");
        }
    }
}
