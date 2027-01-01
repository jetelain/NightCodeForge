using System.Runtime.InteropServices;
using Hangfire;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NightCodeForge.Agents;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Infrastructure;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Lifecycle;
using NightCodeForge.Infrastructure.Showcase;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Components;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Lifecycle;
using NightCodeForge.Web.Middleware;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Showcase;
using NightCodeForge.Web.Tailscale;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;
using Serilog;
using Serilog.Extensions.Logging;

HostLifecycleMonitor.ConfigureConsoleWindow();

var hostArgs = TailscaleCommandLine.StripArguments(ShowcaseCommandLine.StripArguments(args));
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = hostArgs,
    ContentRootPath = HasExplicitContentRootOverride(hostArgs) ? null : AppContext.BaseDirectory
});

Microsoft.Extensions.Logging.ILogger? appLogger = null;

// Frozen Showcase Host Mode: opt-in isolated configuration layer. Must run before user config/logging.
var showcaseOverlayProvider = ShowcaseHostConfigurator.ConfigureShowcase(builder, args);

// User-owned configuration layer (config/config.json next to the executable / content root), layered on top of
// the read-only factory appsettings.json. Must run before any configuration is consumed.
// Fail-open: an invalid user file is reported and ignored, never prevents startup.
// Bypassed in showcase mode so live host settings cannot leak into frozen captures.
var userConfigStatus = showcaseOverlayProvider.IsShowcaseEnabled
    ? UserConfigLoadStatus.Absent
    : HostConfigurationSources.AddUserConfiguration(
        builder.Configuration,
        builder.Environment.ContentRootPath,
        builder.Environment.EnvironmentName,
        logger: null,
        loggerAccessor: () => appLogger);

// --tailscale / --tailscale-service / --tailscale-port flags override every other configuration layer (skipped in showcase mode).
if (!showcaseOverlayProvider.IsShowcaseEnabled)
{
    builder.Configuration.AddInMemoryCollection(TailscaleCommandLine.ToConfiguration(args));
}

// Configure Serilog bootstrap logger & host lifecycle monitoring
var logsDirectory = HostLoggingConfigurator.ResolveLogsDirectory(builder.Configuration, builder.Environment.ContentRootPath);
var logFilePath = HostLoggingConfigurator.GetLogFilePath(logsDirectory);

Log.Logger = HostLoggingConfigurator.CreateBootstrapLogger(builder.Configuration, logFilePath);
var bootstrapLoggerFactory = new SerilogLoggerFactory(logger: null, dispose: false);

var hostLifecycleInfo = new HostLifecycleInfo(
    ProcessId: Environment.ProcessId,
    SessionId: Guid.NewGuid().ToString("N")[..12],
    Version: HostLifecycleMonitor.ResolveApplicationVersion(builder.Environment.ContentRootPath, typeof(Program).Assembly),
    EnvironmentName: builder.Environment.EnvironmentName,
    ContentRootPath: builder.Environment.ContentRootPath,
    LogsDirectory: logsDirectory,
    UserConfigStatus: userConfigStatus,
    ProcessStartedAtUtc: HostLifecycleMonitor.TryGetCurrentProcessStartTimeUtc(TimeProvider.System),
    OsDescription: RuntimeInformation.OSDescription,
    FrameworkDescription: RuntimeInformation.FrameworkDescription);

var lifecycleStateStore = new InstanceLifecycleStateStore(
    Path.Combine(logsDirectory, InstanceLifecycleStateStore.StateFileName),
    new SystemProcessLivenessChecker());

var lifecycleMonitor = new HostLifecycleMonitor(
    lifecycleStateStore,
    hostLifecycleInfo,
    bootstrapLoggerFactory.CreateLogger<HostLifecycleMonitor>(),
    TimeProvider.System,
    Log.CloseAndFlush,
    Console.WriteLine);

