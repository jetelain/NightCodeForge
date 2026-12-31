using Hangfire;
using Hangfire.Storage.SQLite;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Handoff;
using SQLite;

namespace NightCodeForge.Infrastructure.BackgroundJobs;

/// <summary>
/// Configuration extensions setting up Hangfire SQLite storage and dedicated background processing servers.
/// </summary>
public static class HangfireConfigurationExtensions
{
    /// <summary>
    /// Minimum, default and maximum number of concurrent LLM inference workers.
    /// </summary>
    public const int MinInferenceWorkerCount = 1;
    public const int DefaultInferenceWorkerCount = 1;
    public const int MaxInferenceWorkerCount = 16;

    /// <summary>
    /// Default timeout for clean shutdown of individual Hangfire background processing servers.
    /// </summary>
    public static readonly TimeSpan DefaultHangfireShutdownTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Default stop timeout given to workers to finish current job before aborting during server stop.
    /// </summary>
    public static readonly TimeSpan DefaultHangfireStopTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Default host shutdown timeout coordinating hosted service stops.
    /// </summary>
    public static readonly TimeSpan DefaultHostShutdownTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Default SQLite busy timeout configured on Hangfire SQLite-net connections.
    /// </summary>
    public static readonly TimeSpan DefaultHangfireBusyTimeout = TimeSpan.FromSeconds(AppDbContext.SqliteBusyTimeoutSeconds);

    /// <summary>
    /// Default SQLite-net open flags preserving full mutex thread safety across Hangfire workers.
    /// </summary>
    public const SQLiteOpenFlags DefaultHangfireOpenFlags =
        SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex;

