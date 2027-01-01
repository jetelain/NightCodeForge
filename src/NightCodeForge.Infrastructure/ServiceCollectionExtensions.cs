using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pmad.LocalApi.Security;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Resilience;
using NightCodeForge.Infrastructure.Security;
using NightCodeForge.Infrastructure.Tailscale;
using Pmad.Markitdown;

namespace NightCodeForge.Infrastructure;

/// <summary>
/// Extension methods for configuring NightCodeForge infrastructure, persistence, workflow orchestration, and background jobs.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers all core and infrastructure services required for NightCodeForge.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeCoreAndInfrastructure(
        this IServiceCollection services,
        string dbConnectionString = NcfConstants.DefaultDbConnectionString)
    {
        // 1. Database & SignalR Core
        services.AddSignalR();
        services.AddDbContextFactory<AppDbContext>(options =>
            options.UseSqlite(dbConnectionString, sqliteOptions =>
                {
                    sqliteOptions.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                    sqliteOptions.CommandTimeout(Data.AppDbContext.SqliteBusyTimeoutSeconds);
                })
                .AddInterceptors(Data.SqlitePragmaConnectionInterceptor.Instance));
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

        // 2. Repositories & Stores
        services.TryAddSingleton<IMachineBindingsStore>(sp =>
        {
            var contentRootPath = sp.GetService<IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;
            return new FileMachineBindingsStore(
                contentRootPath,
                sp.GetRequiredService<ILogger<FileMachineBindingsStore>>());
        });
        services.TryAddSingleton<IMachineRoutingOverrideProvider>(sp => sp.GetRequiredService<IMachineBindingsStore>());
        services.TryAddSingleton<IInstanceOwnershipStore>(sp =>
        {
            var contentRootPath = sp.GetService<IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;
            return new FileInstanceOwnershipStore(
                contentRootPath,
                sp.GetRequiredService<ILogger<FileInstanceOwnershipStore>>());
        });

        services.TryAddScoped<ITaskRepository, EfCoreTaskRepository>();
        services.TryAddScoped<EfCoreWorkspaceRepository>();
        services.TryAddScoped<IWorkspaceRepository>(sp => new MachineBindingSyncingWorkspaceRepository(
            sp.GetRequiredService<EfCoreWorkspaceRepository>(),
            sp.GetRequiredService<ISandboxCustomizationRepository>(),
            sp.GetRequiredService<IMachineBindingsStore>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddScoped<IWorkflowRepository, EfCoreWorkflowRepository>();
        services.TryAddScoped<ITaskDependencyStore, EfCoreTaskDependencyStore>();
        services.TryAddScoped<ITaskAttachmentRepository, EfCoreTaskAttachmentRepository>();
        services.TryAddScoped<ISandboxCustomizationRepository, EfCoreSandboxCustomizationRepository>();
        services.TryAddScoped<ISandboxCustomizationResolver, Services.SandboxCustomizationResolver>();
        services.TryAddSingleton<IGlobalOptimizationSettingsService, GlobalOptimizationSettingsService>();
        services.TryAddSingleton<IWebSearchSettingsService, WebSearchSettingsService>();
        services.TryAddSingleton<ISecuritySettingsService, SecuritySettingsService>();
        services.TryAddSingleton<Configuration.ISecurityOptionsConfigurationWriter, Configuration.SecurityOptionsConfigurationWriter>();
        services.TryAddScoped<IAgentProfileSettingsService, EfCoreAgentProfileSettingsService>();
        services.TryAddSingleton<IOperationsStateStore, OperationsStateStore>();
        services.TryAddSingleton<IWorkerStateService, Telemetry.TelemetryWorkerStateService>();
        services.BindConfigurationSectionAsDefault<NightCodeForge.Core.Services.OperationsControlOptions>(
            NightCodeForge.Core.Services.OperationsControlOptions.SectionName);
        services.TryAddSingleton<IOperationsControlService, OperationsControlService>();

        // 3. Concurrency & DAG Engine
        services.TryAddSingleton<ITaskCancellationManager, TaskCancellationManager>();
        services.TryAddScoped<IDependencyResolutionEngine, DependencyResolutionEngine>();

        // 4. Secret Stores, Redactor, Git, Execution Infrastructure & Activity Streamer (DB-free, SignalR-free core)
        services.TryAddSingleton<IGitHubTokenStore, GitHub.GitHubTokenStore>();
        services.TryAddSingleton<IApiKeySecretStore, Security.KeySharpApiKeySecretStore>();
        services.TryAddSingleton<ISandboxSecretStore, Security.KeySharpSandboxSecretStore>();
        services.TryAddSingleton<Core.Security.ISecretRedactor, Core.Security.SecretRedactor>();
        services.TryAddScoped<ITaskDiffReader, TaskDiffReader>();
        services.AddNightCodeForgeExecutionInfrastructure();
        var existingTelemetry = services.LastOrDefault(d => d.ServiceType == typeof(IOperationsTelemetryService));
        if (existingTelemetry == null || existingTelemetry.ImplementationType == typeof(Telemetry.InMemoryOperationsTelemetryService))
        {
            services.RemoveAll<IOperationsTelemetryService>();
            services.AddSingleton<IOperationsTelemetryService, Telemetry.OperationsTelemetryService>();
        }
        var existingUsageStore = services.LastOrDefault(d => d.ServiceType == typeof(IOpenAiSessionUsageStore));
        if (existingUsageStore == null || existingUsageStore.ImplementationType == typeof(Core.Inference.OpenAiSessionUsageStore))
        {
            services.RemoveAll<IOpenAiSessionUsageStore>();
            services.AddSingleton<IOpenAiSessionUsageStore, Inference.SqliteOpenAiSessionUsageStore>();
        }
        services.TryAddSingleton<IOpenAiModelAllowlistCache, Inference.OpenAiModelAllowlistCache>();
        services.TryAddSingleton<IAgentProfileProviderReconciliationService, Services.AgentProfileProviderReconciliationService>();
        services.TryAddScoped<IGitRepositoryBrowserService, GitRepositoryBrowserService>();
        services.BindConfigurationSectionAsDefault<NightCodeForge.Core.Domain.LocalDiscoveryOptions>(
            NightCodeForge.Core.Domain.LocalDiscoveryOptions.SectionName);
        services.TryAddSingleton<ILocalRepositoryDiscoveryService, Git.LocalRepositoryDiscoveryService>();
        services.TryAddScoped<IWorkspaceTemplateService, Templates.WorkspaceTemplateService>();

        // 5. Workflow Pipeline & Orchestration
        services.TryAddSingleton<IPromptTemplateRenderer, ScribanPromptTemplateRenderer>();
        services.TryAddSingleton<IWorkflowStageRegistry, WorkflowStageRegistry>();
        services.TryAddScoped<IWorkflowStageFactory, WorkflowStageFactory>();
        services.TryAddScoped<IWorkflowPipelineProvider, DatabaseWorkflowPipelineProvider>();
        services.TryAddScoped<IConflictResolutionVerifier, ConflictResolutionVerifier>();
        services.TryAddScoped<ITaskWorkspacePreparer, TaskWorkspacePreparer>();
        services.TryAddScoped<IEnvironmentRemediationService, EnvironmentRemediationService>();
        services.TryAddScoped<IWorkspaceVerificationService, Services.WorkspaceVerificationService>();
        services.TryAddScoped<ITaskPullRequestService, TaskPullRequestService>();
        services.TryAddScoped<ITaskDiskSyncCoordinator, TaskDiskSyncCoordinator>();
        services.TryAddScoped<ITaskMergeAndCascadeCoordinator, TaskMergeAndCascadeCoordinator>();
        services.TryAddScoped<ITaskLifecycleMutationCoordinator, TaskLifecycleMutationCoordinator>();
        services.TryAddScoped<ITaskOrchestrator, TaskOrchestrator>();
        services.TryAddScoped<IWorkspaceGitRecoveryService, WorkspaceGitRecoveryService>();
        services.TryAddScoped<IActiveTaskRecoveryService, ActiveTaskRecoveryService>();
        services.TryAddScoped<IStartupRecoveryService, StartupRecoveryService>();
        services.TryAddScoped<IContainerStackImageMaintenanceService, Execution.ContainerStackImageMaintenanceService>();

        // 7. LLM inference services are provider-specific: see AddNightCodeForgeInference.

        // 8. Markdown ForgeTask Mirroring
        services.TryAddSingleton<ITaskMarkdownSyncService>(sp =>
            new TaskMarkdownSyncService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IWorkspacePathResolver>(),
                sp.GetRequiredService<IInstanceOwnershipStore>(),
                sp.GetRequiredService<ILogger<TaskMarkdownSyncService>>()));

        // 9. Deterministic Quality Gate Stages
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicBuildStage>();
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicTestStage>();
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicFormatStage>();
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicSastStage>();
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicSecurityGuardrailStage>();
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicTestWithCoverageGate>();
        services.TryAddTransient<NightCodeForge.Core.Workflow.Stages.DeterministicWarningRatchetStage>();

        // 10. DiffGuard Post-Review Security Guardrail
        services.TryAddScoped<IDiffGuardEndpointResolver, Execution.DiffGuardEndpointResolver>();
        services.TryAddScoped<IDiffRiskScanner, Execution.DiffGuardCliRunner>();

        // 11. GitHub Integration Services & VCS Hosting Registry
        services.AddHttpClient<IGitHubDeviceAuthService, GitHub.GitHubDeviceAuthService>();
        services.AddHttpClient<IGitHubClientService, GitHub.GitHubClientService>();
        services.TryAddScoped<IGitHubPullRequestDeliveryService, GitHub.GitHubPullRequestDeliveryService>();
        services.TryAddScoped<IGitHubIssueSyncService, GitHub.GitHubIssueSyncService>();
        services.TryAddScoped<IGitHubTaskMirrorService, GitHub.GitHubTaskMirrorService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IVcsHostingProvider, GitHub.GitHubVcsHostingProvider>());
        services.TryAddScoped<IVcsHostingProviderRegistry, Git.VcsHostingProviderRegistry>();

        // 12. Companion API Key Store & Triage Handoff
        services.TryAddSingleton<IKeyProtector>(_ => KeyProtectorFactory.CreatePlatformDefault());
        services.TryAddSingleton<IApiKeyStore>(sp =>
        {
            var contentRootPath = sp.GetService<IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;
            return new ApiKeyStore(
                Path.Combine(contentRootPath, Configuration.HostConfigurationSources.UserConfigDirectoryName),
                sp.GetRequiredService<IKeyProtector>(),
                sp.GetRequiredService<ILogger<ApiKeyStore>>(),
                sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton<ICompanionTriageDraftStore, CompanionTriageDraftStore>();

        // 13. Workspace Attachments Intake & MarkItDown Conversion
        services.TryAddSingleton<IMarkitdown>(_ => new Markitdown(new MarkitdownOptions
        {
            IncludeTitle = true,
            CleanHtml = true,
            FilterHiddenText = true
        }));
        services.TryAddScoped<IAttachmentIntakeService, AttachmentIntakeService>();

        // 14. Handoff Mode Core & Bundle Engine
        services.TryAddSingleton<IOperationsPauseProbe, OperationsControlPauseProbe>();
        services.TryAddSingleton<IHangfireInferenceActivityProbe>(NoOpHangfireInferenceActivityProbe.Instance);
        services.TryAddSingleton<IHangfireInferenceQueueCountsProbe>(NoOpHangfireInferenceActivityProbe.Instance);
        services.TryAddSingleton<IIdeationActivityProbe>(NoOpIdeationActivityProbe.Instance);
        services.TryAddSingleton<ISqliteSnapshotService, SqliteSnapshotService>();
        services.TryAddSingleton<ITargetDatabaseClassifier, TargetDatabaseClassifier>();
        services.TryAddSingleton<IHandoffWslPreflightVerifier, HandoffWslPreflightVerifier>();
        services.TryAddScoped<IHandoffPreflightService, HandoffPreflightService>();
        services.TryAddScoped<ISandboxCustomizationHandoffReadinessService, SandboxCustomizationHandoffReadinessService>();
        services.TryAddScoped<IHandoffBindingResolver, HandoffBindingResolver>();
        services.TryAddScoped<HandoffGitWorkspaceEngine>();
        services.TryAddScoped<IHandoffDatabaseApplier, HandoffDatabaseApplier>();
        services.TryAddScoped<HandoffBundleStorageDependencies>();
        services.TryAddScoped<IHandoffBundleEngine, HandoffBundleEngine>();
        services.TryAddSingleton<ITailscaleCliRunner, TailscaleCliRunner>();
        services.TryAddScoped<ITaildropTransferService, TaildropTransferService>();

        return services;
    }

    /// <summary>
    /// Registers DB-free, SignalR-free, and Hangfire-free execution infrastructure services:
    /// Git CLI/workspaces, Docker/Podman container executor, process runner, runtime detection, layered stack image builder, ACP volume provisioner, and path resolution.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeExecutionInfrastructure(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IWorkspaceLockProvider, WorkspaceLockProvider>();
        services.AddGitInfrastructure();

        services.BindConfigurationSectionAsDefault<Execution.ExecutionEnvironmentProviderOptions>(
            Execution.ExecutionEnvironmentProviderOptions.SectionName);
        services.AddOptions<Execution.ContainerExecutorOptions>();
        services.BindConfigurationSectionAsDefault<NightCodeForge.Core.Security.SecurityOptions>(
            NightCodeForge.Core.Security.SecurityOptions.SectionName);
        services.BindConfigurationSectionAsDefault<NightCodeForge.Core.Security.ContainerEgressOptions>(
            NightCodeForge.Core.Security.ContainerEgressConstants.SectionName);
        services.BindConfigurationSectionAsDefault<NightCodeForge.Core.Resilience.RetryPolicyOptions>(
            NightCodeForge.Core.Resilience.RetryPolicyOptions.SectionName);
        services.BindConfigurationSectionAsDefault<NightCodeForge.Core.Resilience.LlmRetryPolicyOptions>(
            NightCodeForge.Core.Resilience.LlmRetryPolicyOptions.SectionName);

        services.TryAddSingleton<NightCodeForge.Core.Execution.IBackgroundTaskRunner, NightCodeForge.Core.Execution.BackgroundTaskRunner>();
        services.TryAddSingleton<IOperationsTelemetryService, Telemetry.InMemoryOperationsTelemetryService>();
        services.TryAddSingleton<NightCodeForge.Core.Execution.SystemProcessRunner>();
        services.TryAddSingleton<IProcessRunner>(sp => new Execution.TelemetryProcessRunner(
            sp.GetRequiredService<NightCodeForge.Core.Execution.SystemProcessRunner>(),
            sp.GetRequiredService<IOperationsTelemetryService>(),
            sp.GetRequiredService<NightCodeForge.Core.Security.ISecretRedactor>(),
            sp.GetRequiredService<ILogger<Execution.TelemetryProcessRunner>>()));
        services.TryAddSingleton<IWslMetadataService, Execution.WslMetadataService>();
        services.TryAddSingleton<IContainerRuntimeDetector, Execution.ContainerRuntimeDetector>();
        services.TryAddSingleton<IContainerStackImageBuilder, Execution.ContainerStackImageBuilder>();
        services.TryAddSingleton<IContainerAcpProvisioner, Execution.ContainerAcpProvisioner>();
        services.TryAddSingleton<IContainerAndroidSdkProvisioner, Execution.ContainerAndroidSdkProvisioner>();
        services.TryAddSingleton<IContainerToolchainProvisioner, Execution.ContainerToolchainProvisioner>();
        services.TryAddSingleton<ICompanionToolInstaller, Execution.CompanionToolInstaller>();
        services.TryAddSingleton<IDevSkimSastRunner, Execution.DevSkimSastRunner>();
        services.TryAddSingleton<IDiffGuardConfigManager, Execution.DiffGuardConfigManager>();
        services.TryAddSingleton<NightCodeForge.Core.Services.Security.IMarkdownFetchSafetyService, NightCodeForge.Core.Services.Security.MarkdownFetchSafetyService>();
        services.TryAddSingleton<NightCodeForge.Core.Services.Security.IEnvoyConfigGenerator, NightCodeForge.Core.Services.Security.EnvoyConfigGenerator>();
        services.TryAddSingleton<NightCodeForge.Core.Services.Security.IEnvoyEgressAuditService, NightCodeForge.Core.Services.Security.EnvoyEgressAuditService>();
        services.TryAddSingleton<NightCodeForge.Core.Services.Security.IContainerEgressSettingsService, NightCodeForge.Core.Services.Security.ContainerEgressSettingsService>();
        services.TryAddSingleton<Execution.IEnvoyEgressProxyManager, Execution.EnvoyEgressProxyManager>();
        services.TryAddSingleton<Execution.IContainerNetworkSafetyConfigurator, Execution.ContainerNetworkSafetyConfigurator>();
        services.TryAddSingleton<IHostUserIdentityResolver, Execution.HostUserIdentityResolver>();
        services.TryAddSingleton<IWorkspacePathResolver, Execution.WorkspacePathResolver>();
        services.TryAddSingleton<Execution.BareHostExecutionEnvironment>();
        services.TryAddSingleton<IExecutionEnvironment>(sp => sp.GetRequiredService<Execution.BareHostExecutionEnvironment>());
        services.TryAddTransient<Execution.WslExecutionEnvironment>();
        services.TryAddTransient<Execution.NightCodeForgeContainerExecutor>();
        services.TryAddSingleton<Execution.IContainerEnvironmentFactory, Execution.ContainerEnvironmentFactory>();
        services.TryAddScoped<ISandboxCustomizationResolver, NightCodeForge.Core.Execution.NoOpSandboxCustomizationResolver>();
        services.TryAddSingleton<IExecutionEnvironmentProvider, Execution.ExecutionEnvironmentProvider>();
        services.TryAddSingleton<NightCodeForge.Core.Security.ISecretRedactor>(_ => NightCodeForge.Core.Security.SecretRedactor.CreatePatternOnly());
        services.TryAddSingleton<NightCodeForge.Core.Streaming.IAgentActivityStreamer, NightCodeForge.Core.Streaming.InMemoryAgentActivityStreamer>();

        return services;
    }

    /// <summary>
    /// Registers the SignalR real-time activity bridge hosted service.
    /// </summary>
    public static IServiceCollection AddNightCodeForgeSignalRBridge(this IServiceCollection services)
    {
        services.AddHostedService<Hubs.SignalRActivityBridgeService>();
        return services;
    }
}
