using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Infrastructure.Data;

/// <summary>
/// Shared JSON persistence and in-memory cache/callback update helper for <see cref="SystemSetting"/> rows.
/// </summary>
internal static class SystemSettingPersistenceHelper
{
    internal static async Task PersistJsonSettingAsync<T>(
        IServiceScopeFactory scopeFactory,
        string settingKey,
        T clonedValue,
        Action<T> updateCache,
        Func<Action<T>?> getOnChanged,
        ILogger logger,
        string settingDisplayName,
        string callbackEventName,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(clonedValue, (JsonSerializerOptions?)null);

        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var existing = await dbContext.SystemSettings
            .FirstOrDefaultAsync(s => s.Key == settingKey, cancellationToken);

        if (existing != null)
        {
            existing.Value = json;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            dbContext.SystemSettings.Add(new SystemSetting
            {
                Key = settingKey,
                Value = json,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        updateCache(clonedValue);

        logger.LogInformation("Updated and persisted {SettingDisplayName}.", settingDisplayName);

        try
        {
            getOnChanged()?.Invoke(clonedValue);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error firing {CallbackEventName} callback.", callbackEventName);
        }
    }
}
