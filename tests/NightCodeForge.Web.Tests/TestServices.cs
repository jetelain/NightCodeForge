using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tests.Fixtures;
using Pmad.Markitdown;

namespace NightCodeForge.Web.Tests;

public static class TestServices
{
    public static ToastService CreateToastService() =>
        new(new BackgroundTaskRunner(NullLogger<BackgroundTaskRunner>.Instance));

    public static IGatewayReadinessUiService CreateGatewayReadinessUiService(GatewayReadinessWarning? warning = null)
    {
        var mock = new Mock<IGatewayReadinessUiService>();
        mock.Setup(s => s.CheckReadinessAsync(It.IsAny<CancellationToken>())).ReturnsAsync(warning);
        return mock.Object;
    }

    public static IOperationsControlService CreateOperationsControlService(bool isPaused = false)
    {
        var mock = new Mock<IOperationsControlService>();
        mock.Setup(m => m.IsPaused).Returns(isPaused);
        mock.Setup(m => m.ReclaimStatus).Returns(NightCodeForge.Core.Domain.OperationsReclaimStatus.Idle);
        mock.Setup(m => m.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
        return mock.Object;
    }

    public static void AddDefaultWebUiServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        services.TryAddSingleton<IWorkflowRepository>(new InMemoryWorkflowRepository());
        services.TryAddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        services.TryAddSingleton<ITaskDependencyStore>(new InMemoryTaskDependencyStore());
        services.TryAddSingleton<IIdeationConversationCoordinator>(sp =>
            new MockIdeationConversationCoordinator(sp.GetRequiredService<ITaskRepository>()));
        services.TryAddSingleton<ITaskAttachmentRepository>(sp =>
            new InMemoryTaskAttachmentRepository(sp.GetRequiredService<ITaskRepository>()));
        services.TryAddSingleton<ITaskMarkdownSyncService>(new MockTaskMarkdownSyncService());
        services.TryAddSingleton<ITaskJobQueue>(new Mock<ITaskJobQueue>().Object);
        services.TryAddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        services.TryAddSingleton<IGitWorkspaceManager>(new Mock<IGitWorkspaceManager>().Object);
        services.TryAddSingleton<IGitHubTaskMirrorService>(new Mock<IGitHubTaskMirrorService>().Object);
        services.TryAddSingleton<IGitHubPullRequestDeliveryService>(new Mock<IGitHubPullRequestDeliveryService>().Object);
        services.TryAddSingleton<IOptions<SecurityOptions>>(Options.Create(new SecurityOptions { AirGappedMode = false }));
        services.TryAddSingleton<ISecuritySettingsService, InMemorySecuritySettingsService>();
        services.TryAddSingleton<ILlmModelCatalogService>(_ =>
        {
            var mock = new Mock<ILlmModelCatalogService>();
            mock.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<AvailableModelInfo>());
            return mock.Object;
        });
        services.TryAddSingleton<IApiKeySecretStore, FakeApiKeySecretStore>();
        services.TryAddSingleton<IApiKeySettingsUiService, ApiKeySettingsUiService>();
        services.TryAddSingleton<IWorkspacePathResolver>(_ =>
        {
            var mock = new Mock<IWorkspacePathResolver>();
            mock.Setup(p => p.GetAttachmentsPath(It.IsAny<int>()))
                .Returns<int>(id => Path.Combine(Path.GetTempPath(), $"ncf-test-wks-{id}", "attachments"));
            mock.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
            return mock.Object;
        });
        services.TryAddSingleton<IAttachmentIntakeService>(sp => new AttachmentIntakeService(
            sp.GetRequiredService<ITaskAttachmentRepository>(),
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<IWorkspacePathResolver>(),
            new Mock<IProcessRunner>().Object,
            new Markitdown(new MarkitdownOptions { IncludeTitle = true, CleanHtml = true, FilterHiddenText = true }),
            NullLogger<AttachmentIntakeService>.Instance));
        services.TryAddSingleton<IVisionCapabilityUiService>(_ =>
        {
            var mock = new Mock<IVisionCapabilityUiService>();
            mock.Setup(v => v.EvaluateModelVisionAsync(It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? model, bool acp, CancellationToken _) => new VisionCapabilityStatus(true, model ?? "test-vision", acp, null));
            mock.Setup(v => v.EvaluateWorkspaceStageVisionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<TaskDifficulty?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int _, string _, TaskDifficulty? _, string? ov, CancellationToken _) => new VisionCapabilityStatus(true, ov ?? "test-vision", false, null));
            mock.Setup(v => v.EvaluateWorkspaceTaskVisionAsync(It.IsAny<int>(), It.IsAny<TaskDifficulty>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionCapabilityStatus(true, "test-vision", false, null));
            return mock.Object;
        });
        services.TryAddSingleton<IWorkspaceLockProvider, WorkspaceLockProvider>();
        services.TryAddSingleton<IAttachmentUiService>(sp => new AttachmentUiService(
            sp.GetRequiredService<IAttachmentIntakeService>(),
            sp.GetRequiredService<ITaskAttachmentRepository>(),
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<IWorkspacePathResolver>(),
            sp.GetRequiredService<IIdeationConversationCoordinator>(),
            sp.GetRequiredService<IVisionCapabilityUiService>(),
            sp.GetRequiredService<ITaskMarkdownSyncService>(),
            sp.GetRequiredService<IWorkspaceLockProvider>(),
            NullLogger<AttachmentUiService>.Instance));
        services.TryAddSingleton<ICompanionTriageDraftStore>(_ => new CompanionTriageDraftStore(TimeProvider.System));
        services.TryAddSingleton<IdeationRefinementService>(sp => new IdeationRefinementService(sp.GetRequiredService<ITaskRepository>()));
        services.TryAddSingleton<IBacklogMergeModeValidator>(sp => new BacklogMergeModeValidator(
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<IGitHubPullRequestDeliveryService>(),
            sp.GetRequiredService<IOptions<SecurityOptions>>()));
        services.TryAddSingleton<IIdeationProposalService>(sp => new IdeationProposalService(
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IWorkflowRepository>(),
            sp.GetRequiredService<ITaskAttachmentRepository>(),
            sp.GetRequiredService<ITaskDependencyStore>(),
            sp.GetRequiredService<ITaskMarkdownSyncService>(),
            sp.GetRequiredService<IGitHubTaskMirrorService>(),
            sp.GetRequiredService<IBacklogMergeModeValidator>(),
            sp.GetRequiredService<ITaskOrchestrator>(),
            sp.GetRequiredService<IIdeationConversationCoordinator>(),
            NullLogger<IdeationProposalService>.Instance));
        services.TryAddSingleton<WorkspaceStateService>();
        services.TryAddSingleton<IIdeationBacklogService>(sp => new IdeationBacklogService(
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IWorkflowRepository>(),
            sp.GetRequiredService<ITaskDependencyStore>(),
            sp.GetRequiredService<ITaskMarkdownSyncService>(),
            sp.GetRequiredService<IIdeationConversationCoordinator>(),
            sp.GetRequiredService<WorkspaceStateService>(),
            TimeProvider.System,
            NullLogger<IdeationBacklogService>.Instance));
        services.TryAddSingleton<IdeationSessionState>(sp => new IdeationSessionState(
            sp.GetRequiredService<IIdeationConversationCoordinator>(),
            sp.GetRequiredService<IIdeationProposalService>(),
            sp.GetRequiredService<IdeationRefinementService>(),
            sp.GetRequiredService<ICompanionTriageDraftStore>(),
            sp.GetRequiredService<IAttachmentUiService>(),
            sp.GetRequiredService<ILlmModelCatalogService>(),
            NullLogger<IdeationSessionState>.Instance));
        services.TryAddSingleton<IAcpHarnessCatalogService>(_ =>
        {
            var mock = new Mock<IAcpHarnessCatalogService>();
            var defaultStatus = new AcpCatalogProviderStatus(
                KnownAcpCatalogIds.Antigravity,
                AcpHarnessCatalogService.AntigravityDisplayName,
                IsInstalled: true,
                IsAuthenticated: true,
                DetectedExecutablePath: "~/.local/bin/agy",
                ExecutionTargetDescription: "WSL2 (Ubuntu) + Container Bind-Mount",
                ServerVersion: "1.5.3",
                AccountTierName: "Google AI Ultra",
                DiagnosticMessage: null,
                AvailableModels: AcpHarnessCatalogService.DefaultAntigravityModels);
            mock.Setup(s => s.GetCatalogStatusAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync([defaultStatus]);
            mock.Setup(s => s.ProbeProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(defaultStatus);
            return mock.Object;
        });
        services.TryAddSingleton<WorkspaceStateService>();
        services.TryAddSingleton(TestHubConnectionHelper.Create());
        services.TryAddSingleton<MemoryUpdateTracker>();
        services.TryAddSingleton<NightCodeForge.Core.Memory.IWorkspaceMemoryService>(_ =>
        {
            var memoryService = new Mock<NightCodeForge.Core.Memory.IWorkspaceMemoryService>();
            memoryService.Setup(m => m.ListAsync(It.IsAny<int>(), It.IsAny<NightCodeForge.Core.Memory.AgentMemoryScope>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            return memoryService.Object;
        });
        services.TryAddSingleton(_ => WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
        services.TryAddSingleton<IWorkspaceTemplateService>(new Mock<IWorkspaceTemplateService>().Object);
        services.TryAddSingleton<IWorkspaceTemplateUiService>(_ =>
        {
            var mock = new Mock<IWorkspaceTemplateUiService>();
            mock.Setup(s => s.GetTemplates()).Returns(Array.Empty<WorkspaceTemplateDefinition>());
            mock.Setup(s => s.GetRemotePublishAvailabilityAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RemotePublishAvailability(false, null, null, null));
            return mock.Object;
        });
        services.TryAddSingleton<IGitRepositoryBrowserService>(_ => new Mock<IGitRepositoryBrowserService>().Object);
        services.TryAddSingleton<ITaskFileResolverService>(sp => new TaskFileResolverService(
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IGitRepositoryBrowserService>(),
            sp.GetRequiredService<ITaskMarkdownSyncService>(),
            sp.GetRequiredService<IWorkspacePathResolver>(),
            NullLogger<TaskFileResolverService>.Instance));
        services.TryAddSingleton<ITaskDiffReader>(sp => new TaskDiffReader(
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<IGitWorkspaceManager>(),
            NullLogger<TaskDiffReader>.Instance));
        services.TryAddSingleton<ITaskReviewService>(sp => new TaskReviewService(
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<ITaskDiffReader>(),
            new TaskPullRequestService(
                sp.GetRequiredService<ITaskRepository>(),
                sp.GetRequiredService<IWorkspaceRepository>(),
                new WorkspaceLockProvider(),
                sp.GetRequiredService<IGitHubPullRequestDeliveryService>(),
                sp.GetRequiredService<ITaskMarkdownSyncService>(),
                NullLogger<TaskPullRequestService>.Instance),
            sp.GetRequiredService<ITaskOrchestrator>(),
            NullLogger<TaskReviewService>.Instance));
        services.TryAddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        services.TryAddSingleton<IHandoffHostRestartService>(_ => Mock.Of<IHandoffHostRestartService>());
        services.TryAddSingleton<IGatewayReadinessUiService>(_ => CreateGatewayReadinessUiService());
        services.TryAddSingleton<IAgentProfileProviderReconciliationService>(_ => Mock.Of<IAgentProfileProviderReconciliationService>());
        services.TryAddSingleton<IOptionsMonitor<NightCodeForge.Agents.Inference.LlmProviderOptions>>(sp =>
            new NightCodeForge.Core.Inference.StaticOptionsMonitor<NightCodeForge.Agents.Inference.LlmProviderOptions>(
                sp.GetService<IOptions<NightCodeForge.Agents.Inference.LlmProviderOptions>>()?.Value ?? new NightCodeForge.Agents.Inference.LlmProviderOptions()));
        services.TryAddSingleton<IHandoffWebService>(_ => new Mock<IHandoffWebService>().Object);
        services.TryAddSingleton<IHandoffReadinessChecklistService>(_ => new Mock<IHandoffReadinessChecklistService>().Object);
        services.TryAddSingleton<ISandboxCustomizationUiService>(_ => new Mock<ISandboxCustomizationUiService>().Object);
        services.TryAddSingleton<ITaskCreationUiService>(sp => new TaskCreationUiService(
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<IWorkflowRepository>(),
            sp.GetRequiredService<ITaskMarkdownSyncService>(),
            sp.GetRequiredService<IGitHubTaskMirrorService>(),
            sp.GetRequiredService<IGitHubPullRequestDeliveryService>(),
            sp.GetRequiredService<ITaskJobQueue>(),
            sp.GetRequiredService<ITaskAttachmentRepository>(),
            sp.GetRequiredService<IOptions<SecurityOptions>>(),
            NullLogger<TaskCreationUiService>.Instance));
        services.TryAddSingleton<ISyntaxHighlightingService, SimpleSyntaxHighlighter>();
        services.TryAddSingleton<ReviewViewedStateService>();
        services.TryAddSingleton<ICommandPaletteService>(sp => new CommandPaletteService(
            sp.GetRequiredService<WorkspaceStateService>(),
            sp.GetRequiredService<WorkerStateService>(),
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetService<IOperationsControlService>() ?? CreateOperationsControlService(),
            sp.GetRequiredService<IInstanceOwnershipStore>(),
            NullLogger<CommandPaletteService>.Instance));
    }

    public static IdeationSessionState CreateIdeationSessionState(
        IIdeationConversationCoordinator? coordinator = null,
        ITaskRepository? taskRepository = null,
        IWorkflowRepository? workflowRepository = null,
        ITaskAttachmentRepository? attachmentRepository = null,
        ITaskMarkdownSyncService? markdownSync = null,
        ICompanionTriageDraftStore? companionDraftStore = null,
        IAttachmentUiService? attachmentUiService = null,
        ITaskDependencyStore? dependencyStore = null,
        ITaskOrchestrator? taskOrchestrator = null,
        IBacklogMergeModeValidator? mergeModeValidator = null,
        IGitHubTaskMirrorService? gitHubTaskMirrorService = null,
        ILlmModelCatalogService? modelCatalogService = null)
    {
        var tasks = taskRepository ?? new InMemoryTaskRepository();
        var effectiveCoordinator = coordinator ?? new MockIdeationConversationCoordinator(tasks);
        var workflows = workflowRepository ?? new InMemoryWorkflowRepository();
        var attachments = attachmentRepository ?? new InMemoryTaskAttachmentRepository(tasks);
        var effectiveDepStore = dependencyStore ?? new InMemoryTaskDependencyStore();
        var effectiveOrchestrator = taskOrchestrator ?? new MockTaskOrchestrator();
        var effectiveMirror = gitHubTaskMirrorService ?? new Mock<IGitHubTaskMirrorService>().Object;
        var effectiveMergeValidator = mergeModeValidator ?? new BacklogMergeModeValidator(
            new InMemoryWorkspaceRepository(),
            new Mock<IGitHubPullRequestDeliveryService>().Object,
            Options.Create(new SecurityOptions { AirGappedMode = false }));
        var proposalService = new IdeationProposalService(
            tasks,
            workflows,
            attachments,
            effectiveDepStore,
            markdownSync ?? new MockTaskMarkdownSyncService(),
            effectiveMirror,
            effectiveMergeValidator,
            effectiveOrchestrator,
            effectiveCoordinator,
            NullLogger<IdeationProposalService>.Instance);

        var effectiveAttachmentUi = attachmentUiService;
        if (effectiveAttachmentUi == null)
        {
            var mock = new Mock<IAttachmentUiService>();
            mock.Setup(a => a.LoadWorkspaceAttachmentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<TaskAttachment>());
            mock.Setup(a => a.ResolveCitedAttachmentChipsAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<ConversationAttachmentChipViewModel>());
            mock.Setup(a => a.EvaluateIdeationVisionAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int _, string? ov, CancellationToken _) => new VisionCapabilityStatus(true, ov ?? "test-vision", false, null));
            mock.Setup(a => a.EvaluateTaskVisionAsync(It.IsAny<int>(), It.IsAny<TaskDifficulty>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VisionCapabilityStatus(true, "test-vision", false, null));
            effectiveAttachmentUi = mock.Object;
        }

        var effectiveModelCatalog = modelCatalogService ?? CreateEmptyModelCatalogService();
        return new IdeationSessionState(
            effectiveCoordinator,
            proposalService,
            new IdeationRefinementService(tasks),
            companionDraftStore ?? new CompanionTriageDraftStore(TimeProvider.System),
            effectiveAttachmentUi,
            effectiveModelCatalog,
            NullLogger<IdeationSessionState>.Instance);
    }

    public static ILlmModelCatalogService CreateEmptyModelCatalogService()
    {
        var mock = new Mock<ILlmModelCatalogService>();
        mock.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AvailableModelInfo>());
        return mock.Object;
    }
}

public sealed class InMemorySecuritySettingsService : ISecuritySettingsService
{
    private readonly object _lock = new();
    private SecuritySettings _global = new();
    private readonly Dictionary<int, SecuritySettings> _workspaceOverrides = new();
    private readonly Dictionary<int, SecurityAllowlistAdditions> _workspaceAllowlists = new();

    public event Action<int?, SecuritySettings>? OnSettingsChanged;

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
                   (_workspaceAllowlists.TryGetValue(workspaceId, out var a) && !a.IsEmpty);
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
        SecuritySastOptions? wsCopy = null;
        IReadOnlyCollection<string>? additionalRules = null;
        lock (_lock)
        {
            globalCopy = _global.Sast.Clone();
            if (workspaceId.HasValue && _workspaceOverrides.TryGetValue(workspaceId.Value, out var ws))
            {
                wsCopy = ws.Sast.Clone();
            }
            else if (workspaceId.HasValue &&
                     _workspaceAllowlists.TryGetValue(workspaceId.Value, out var additions) &&
                     additions.SastIgnoreRules.Count > 0)
            {
                additionalRules = new List<string>(additions.SastIgnoreRules);
            }
        }

        return SecuritySastOptionsResolver.Resolve(globalCopy, wsCopy, repoConfig, stageConfig, dataBag, constructorCommandOverride, additionalRules);
    }

    public Task<SecuritySettings> LoadSettingsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(GetSettings());

    public Task UpdateSettingsAsync(
        SecuritySettings settings,
        int? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ValidateWorkspaceId(workspaceId);
        var cloned = settings.Clone();
        SecuritySettingsValidator.ValidateOrThrow(cloned);

        lock (_lock)
        {
            if (workspaceId.HasValue)
            {
                _workspaceOverrides[workspaceId.Value] = cloned.Clone();
                _workspaceAllowlists.Remove(workspaceId.Value);
            }
            else
            {
                _global = cloned.Clone();
            }
        }

        OnSettingsChanged?.Invoke(workspaceId, cloned);
        return Task.CompletedTask;
    }

    public Task AddSastIgnoredRuleAsync(string ruleId, int? workspaceId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        return AddEntryAsync(ruleId.Trim(), s => s.Sast.IgnoreRules, a => a.SastIgnoreRules, workspaceId);
    }

    public Task AddWellKnownDomainAsync(string domain, int? workspaceId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        return AddEntryAsync(domain.Trim().ToLowerInvariant(), s => s.Guardrail.WellKnownSafeDomains, a => a.WellKnownSafeDomains, workspaceId);
    }

    public Task AddWellKnownPackageAsync(string packagePattern, int? workspaceId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePattern);
        return AddEntryAsync(packagePattern.Trim(), s => s.Guardrail.WellKnownSafePackages, a => a.WellKnownSafePackages, workspaceId);
    }

    public Task ResetToDefaultsAsync(int? workspaceId = null, CancellationToken cancellationToken = default)
    {
        ValidateWorkspaceId(workspaceId);
        SecuritySettings changed;
        lock (_lock)
        {
            if (workspaceId.HasValue)
            {
                _workspaceOverrides.Remove(workspaceId.Value);
                _workspaceAllowlists.Remove(workspaceId.Value);
                changed = _global.Clone();
            }
            else
            {
                _global = new SecuritySettings();
                changed = _global.Clone();
            }
        }

        OnSettingsChanged?.Invoke(workspaceId, changed);
        return Task.CompletedTask;
    }

    private Task AddEntryAsync(
        string value,
        Func<SecuritySettings, List<string>> selector,
        Func<SecurityAllowlistAdditions, List<string>> additionsSelector,
        int? workspaceId)
    {
        ValidateWorkspaceId(workspaceId);
        SecuritySettings? updated = null;
        lock (_lock)
        {
            var current = GetSettingsCoreLocked(workspaceId);
            var list = selector(current);
            if (!list.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                if (workspaceId.HasValue && !_workspaceOverrides.ContainsKey(workspaceId.Value))
                {
                    if (!_workspaceAllowlists.TryGetValue(workspaceId.Value, out var additions))
                    {
                        additions = new SecurityAllowlistAdditions();
                        _workspaceAllowlists[workspaceId.Value] = additions;
                    }

                    var addList = additionsSelector(additions);
                    if (!addList.Contains(value, StringComparer.OrdinalIgnoreCase))
                    {
                        addList.Add(value);
                    }
                    updated = GetSettingsCoreLocked(workspaceId);
                }
                else
                {
                    list.Add(value);
                    if (workspaceId.HasValue)
                    {
                        _workspaceOverrides[workspaceId.Value] = current.Clone();
                    }
                    else
                    {
                        _global = current.Clone();
                    }
                    updated = current.Clone();
                }
            }
        }

        if (updated != null)
        {
            OnSettingsChanged?.Invoke(workspaceId, updated);
        }

        return Task.CompletedTask;
    }

    private SecuritySettings GetSettingsCoreLocked(int? workspaceId)
    {
        if (workspaceId.HasValue && _workspaceOverrides.TryGetValue(workspaceId.Value, out var ws))
        {
            return ws.Clone();
        }

        var merged = _global.Clone();
        if (workspaceId.HasValue && _workspaceAllowlists.TryGetValue(workspaceId.Value, out var additions))
        {
            MergeDistinct(merged.Sast.IgnoreRules, additions.SastIgnoreRules);
            MergeDistinct(merged.Guardrail.WellKnownSafeDomains, additions.WellKnownSafeDomains);
            MergeDistinct(merged.Guardrail.WellKnownSafePackages, additions.WellKnownSafePackages);
        }

        return merged;
    }

    private static void MergeDistinct(List<string> target, IEnumerable<string> additions)
    {
        var existing = new HashSet<string>(target, StringComparer.OrdinalIgnoreCase);
        foreach (var item in additions)
        {
            if (!string.IsNullOrWhiteSpace(item) && existing.Add(item.Trim()))
            {
                target.Add(item.Trim());
            }
        }
    }

    private static void ValidateWorkspaceId(int? workspaceId)
    {
        if (workspaceId.HasValue && workspaceId.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workspaceId), "Workspace ID must be positive when specified.");
        }
    }
}
