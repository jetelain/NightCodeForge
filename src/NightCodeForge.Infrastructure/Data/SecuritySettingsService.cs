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
    private static readonly JsonSerializerOptions DeserializationOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SecuritySettingsService> _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private SecuritySettings _globalSettings = new();
    private readonly Dictionary<int, SecuritySettings> _workspaceOverrides = new();
    private readonly Dictionary<int, SecurityAllowlistAdditions> _workspaceAllowlists = new();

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
            return GetSettingsCoreLocked(workspaceId);
        }
    }

    public bool HasWorkspaceOverride(int workspaceId)
    {
        lock (_lock)
        {
            return _workspaceOverrides.ContainsKey(workspaceId) ||
                   (_workspaceAllowlists.TryGetValue(workspaceId, out var additions) && !additions.IsEmpty);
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
        IReadOnlyCollection<string>? additionalRules = null;

        lock (_lock)
        {
            globalCopy = _globalSettings.Sast.Clone();
            if (workspaceId.HasValue && _workspaceOverrides.TryGetValue(workspaceId.Value, out var wsOverride))
            {
                workspaceCopy = wsOverride.Sast.Clone();
            }
            else if (workspaceId.HasValue &&
                     _workspaceAllowlists.TryGetValue(workspaceId.Value, out var additions) &&
                     additions.SastIgnoreRules.Count > 0)
            {
                additionalRules = new List<string>(additions.SastIgnoreRules);
            }
        }

        return SecuritySastOptionsResolver.Resolve(
            globalCopy,
            workspaceCopy,
            repoConfig,
            stageConfig,
            dataBag,
            constructorCommandOverride,
            additionalRules);
    }

    public async Task<SecuritySettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var rows = await dbContext.SystemSettings
                .AsNoTracking()
                .Where(s => s.Key == SecurityConstants.GlobalSecuritySettingsKey ||
                            s.Key.StartsWith(SecurityConstants.WorkspaceSecuritySettingsKeyPrefix) ||
                            s.Key.StartsWith(SecurityConstants.WorkspaceSecurityAllowlistsKeyPrefix))
                .ToListAsync(cancellationToken).ConfigureAwait(false);

            SecuritySettings? loadedGlobal = null;
            var loadedWorkspaceOverrides = new Dictionary<int, SecuritySettings>();
            var loadedWorkspaceAllowlists = new Dictionary<int, SecurityAllowlistAdditions>();

            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Value))
                {
                    continue;
                }

                if (string.Equals(row.Key, SecurityConstants.GlobalSecuritySettingsKey, StringComparison.Ordinal))
                {
                    var parsed = TryDeserializeAndValidateSettings(row.Key, row.Value);
                    if (parsed != null)
                    {
                        loadedGlobal = parsed;
                    }
                }
                else if (row.Key.StartsWith(SecurityConstants.WorkspaceSecuritySettingsKeyPrefix, StringComparison.Ordinal))
                {
                    var idPart = row.Key[SecurityConstants.WorkspaceSecuritySettingsKeyPrefix.Length..];
                    if (int.TryParse(idPart, out var wsId) && wsId > 0)
                    {
                        var parsed = TryDeserializeAndValidateSettings(row.Key, row.Value);
                        if (parsed != null)
                        {
                            loadedWorkspaceOverrides[wsId] = parsed;
                        }
                    }
                }
                else if (row.Key.StartsWith(SecurityConstants.WorkspaceSecurityAllowlistsKeyPrefix, StringComparison.Ordinal))
                {
                    var idPart = row.Key[SecurityConstants.WorkspaceSecurityAllowlistsKeyPrefix.Length..];
                    if (int.TryParse(idPart, out var wsId) && wsId > 0)
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<SecurityAllowlistAdditions>(row.Value, DeserializationOptions);
                            if (parsed != null)
                            {
                                var cloned = parsed.Clone();
                                if (!cloned.IsEmpty)
                                {
                                    loadedWorkspaceAllowlists[wsId] = cloned;
                                }
                            }
                        }
                        catch (JsonException ex)
                        {
                            _logger.LogWarning(ex, "Ignoring corrupted workspace security allowlists JSON for key '{Key}'.", row.Key);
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

                _workspaceAllowlists.Clear();
                foreach (var kvp in loadedWorkspaceAllowlists)
                {
                    if (!_workspaceOverrides.ContainsKey(kvp.Key))
                    {
                        _workspaceAllowlists[kvp.Key] = kvp.Value;
                    }
                }
            }

            _logger.LogInformation(
                "Loaded security settings from database (hasGlobal={HasGlobal}, workspaceOverrides={OverrideCount}, workspaceAllowlists={AllowlistCount}).",
                loadedGlobal != null,
                loadedWorkspaceOverrides.Count,
                loadedWorkspaceAllowlists.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load security settings from database; retaining current in-memory configuration.");
        }
        finally
        {
            _writeLock.Release();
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
            additions => additions.SastIgnoreRules,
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
            additions => additions.WellKnownSafeDomains,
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
            additions => additions.WellKnownSafePackages,
            workspaceId,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task AddAllowlistEntryAsync(
        string normalizedValue,
        Func<SecuritySettings, List<string>> targetSelector,
        Func<SecurityAllowlistAdditions, List<string>> additionsSelector,
        int? workspaceId,
        CancellationToken cancellationToken)
    {
        ResolveStorageKey(workspaceId);

        SecuritySettings? updated = null;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool hasFullWorkspaceOverride;
            SecuritySettings currentEffective;
            SecurityAllowlistAdditions? currentAdditions = null;
            lock (_lock)
            {
                hasFullWorkspaceOverride = workspaceId.HasValue && _workspaceOverrides.ContainsKey(workspaceId.Value);
                currentEffective = GetSettingsCoreLocked(workspaceId);
                if (workspaceId.HasValue && !hasFullWorkspaceOverride)
                {
                    currentAdditions = _workspaceAllowlists.TryGetValue(workspaceId.Value, out var existing)
                        ? existing.Clone()
                        : new SecurityAllowlistAdditions();
                }
            }

            var effectiveList = targetSelector(currentEffective);
            if (!effectiveList.Contains(normalizedValue, StringComparer.OrdinalIgnoreCase))
            {
                if (workspaceId.HasValue && !hasFullWorkspaceOverride)
                {
                    var additionsList = additionsSelector(currentAdditions!);
                    if (!additionsList.Contains(normalizedValue, StringComparer.OrdinalIgnoreCase))
                    {
                        additionsList.Add(normalizedValue);
                    }

                    await PersistAllowlistAdditionsAsync(workspaceId.Value, currentAdditions!, cancellationToken).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _workspaceAllowlists[workspaceId.Value] = currentAdditions!.Clone();
                        updated = GetSettingsCoreLocked(workspaceId);
                    }
                }
                else
                {
                    effectiveList.Add(normalizedValue);
                    updated = await UpdateSettingsCoreAsync(currentEffective, workspaceId, cancellationToken).ConfigureAwait(false);
                }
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
                var overrideKey = ResolveStorageKey(workspaceId);
                var allowlistsKey = SecurityConstants.WorkspaceSecurityAllowlistsKey(workspaceId.Value);
                using var scope = _scopeFactory.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var existingRows = await dbContext.SystemSettings
                    .Where(s => s.Key == overrideKey || s.Key == allowlistsKey)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);

                if (existingRows.Count > 0)
                {
                    dbContext.SystemSettings.RemoveRange(existingRows);
                    await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    _workspaceOverrides.Remove(workspaceId.Value);
                    _workspaceAllowlists.Remove(workspaceId.Value);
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
        SecuritySettingsValidator.ValidateOrThrow(cloned);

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

        if (workspaceId.HasValue)
        {
            var allowlistsKey = SecurityConstants.WorkspaceSecurityAllowlistsKey(workspaceId.Value);
            var staleAllowlistRow = await dbContext.SystemSettings
                .FirstOrDefaultAsync(s => s.Key == allowlistsKey, cancellationToken).ConfigureAwait(false);
            if (staleAllowlistRow != null)
            {
                dbContext.SystemSettings.Remove(staleAllowlistRow);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        lock (_lock)
        {
            if (workspaceId.HasValue)
            {
                _workspaceOverrides[workspaceId.Value] = cloned.Clone();
                _workspaceAllowlists.Remove(workspaceId.Value);
            }
            else
            {
                _globalSettings = cloned.Clone();
            }
        }

        _logger.LogInformation("Updated and persisted security settings (workspaceId={WorkspaceId}).", workspaceId);
        return cloned;
    }

    private async Task PersistAllowlistAdditionsAsync(
        int workspaceId,
        SecurityAllowlistAdditions additions,
        CancellationToken cancellationToken)
    {
        var key = SecurityConstants.WorkspaceSecurityAllowlistsKey(workspaceId);
        var json = JsonSerializer.Serialize(additions, (JsonSerializerOptions?)null);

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
    }

    private SecuritySettings GetSettingsCoreLocked(int? workspaceId)
    {
        if (workspaceId.HasValue && _workspaceOverrides.TryGetValue(workspaceId.Value, out var wsSettings))
        {
            return wsSettings.Clone();
        }

        var merged = _globalSettings.Clone();
        if (workspaceId.HasValue && _workspaceAllowlists.TryGetValue(workspaceId.Value, out var additions))
        {
            MergeDistinctStrings(merged.Sast.IgnoreRules, additions.SastIgnoreRules);
            MergeDistinctStrings(merged.Guardrail.WellKnownSafeDomains, additions.WellKnownSafeDomains);
            MergeDistinctStrings(merged.Guardrail.WellKnownSafePackages, additions.WellKnownSafePackages);
        }

        return merged;
    }

    private SecuritySettings? TryDeserializeAndValidateSettings(string key, string json)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<SecuritySettings>(json, DeserializationOptions);
            if (parsed == null)
            {
                return null;
            }

            var cloned = parsed.Clone();
            SecuritySettingsValidator.ValidateOrThrow(cloned);
            return cloned;
        }
        catch (Exception ex) when (ex is JsonException or SecurityConfigurationException)
        {
            _logger.LogWarning(ex, "Ignoring invalid or corrupted security settings for key '{Key}'.", key);
            return null;
        }
    }

    private static void MergeDistinctStrings(List<string> target, IEnumerable<string> additions)
    {
        var existing = new HashSet<string>(target, StringComparer.OrdinalIgnoreCase);
        foreach (var item in additions)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            var trimmed = item.Trim();
            if (existing.Add(trimmed))
            {
                target.Add(trimmed);
            }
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