try
{
    lifecycleMonitor.BeginStartup();
    lifecycleMonitor.AttachProcessEventHandlers();

    builder.Logging.ClearProviders();

    builder.Services.AddSerilog((services, lc) =>
        HostLoggingConfigurator.Configure(lc, builder.Configuration, services, logFilePath));
    builder.Services.AddSingleton(lifecycleMonitor);

    // Add services to the container.
    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents()
        .AddHubOptions(options =>
        {
            options.MaximumReceiveMessageSize = NightCodeForge.Core.Domain.VisionConstants.MaxClipboardSignalRMessageBytes;
        });

    // Register Web UI State Services
    builder.Services.AddScoped<WorkspaceStateService>();
    builder.Services.AddSingleton<WorkerStateService>();
    builder.Services.AddScoped<ToastService>();
    builder.Services.AddScoped<ICommandPaletteService, CommandPaletteService>();
    builder.Services.AddScoped<IIdeationProposalService, IdeationProposalService>();
    builder.Services.AddScoped<IIdeationBacklogService, IdeationBacklogService>();
    builder.Services.AddScoped<IdeationSessionState>();
    builder.Services.AddScoped<IdeationRefinementService>();
    builder.Services.AddScoped<IWorkspaceProvisioningService, WorkspaceProvisioningService>();
    builder.Services.AddScoped<IWorkspaceIntakeUiService, WorkspaceIntakeUiService>();
    builder.Services.AddScoped<IWorkspaceTemplateUiService, WorkspaceTemplateUiService>();
    builder.Services.AddScoped<IWorkspaceVerificationUiService, WorkspaceVerificationUiService>();
    builder.Services.AddScoped<ReviewCommentStateService>();
    builder.Services.AddScoped<ReviewViewedStateService>();
    builder.Services.AddScoped<ITaskReviewService, TaskReviewService>();
    builder.Services.AddSingleton<ITranscriptAnalysisService, TranscriptAnalysisService>();
    builder.Services.AddScoped<ITranscriptBrowserService, TranscriptBrowserService>();
    builder.Services.AddScoped<IGitSyncService, GitSyncService>();
    builder.Services.AddSingleton<IDevQueueSkippedJobRegistry, DevQueueSkippedJobRegistry>();
    builder.Services.AddSingleton<NightCodeForge.Core.Overwatch.OverwatchLogDirectoryProvider>(
        new NightCodeForge.Core.Overwatch.OverwatchLogDirectoryProvider(logsDirectory));
    builder.Services.AddSingleton<NightCodeForge.Core.Overwatch.IControlPlaneEventStreamService, NightCodeForge.Infrastructure.Overwatch.ControlPlaneEventStreamService>();
    builder.Services.AddScoped<NightCodeForge.Core.Overwatch.IQueueControlService, NightCodeForge.Infrastructure.Overwatch.QueueControlService>();
    builder.Services.AddScoped<NightCodeForge.Core.Overwatch.ILlmRuntimeControlService, NightCodeForge.Infrastructure.Overwatch.LlmRuntimeControlService>();
    builder.Services.AddScoped<NightCodeForge.Core.Overwatch.IOverwatchDiagnosticsService, NightCodeForge.Infrastructure.Overwatch.OverwatchDiagnosticsService>();
    builder.Services.AddScoped<IDevQueueService, DevQueueService>();
    builder.Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
    builder.Services.AddScoped<ITaskMutationService, TaskMutationService>();
    builder.Services.AddScoped<IVisionCapabilityUiService, VisionCapabilityUiService>();
    builder.Services.AddScoped<IAttachmentUiService, AttachmentUiService>();
    builder.Services.AddScoped<ITaskCreationUiService, TaskCreationUiService>();
    builder.Services.AddScoped<ITaskDiskSyncCoordinator, TaskDiskSyncCoordinator>();
    builder.Services.AddSingleton<IDagLayoutEngine, DagLayoutEngine>();
    builder.Services.AddScoped<OperationsTelemetryUiService>();
    builder.Services.AddSingleton<ISyntaxHighlightingService, SimpleSyntaxHighlighter>();
    builder.Services.AddSingleton<IUserGuideService, UserGuideService>();
    builder.Services.AddScoped<ITaskFileResolverService, TaskFileResolverService>();
    builder.Services.AddScoped<ITaskDiffService, TaskDiffService>();
    builder.Services.AddSingleton<IControlPlaneQueueProbe, HangfireControlPlaneQueueProbe>();
    builder.Services.AddScoped<IControlPlaneQueryService, ControlPlaneQueryService>();
    builder.Services.AddScoped<IControlPlaneMutationService, ControlPlaneMutationService>();
    builder.Services.AddScoped<IWorkspaceDeletionGuard, WorkspaceDeletionGuard>();
    builder.Services.AddScoped<IWorkspaceLifecycleService, WorkspaceLifecycleService>();
    builder.Services.AddScoped<IControlPlaneWorkspaceService, ControlPlaneWorkspaceService>();
    builder.Services.AddScoped<ControlPlaneSecuritySettingsFacade>();
    builder.Services.AddScoped<ControlPlaneGitHubSettingsFacade>();
    builder.Services.AddScoped<IControlPlaneSettingsService, ControlPlaneSettingsService>();
    builder.Services.AddScoped<IControlPlaneMemoryService, ControlPlaneMemoryService>();
    builder.Services.AddSingleton<IControlPlaneTriageService, ControlPlaneTriageService>();
    builder.Services.AddScoped<IControlPlaneIdeationService, ControlPlaneIdeationService>();
    builder.Services.AddScoped<IGlobalSkillsManagerService, GlobalSkillsManagerService>();
    builder.Services.AddScoped<ISandboxToolchainManagementService, SandboxToolchainManagementService>();
    builder.Services.AddScoped<ISandboxCustomizationUiService, SandboxCustomizationUiService>();
    builder.Services.AddScoped<GitHubSettingsUiService>();
    builder.Services.AddSingleton<IApiKeySettingsUiService, ApiKeySettingsUiService>();
    builder.Services.AddScoped<IGatewayReadinessUiService, GatewayReadinessUiService>();
    builder.Services.AddSingleton<HandoffDownloadRegistry>();
    builder.Services.AddSingleton<IHandoffHostRestartService, HandoffHostRestartService>();
    builder.Services.AddScoped<HandoffReadinessProbeContext>();
    builder.Services.AddScoped<IHandoffReadinessChecklistService, HandoffReadinessChecklistService>();
    builder.Services.AddScoped<HandoffWebCollaborators>();
    builder.Services.AddScoped<IHandoffWebService, HandoffWebService>();

    // Register NightCodeForge domain and infrastructure services
    var defaultConnStr = builder.Configuration.GetConnectionString("DefaultConnection") ?? NcfConstants.DefaultDbConnectionString;
    var hangfireConnStr = builder.Configuration.GetConnectionString("HangfireConnection") ?? NcfConstants.DefaultHangfireConnectionString;

    var baseDbDir = HasExplicitContentRootOverride(hostArgs)
        ? builder.Environment.ContentRootPath
        : AppContext.BaseDirectory;
    if (!HasExplicitContentRootOverride(hostArgs) && builder.Environment.IsDevelopment())
    {
        var projectDir = FindWebProjectDirectory(AppContext.BaseDirectory);
        if (!string.IsNullOrWhiteSpace(projectDir))
        {
            baseDbDir = projectDir;
        }
    }

    var dbConnection = NormalizeSqliteConnectionString(defaultConnStr, baseDbDir);
    var hangfireConnection = NormalizeSqliteConnectionString(hangfireConnStr, baseDbDir);
    builder.Services.AddSingleton(new HandoffDatabaseConnections(dbConnection, hangfireConnection));

    if (showcaseOverlayProvider.IsShowcaseEnabled)
    {
        var liveHostDirectories = new List<string>
        {
            AppContext.BaseDirectory,
            builder.Environment.ContentRootPath
        };
        var webProjectDir = FindWebProjectDirectory(AppContext.BaseDirectory);
        if (!string.IsNullOrWhiteSpace(webProjectDir))
        {
            liveHostDirectories.Add(webProjectDir);
        }

        ShowcaseLiveDatabaseGuard.EnsureNotLiveDatabase(dbConnection, hangfireConnection, liveHostDirectories);
    }

    EnsureSqliteDirectoryExists(dbConnection);
    EnsureSqliteDirectoryExists(hangfireConnection);

    // Pre-Build Handoff Swap: apply any staged nightcodeforge.db snapshot before EF/Hangfire open SQLite.
    // Bypassed automatically when Showcase Mode is active.
    var pendingHandoffMarker = await HandoffStartupCoordinator.ApplyPendingFileSwapIfPresentAsync(
        builder.Environment.ContentRootPath,
        dbConnection,
        hangfireConnection,
        showcaseOverlayProvider.IsShowcaseEnabled,
        bootstrapLoggerFactory.CreateLogger("NightCodeForge.Handoff.Startup"));

    // The LLM provider is fixed at startup (changing it requires a restart): each provider has dedicated implementations.
    var llmProviderSection = builder.Configuration.GetSection(NightCodeForge.Agents.Inference.LlmProviderOptions.SectionName);
    var startupLlmOptions = llmProviderSection.Get<NightCodeForge.Agents.Inference.LlmProviderOptions>()
        ?? new NightCodeForge.Agents.Inference.LlmProviderOptions();
    var llmProviderType = startupLlmOptions.ProviderType;
    var llmInferenceWorkerCount = startupLlmOptions.MaxConcurrentInferenceTasks;
    var securitySection = builder.Configuration.GetSection(SecurityOptions.SectionName);
    builder.Services.Configure<SecurityOptions>(securitySection);
    var operationsControlSection = builder.Configuration.GetSection(NightCodeForge.Core.Services.OperationsControlOptions.SectionName);
    builder.Services.Configure<NightCodeForge.Core.Services.OperationsControlOptions>(operationsControlSection);
    builder.Services.AddSingleton<NightCodeForge.Core.Showcase.IShowcaseOverlayProvider>(showcaseOverlayProvider);
    // Register Data Protection, Pmad.LocalApi security/cookie/key auth, and policies BEFORE
    // AddNightCodeForgeCoreAndInfrastructure so TryAddSingleton<IApiKeyStore> does not shadow DefaultKeyScopes.
    builder.Services.AddNightCodeForgeWebAuth(
        builder.Environment.ContentRootPath,
        showcaseOverlayProvider.IsShowcaseEnabled,
        bootstrapLoggerFactory.CreateLogger("NightCodeForge.Auth.Startup"));
    builder.Services.AddNightCodeForgeCoreAndInfrastructure(dbConnection);
    builder.Services.Configure<NightCodeForge.Agents.Inference.LlmProviderOptions>(llmProviderSection);
    builder.Services.Configure<NightCodeForge.Infrastructure.Inference.LlmEndpointOptions>(llmProviderSection);
    builder.Services.Configure<NightCodeForge.Core.Resilience.RetryPolicyOptions>(builder.Configuration.GetSection(NightCodeForge.Core.Resilience.RetryPolicyOptions.SectionName));
    builder.Services.Configure<NightCodeForge.Core.Resilience.LlmRetryPolicyOptions>(builder.Configuration.GetSection(NightCodeForge.Core.Resilience.LlmRetryPolicyOptions.SectionName));
    builder.Services.AddNightCodeForgeInference(llmProviderType);
    builder.Services.AddNightCodeForgeAgents(llmProviderType);
    builder.Services.AddNightCodeForgeHangfire(hangfireConnection);
    if (!showcaseOverlayProvider.IsShowcaseEnabled)
    {
        builder.Services.AddNightCodeForgeHangfireServers(llmInferenceWorkerCount);
    }

    // Configure host shutdown timeout to give background services adequate time for graceful shutdown
    builder.Services.Configure<HostOptions>(options =>
    {
        options.ShutdownTimeout = HangfireConfigurationExtensions.DefaultHostShutdownTimeout;
    });

    // Tailscale: private remote access via `tailscale serve`, plus forwarded headers for requests coming through the local proxy.
    builder.Services.Configure<TailscaleOptions>(builder.Configuration.GetSection(TailscaleOptions.SectionName));
    if (showcaseOverlayProvider.IsShowcaseEnabled)
    {
        builder.Services.AddSingleton<ITailscaleConfigurationWriter, ShowcaseTailscaleConfigurationWriter>();
        builder.Services.AddSingleton<ITailscaleServeService, ShowcaseTailscaleServeService>();
    }
    else
    {
        builder.Services.AddSingleton<ITailscaleConfigurationWriter, TailscaleConfigurationWriter>();
        builder.Services.AddSingleton<TailscaleServeHostedService>();
        builder.Services.AddSingleton<ITailscaleServeService>(sp => sp.GetRequiredService<TailscaleServeHostedService>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<TailscaleServeHostedService>());
    }
    // The only proxy is the local Tailscale daemon; trust forwarded headers from loopback only.
    builder.Services.Configure<ForwardedHeadersOptions>(ForwardedHeadersConfiguration.ApplyLoopbackTrust);

    // Register SignalR Telemetry Hub & Streaming Infrastructure
    builder.Services.AddSignalR();
    builder.Services.AddNightCodeForgeSignalRBridge();
    builder.Services.AddScoped<OrchestratorHubClientConnection>();
    builder.Services.AddScoped<IWebNotificationService, WebNotificationService>();
    builder.Services.AddScoped<NightCodeForge.Core.Memory.IWorkspaceMemoryService, NightCodeForge.Core.Memory.WorkspaceMemoryService>();
    builder.Services.AddScoped<MemoryUpdateTracker>();
    builder.Services.AddScoped<WebNotificationService>(sp => (WebNotificationService)sp.GetRequiredService<IWebNotificationService>());

    if (showcaseOverlayProvider.IsShowcaseEnabled)
    {
        builder.Services.AddNightCodeForgeShowcaseInfrastructure(showcaseOverlayProvider);
        builder.Services.RemoveAll<NightCodeForge.Core.Overwatch.IQueueControlService>();
        builder.Services.AddScoped<NightCodeForge.Core.Overwatch.IQueueControlService, ShowcaseQueueControlService>();
        builder.Services.RemoveAll<IDevQueueService>();
        builder.Services.AddScoped<IDevQueueService, ShowcaseDevQueueService>();
        builder.Services.RemoveAll<ITaskDiskSyncCoordinator>();
        builder.Services.AddScoped<ITaskDiskSyncCoordinator, ShowcaseTaskDiskSyncCoordinator>();
        builder.Services.RemoveAll<IGitSyncService>();
        builder.Services.AddScoped<IGitSyncService, ShowcaseGitSyncService>();
        builder.Services.AddScoped<IShowcaseTelemetryHydrator, ShowcaseTelemetryHydrator>();
    }

    var app = builder.Build();
    appLogger = app.Logger;

    app.Logger.LogInformation(
        "User configuration status: {Status} (Path: {Path})",
        userConfigStatus,
        HostConfigurationSources.GetFullPath(builder.Environment.ContentRootPath));

    LegacyPlaintextSecretDetector.DetectAndWarnConfigurationSecrets(builder.Configuration, app.Logger);

    // Ensure default companion API key file (<ContentRoot>/config/default-key.dat) exists at startup (skipped in showcase mode).
    if (!showcaseOverlayProvider.IsShowcaseEnabled)
    {
        app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
    }

    // Run startup DB initialization, recovery, crash reconciliation, and start markdown watchers
    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<NightCodeForge.Infrastructure.Data.AppDbContext>();
        if (!showcaseOverlayProvider.IsShowcaseEnabled && pendingHandoffMarker != null)
        {
            await HandoffStartupCoordinator.FinalizePendingImportAfterBuildAsync(
                builder.Environment.ContentRootPath,
                pendingHandoffMarker,
                dbContext,
                scope.ServiceProvider.GetRequiredService<IMachineBindingsStore>(),
                scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.IWorkspacePathResolver>(),
                scope.ServiceProvider.GetRequiredService<IInstanceOwnershipStore>(),
                app.Logger);
        }
        else
        {
            await dbContext.EnsureDatabaseCreatedAndWalAsync();
        }

        var operationsControl = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.IOperationsControlService>();
        await operationsControl.InitializeAsync();

        var globalOptSettings = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.IGlobalOptimizationSettingsService>();
        await globalOptSettings.LoadFlagsAsync();

        var webSearchSettings = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.IWebSearchSettingsService>();
        await webSearchSettings.LoadSettingsAsync();

        var securitySettings = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.ISecuritySettingsService>();
        await securitySettings.LoadSettingsAsync();

        if (showcaseOverlayProvider.IsShowcaseEnabled)
        {
            app.Logger.LogInformation(
                "Frozen Showcase Host Mode active (Directory: {Directory}, Overlay: {Overlay}). Skipping startup recovery, disk sync, GitHub sync, and Hangfire workers.",
                showcaseOverlayProvider.ShowcaseDirectory ?? "(none)",
                showcaseOverlayProvider.OverlayPath ?? "(none)");

            var hydrator = scope.ServiceProvider.GetRequiredService<IShowcaseTelemetryHydrator>();
            await hydrator.HydrateAsync();
        }
        else if (scope.ServiceProvider.GetRequiredService<IInstanceOwnershipStore>().IsStandby)
        {
            app.Logger.LogInformation(
                "Instance ownership is Standby; skipping startup recovery, inference queue reordering, disk sync, recurring jobs, and Hangfire processing servers.");
        }
        else
        {
            var configSeed = builder.Configuration[NightCodeForge.Infrastructure.Data.AppDbContext.WorkspaceIdSeedEnvironmentVariable]
                ?? builder.Configuration["WorkspaceIdSeed"];
            if (int.TryParse(configSeed, out var nextWsId) && nextWsId > 1)
            {
                await dbContext.SeedWorkspaceIdSequenceAsync(nextWsId);
            }

            var llmOptions = builder.Configuration.GetSection(NightCodeForge.Agents.Inference.LlmProviderOptions.SectionName)
                .Get<NightCodeForge.Agents.Inference.LlmProviderOptions>() ?? new NightCodeForge.Agents.Inference.LlmProviderOptions();

            var warmedModels = await LlmStartupWarmupCoordinator.WarmupCatalogAndResolveDefaultsAsync(
                scope.ServiceProvider,
                llmOptions,
                scope.ServiceProvider.GetRequiredService<ILogger<Program>>());

            await dbContext.EnsureDefaultGlobalAgentProfilesAsync(llmOptions);
            var profileReconciler = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.IAgentProfileProviderReconciliationService>();
            await profileReconciler.ReconcileAsync(new NightCodeForge.Core.Interfaces.AgentProfileReconciliationRequest(
                TargetOptions: llmOptions,
                Mode: NightCodeForge.Core.Interfaces.AgentProfileReconciliationMode.Startup,
                KnownAvailableModels: warmedModels));
            await dbContext.EnsureDefaultWorkflowsAsync();

            var gitPreflight = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Interfaces.IGitWorkspaceManager>();
            await gitPreflight.ValidateGitVersionAsync();

            var recoveryService = scope.ServiceProvider.GetRequiredService<IStartupRecoveryService>();
            await recoveryService.ReconcileWorkspacesAsync();

            var devQueueService = scope.ServiceProvider.GetRequiredService<IDevQueueService>();
            try
            {
                await devQueueService.ReorderInferenceQueueByPriorityAsync();
            }
            catch (AggregateException ex)
            {
                app.Logger.LogError(ex, "Failed to reorder and migrate inference queues during startup: {Message}", ex.Message);
                throw;
            }

            var workspaceRepo = scope.ServiceProvider.GetRequiredService<NightCodeForge.Core.Repositories.IWorkspaceRepository>();
            var markdownSync = scope.ServiceProvider.GetRequiredService<ITaskMarkdownSyncService>();
            var workspaces = await workspaceRepo.GetAllAsync();
            await TaskDiskSyncCoordinator.SynchronizeWorkspacesOnStartupAsync(workspaces, app.Services, markdownSync, app.Logger);
            var recurringJobManager = scope.ServiceProvider.GetRequiredService<Hangfire.IRecurringJobManager>();
            await NightCodeForge.Infrastructure.GitHub.GitHubIssueSyncService.SynchronizeAllRecurringJobsAsync(recurringJobManager, workspaces);
            await NightCodeForge.Infrastructure.GitHub.GitHubTaskMirrorService.SynchronizeAllPrMergeRecurringJobsAsync(recurringJobManager, workspaces);
            IdeationDraftPruningService.RegisterRecurringJob(recurringJobManager);
            RuntimeOrphanTaskReconciliationService.RegisterRecurringJob(recurringJobManager);
        }
    }

    // Configure the HTTP request pipeline.
    app.UseForwardedHeaders();
    if (!app.Environment.IsDevelopment())
    {
        // ApiJsonExceptionHandler intercepts /api/* exceptions and returns JSON 500;
        // non-API routes preserve /Error re-execution with HTTP 500 and IExceptionHandlerFeature.
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
        app.UseHsts();
    }
    else
    {
        app.UseWhen(
            static context => ApiAuthorizationMiddlewareResultHandler.IsApiRequest(context.Request.Path),
            static apiApp => apiApp.UseExceptionHandler("/Error", createScopeForErrors: true));
    }
    app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
    // Disable IStatusCodePagesFeature AFTER UseStatusCodePagesWithReExecute creates it,
    // preventing HTML re-execution for /api/* 401/403/404/405/500 responses.
    app.Use(static async (context, next) =>
    {
        if (ApiAuthorizationMiddlewareResultHandler.IsApiRequest(context.Request.Path))
        {
            var statusCodePagesFeature = context.Features.Get<IStatusCodePagesFeature>();
            if (statusCodePagesFeature is not null)
            {
                statusCodePagesFeature.Enabled = false;
            }
        }

        await next(context);
    });
    app.UseControlPlaneJsonStatusCodes();
    if (HttpsRedirectionConfiguration.ShouldEnableHttpsRedirection(builder.Configuration))
    {
        app.UseHttpsRedirection();
    }

    app.UseContentSecurityPolicy();

    app.UseAuthentication();
    if (!showcaseOverlayProvider.IsShowcaseEnabled)
    {
        app.UseMiddleware<LoopbackBypassMiddleware>();
    }
    app.UseAuthorization();
    app.UseAntiforgery();

    app.MapStaticAssets();
    app.MapLocalApiOtpExchange(AuthEndpoints.OtpExchangePath, options =>
    {
        options.FailureRedirectPath = $"{AuthEndpoints.LoginPagePath}?error={AuthEndpoints.ErrorInvalidOtp}";
    });
    app.MapAuthEndpoints();
    app.MapHub<NightCodeForge.Infrastructure.Hubs.OrchestratorHub>("/hubs/orchestrator")
        .RequireAuthorization(AuthPolicyNames.OrchestratorHub);
    app.MapCompanionEndpoints();
    app.MapHandoffEndpoints();
    app.MapControlPlaneEndpoints();

    // Configure Hangfire Dashboard strictly for loopback requests with authenticated webui cookies.
    app.UseHangfireDashboard("/hangfire", new DashboardOptions
    {
        DashboardTitle = "NightCodeForge Dev-Queue Monitor",
        DarkModeEnabled = true,
        Authorization = new[] { new HangfireLocalRequestsOnlyAuthorizationFilter() }
    });

    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode()
        .RequireAuthorization();

    var appLifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    var server = app.Services.GetRequiredService<IServer>();
    var cancellationManager = app.Services.GetRequiredService<NightCodeForge.Core.Interfaces.ITaskCancellationManager>();
    lifecycleMonitor.AttachHostLifetime(appLifetime, server);
    appLifetime.ApplicationStopping.Register(() => cancellationManager.NotifyHostShuttingDown());

    app.Run();
    var exitCode = lifecycleMonitor.PlannedExitCode;
    if (exitCode != 0)
    {
        Environment.ExitCode = exitCode;
    }
    lifecycleMonitor.MarkRunCompleted();
    return exitCode;
}
catch (HostAbortedException)
{
    lifecycleMonitor.RecordHostAborted();
    throw;
}
catch (Exception ex) when (StartupExceptionClassifier.TryClassifyNonRecoverableStartupError(ex, out var fatalExitCode, out var diagnosticMessage))
{
    (appLogger ?? bootstrapLoggerFactory.CreateLogger<Program>()).LogCritical(
        ex,
        "{DiagnosticMessage} (ExitCode: {ExitCode})",
        diagnosticMessage,
        fatalExitCode);
    lifecycleMonitor.RecordFatalStartupOrHostException(ex, fatalExitCode);
    Environment.ExitCode = fatalExitCode;
    return fatalExitCode;
}
catch (Exception ex)
{
    lifecycleMonitor.RecordFatalStartupOrHostException(ex);
    throw;
}
finally
{
    lifecycleMonitor.Dispose();
    bootstrapLoggerFactory.Dispose();
    Log.CloseAndFlush();
}

