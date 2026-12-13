using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Resilience;

namespace NightCodeForge.Infrastructure.Git;

/// <summary>
/// Service registration extensions for Git infrastructure components.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Git CLI runner, workspace manager, and Ext4 mirror synchronization services.
    /// </summary>
    public static IServiceCollection AddGitInfrastructure(this IServiceCollection services)
    {
        services.BindConfigurationSectionAsDefault<GitMirrorOptions>(GitMirrorOptions.SectionName);
        services.TryAddSingleton<IGitCliRunner, GitCliRunner>();
        services.TryAddSingleton<IGitWorkspaceManager, GitWorkspaceManager>();
        services.TryAddSingleton<IGitMirrorSyncService, GitMirrorSyncService>();
        services.TryAddSingleton<IGitAlertNotifier, LoggingGitAlertNotifier>();
        return services;
    }
}