    /// <summary>
    /// Configures Hangfire with SQLite storage and registers the task job queue service.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeHangfire(
        this IServiceCollection services,
        string sqliteConnectionString = NcfConstants.DefaultHangfireConnectionString,
        SQLiteStorageOptions? storageOptions = null)
    {
        services.AddHangfire(config =>
        {
            config
                .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer()
                .UseRecommendedSerializerSettings()
                .UseSQLiteStorage(
                    CreateSqliteConnectionFactory(sqliteConnectionString),
                    storageOptions ?? CreateDefaultStorageOptions());
        });

        services.AddScoped<ITaskJobQueue, HangfireTaskJobQueue>();
        services.TryAddScoped<IIdeationDraftPruningService, IdeationDraftPruningService>();
        services.TryAddScoped<IRuntimeOrphanTaskReconciliationService, RuntimeOrphanTaskReconciliationService>();
        services.Replace(ServiceDescriptor.Singleton<IHangfireInferenceActivityProbe, HangfireInferenceActivityProbe>());
        services.Replace(ServiceDescriptor.Singleton<IHangfireInferenceQueueCountsProbe>(
            sp => (IHangfireInferenceQueueCountsProbe)sp.GetRequiredService<IHangfireInferenceActivityProbe>()));

        return services;
    }

    internal static string ExtractSqliteDatabasePath(string sqliteConnectionString)
    {
        var dbPath = sqliteConnectionString;
        if (dbPath.Contains("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            var parts = dbPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                if (part.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
                {
                    dbPath = part["Data Source=".Length..].Trim();
                    break;
                }
            }
        }

        return dbPath;
    }

    public static SQLiteDbConnectionFactory CreateSqliteConnectionFactory(string sqliteConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sqliteConnectionString);
        var dbPath = ExtractSqliteDatabasePath(sqliteConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath, nameof(sqliteConnectionString));
        return new SQLiteDbConnectionFactory(() => CreateSqliteConnection(dbPath));
    }

    internal static SQLiteConnection CreateSqliteConnection(string dbPath)
    {
        return new SQLiteConnection(dbPath, DefaultHangfireOpenFlags, storeDateTimeAsTicks: true)
        {
            BusyTimeout = DefaultHangfireBusyTimeout
        };
    }

    /// <summary>
    /// Configures the two isolated Hangfire processing servers via IServiceCollection:
    /// 1. NCF-LLM-Inference-Worker (WorkerCount = N, default 1, clamped to 1..16, IsLightweightServer = true) on queues [llm-urgent, llm-code-review, llm-implementation, llm-task-review, llm-inference]
    /// 2. NCF-Utility-Worker (WorkerCount = 4, IsLightweightServer = false) on queue [default]
    /// Also wraps the registered hosted services in <see cref="GracefulHangfireServerHostedService"/> to handle cancellation tokens gracefully.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeHangfireServers(this IServiceCollection services, int inferenceWorkerCount = DefaultInferenceWorkerCount)
    {
        var clampedWorkerCount = Math.Clamp(inferenceWorkerCount, MinInferenceWorkerCount, MaxInferenceWorkerCount);
        var startIndex = services.Count;

        services.AddHangfireServer(options =>
        {
            CopyServerOptions(options, CreateLlmInferenceServerOptions(clampedWorkerCount));
        });

        services.AddHangfireServer(options =>
        {
            CopyServerOptions(options, CreateUtilityServerOptions());
        });

        services.TryAddSingleton(sp => new LlmInferenceHangfireServerHolder(
            clampedWorkerCount,
            workerCount => new HangfireBackgroundJobServerHostedService(
                CreateLlmInferenceServerOptions(workerCount),
                sp.GetRequiredService<JobStorage>())));
        services.TryAddSingleton<ILlmInferenceHangfireServerHandle>(sp => sp.GetRequiredService<LlmInferenceHangfireServerHolder>());
        services.TryAddSingleton<ILlmWorkerConcurrencyManager, LlmWorkerConcurrencyManager>();

        WrapHangfireHostedServices(services, startIndex);

        return services;
    }

    /// <summary>
    /// Returns the BackgroundJobServerOptions for the LLM inference worker (WorkerCount = N, default 1, clamped to 1..16).
    /// Marked as lightweight to prevent running duplicate storage maintenance processes.
    /// </summary>
    public static BackgroundJobServerOptions CreateLlmInferenceServerOptions(int workerCount = DefaultInferenceWorkerCount) =>
        new()
        {
            ServerName = "NCF-LLM-Inference-Worker",
            WorkerCount = Math.Clamp(workerCount, MinInferenceWorkerCount, MaxInferenceWorkerCount),
            Queues = HangfireQueues.InferenceQueues,
            IsLightweightServer = true,
            ShutdownTimeout = DefaultHangfireShutdownTimeout,
            StopTimeout = DefaultHangfireStopTimeout
        };

    /// <summary>
    /// Returns the BackgroundJobServerOptions for the utility and Git operations worker (WorkerCount = 4).
    /// Handles storage-wide background maintenance processes.
    /// </summary>
    public static BackgroundJobServerOptions CreateUtilityServerOptions() =>
        new()
        {
            ServerName = "NCF-Utility-Worker",
            WorkerCount = 4,
            Queues = new[] { HangfireQueues.Default },
            IsLightweightServer = false,
            ShutdownTimeout = DefaultHangfireShutdownTimeout,
            StopTimeout = DefaultHangfireStopTimeout
        };

    private static void CopyServerOptions(BackgroundJobServerOptions target, BackgroundJobServerOptions source)
    {
        target.ServerName = source.ServerName;
        target.WorkerCount = source.WorkerCount;
        target.Queues = source.Queues;
        target.IsLightweightServer = source.IsLightweightServer;
        target.ShutdownTimeout = source.ShutdownTimeout;
        target.StopTimeout = source.StopTimeout;
    }

    private static void WrapHangfireHostedServices(IServiceCollection services, int startIndex)
    {
        bool wrappedLlmServer = false;
        for (int i = startIndex; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationFactory != null)
            {
                var originalFactory = descriptor.ImplementationFactory;
                var isLlmInferenceServer = !wrappedLlmServer;
                wrappedLlmServer = true;
                services[i] = ServiceDescriptor.Describe(
                    typeof(IHostedService),
                    sp =>
                    {
                        var wrapped = new GracefulHangfireServerHostedService(
                            () => (IHostedService)originalFactory(sp),
                            sp.GetRequiredService<ITaskCancellationManager>(),
                            sp.GetRequiredService<IInstanceOwnershipStore>(),
                            sp.GetRequiredService<ILogger<GracefulHangfireServerHostedService>>());
                        if (isLlmInferenceServer)
                        {
                            sp.GetRequiredService<LlmInferenceHangfireServerHolder>().Register(wrapped);
                        }
                        return wrapped;
                    },
                    descriptor.Lifetime);
            }
        }
    }

#pragma warning disable CS0618 // Type or member is obsolete
    /// <summary>
    /// Launches the two isolated Hangfire servers via IApplicationBuilder:
    /// 1. NCF-LLM-Inference-Worker (WorkerCount = N, default 1, clamped to 1..16) on queues [llm-urgent, llm-code-review, llm-implementation, llm-task-review, llm-inference]
    /// 2. NCF-Utility-Worker (WorkerCount = 4) on queue [default]
    /// </summary>
    public static IApplicationBuilder UseNightCodeForgeHangfireServers(this IApplicationBuilder app, int inferenceWorkerCount = DefaultInferenceWorkerCount)
    {
        app.UseHangfireServer(CreateLlmInferenceServerOptions(inferenceWorkerCount));
        app.UseHangfireServer(CreateUtilityServerOptions());
        return app;
    }
    /// <summary>
    /// Default Hangfire job invisibility timeout for SQLite storage to support long-running agent cohorts.
    /// </summary>
    public static readonly TimeSpan DefaultInvisibilityTimeout = TimeSpan.FromHours(12);

    /// <summary>
    /// Creates the default SQLiteStorageOptions with 12-hour InvisibilityTimeout to support atomic cohorts.
    /// </summary>
    public static SQLiteStorageOptions CreateDefaultStorageOptions() => new()
    {
        QueuePollInterval = TimeSpan.FromSeconds(1),
        InvisibilityTimeout = DefaultInvisibilityTimeout
    };
#pragma warning restore CS0618
}