static void EnsureSqliteDirectoryExists(string? connectionString)
{
    if (string.IsNullOrWhiteSpace(connectionString)) return;
    var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);
    foreach (var part in parts)
    {
        var trimmed = part.Trim();
        if (trimmed.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            var filePath = trimmed["Data Source=".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(filePath) && filePath != ":memory:")
            {
                var dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
            }
            break;
        }
    }
}

static string NormalizeSqliteConnectionString(string? connectionString, string baseDirectory)
{
    if (string.IsNullOrWhiteSpace(connectionString)) return connectionString ?? string.Empty;
    var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var modified = false;
    var hasKeyValue = parts.Any(p => p.Contains('='));
    var hasTimeout = parts.Any(p => p.StartsWith("Default Timeout=", StringComparison.OrdinalIgnoreCase));
    for (int i = 0; i < parts.Length; i++)
    {
        var trimmed = parts[i];
        if (trimmed.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            var filePath = trimmed["Data Source=".Length..].Trim();
            if (!string.IsNullOrWhiteSpace(filePath) && filePath != ":memory:" && !Path.IsPathRooted(filePath))
            {
                var fullPath = Path.Combine(baseDirectory, filePath);
                parts[i] = $"Data Source={fullPath}";
                modified = true;
            }
            break;
        }
    }
    if (hasKeyValue && !hasTimeout)
    {
        parts = parts.Append($"Default Timeout={NightCodeForge.Infrastructure.Data.AppDbContext.SqliteBusyTimeoutSeconds}").ToArray();
        modified = true;
    }
    return modified ? string.Join(";", parts) + ";" : connectionString;
}

static string? FindWebProjectDirectory(string baseDirectory)
{
    var current = new DirectoryInfo(baseDirectory);
    while (current != null)
    {
        if (File.Exists(Path.Combine(current.FullName, NcfConstants.WebCsprojFileName)))
        {
            return current.FullName;
        }
        current = current.Parent;
    }
    return null;
}

static bool HasExplicitContentRootOverride(string[] cliArgs)
{
    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_CONTENTROOT")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_CONTENTROOT")))
    {
        return true;
    }

    foreach (var arg in cliArgs)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            continue;
        }

        if (arg.Equals("--contentRoot", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("/contentRoot", StringComparison.OrdinalIgnoreCase) ||
            arg.StartsWith("--contentRoot=", StringComparison.OrdinalIgnoreCase) ||
            arg.StartsWith("/contentRoot=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }

    return false;
}


