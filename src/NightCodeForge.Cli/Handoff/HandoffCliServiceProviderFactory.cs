using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Infrastructure;
using NightCodeForge.Infrastructure.Handoff;

namespace NightCodeForge.Cli.Handoff;

/// <summary>
/// Builds a scoped DI container wired to a resolved NightCodeForge installation root
/// with offline SQLite pause probing.
/// </summary>
public static class HandoffCliServiceProviderFactory
{
    public static ServiceProvider Create(
        CliResolvedInstance instance,
        Action<IServiceCollection>? configureOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(instance.Configuration);
        services.AddSingleton<IHostEnvironment>(new CliHostEnvironment(instance.InstallRoot));
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Warning);
        });

        services.AddNightCodeForgeCoreAndInfrastructure(instance.DefaultConnectionString);
        services.Replace(ServiceDescriptor.Singleton<IOperationsPauseProbe, DatabaseOperationsPauseProbe>());

        configureOverrides?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private sealed class CliHostEnvironment : IHostEnvironment
    {
        public CliHostEnvironment(string contentRootPath)
        {
            ContentRootPath = contentRootPath;
            ContentRootFileProvider = new NullFileProvider();
        }

        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "NightCodeForge.Cli";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
