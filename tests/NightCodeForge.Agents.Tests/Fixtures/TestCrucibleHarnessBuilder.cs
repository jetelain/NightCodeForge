namespace NightCodeForge.Agents.Tests.Fixtures;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Context;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Mcp;
using NightCodeForge.Agents.Optimizations;
using NightCodeForge.Agents.Skills;
using NightCodeForge.Agents.Streaming;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;

public class TestCrucibleHarnessBuilder
{
    public IWorkspacePathResolver PathResolver { get; set; } = new Mock<IWorkspacePathResolver>().Object;
    public ILlmChatClientFactory? ChatClientFactory { get; set; }
    public IChatClient? BaseChatClient { get; set; }
    public IExecutionEnvironmentProvider EnvProvider { get; set; } = new SingleExecutionEnvironmentProvider(new Mock<IExecutionEnvironment>().Object);
    public IMcpClientManager McpManager { get; set; } = CreateDefaultMcpManager();
    public IEditorConfigService EditorConfigService { get; set; } = new EditorConfigService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Agents.Tools.EditorConfig.EditorConfigService>.Instance);
    public IEditorConfigFileApplier EditorConfigFileApplier { get; set; } = new EditorConfigFileApplier();

    private static IMcpClientManager CreateDefaultMcpManager()
    {
        var mock = new Mock<IMcpClientManager>();
        mock.Setup(m => m.GetConfiguredServersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, McpServerDefinition>());
        return mock.Object;
    }
    public IWebSearchService WebSearchService { get; set; } = new Mock<IWebSearchService>().Object;
    public IWorkspaceSymbolService SymbolService { get; set; } = new Mock<IWorkspaceSymbolService>().Object;
    public IWorkspaceSkillsServiceFactory SkillsServiceFactory { get; set; } = new WorkspaceSkillsServiceFactory(new SkillsService(), new BundledSkillsProvider(), NullLogger<WorkspaceSkillsService>.Instance);
    public AgentsMdService AgentsMdService { get; set; } = new();
    public ISecretRedactor SecretRedactor { get; set; } = Core.Security.SecretRedactor.CreatePatternOnly();
    public IAgentActivityStreamer ActivityStreamer { get; set; } = new InMemoryAgentActivityStreamer(Core.Security.SecretRedactor.CreatePatternOnly());
    public SessionTranscriptService TranscriptService { get; set; } = new(Core.Security.SecretRedactor.CreatePatternOnly());
    public IGlobalOptimizationSettingsService GlobalOptimizationSettings { get; set; } = new Mock<IGlobalOptimizationSettingsService>().Object;
    public ITaskRepository TaskRepository { get; set; } = new InMemoryTaskRepository();
    public ITaskCancellationManager CancellationManager { get; set; } = new NightCodeForge.Core.Concurrency.TaskCancellationManager(NullLogger<NightCodeForge.Core.Concurrency.TaskCancellationManager>.Instance);
    public IOperationsControlService OperationsControlService { get; set; } = CreateDefaultOperationsControlService();
    public IBacklogPlanningContext BacklogContext { get; set; } = TestBacklogContext.CreateDefault();
    public ILlmGatewayService GatewayService { get; set; } = CreateDefaultGatewayService();
    public ILlmCapabilityResolver? CapabilityResolver { get; set; }
    public IOptionsMonitor<LlmProviderOptions> LlmOptions { get; set; } = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions());
    public IOptions<NightCodeForge.Core.Resilience.LlmRetryPolicyOptions> RetryOptions { get; set; } = Microsoft.Extensions.Options.Options.Create(new NightCodeForge.Core.Resilience.LlmRetryPolicyOptions
    {
        MaxRetries = 3,
        BaseDelay = TimeSpan.FromMilliseconds(1),
        MaxDelay = TimeSpan.FromMilliseconds(5),
        MaxRetryDuration = TimeSpan.FromSeconds(5)
    });
    public ILogger<CrucibleAgentHarness> Logger { get; set; } = NullLogger<CrucibleAgentHarness>.Instance;
    public ILogger<HarnessAgentFactory> HarnessAgentLogger { get; set; } = NullLogger<HarnessAgentFactory>.Instance;
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    private static IOperationsControlService CreateDefaultOperationsControlService()
    {
        var mock = new Mock<IOperationsControlService>();
        mock.Setup(m => m.IsPaused).Returns(false);
        mock.Setup(m => m.ReclaimStatus).Returns(OperationsReclaimStatus.Idle);
        return mock.Object;
    }

    private static ILlmGatewayService CreateDefaultGatewayService()
    {
        var mock = new Mock<ILlmGatewayService>();
        mock.Setup(m => m.ResolveContextWindowAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(131072);
        return mock.Object;
    }

    public CrucibleAgentHarness Build()
    {
        var factory = ChatClientFactory;
        if (factory == null)
        {
            var client = BaseChatClient ?? new Mock<IChatClient>().Object;
            factory = new TestSingleChatClientFactory(client);
        }

        var capabilityResolver = CapabilityResolver ?? new OllamaCapabilityResolver(LlmOptions, EmptyLlmContextWindowCache.Instance);

        var toolsetFactory = new CanonicalToolsetFactory(
            PathResolver,
            EnvProvider,
            EditorConfigService,
            EditorConfigFileApplier,
            WebSearchService,
            SkillsServiceFactory,
            McpManager,
            BacklogContext,
            NightCodeForge.Core.Workflow.Filtering.CliOutputFilterRegistry.Default,
            SecretRedactor);

        var workspaceContext = new AgentWorkspaceContextService(
            PathResolver,
            AgentsMdService,
            SymbolService,
            new Mock<ITaskMarkdownSyncService>().Object,
            BacklogContext,
            new TranscriptAnalysisService(),
            new NightCodeForge.Agents.Tests.Fixtures.NoopAgentMemoryTurnTracker(), NightCodeForge.Core.Execution.NoOpSandboxCustomizationResolver.Instance, NullLogger<AgentWorkspaceContextService>.Instance);

        var agentFactory = new HarnessAgentFactory(
            factory,
            GatewayService,
            capabilityResolver,
            GlobalOptimizationSettings,
            LlmOptions,
            HarnessAgentLogger);

        var coordinator = new CrucibleConversationCoordinator(
            TaskRepository,
            TranscriptService,
            GatewayService,
            NullLogger<CrucibleConversationCoordinator>.Instance);

        return new CrucibleAgentHarness(
            toolsetFactory,
            workspaceContext,
            agentFactory,
            coordinator,
            ActivityStreamer,
            CancellationManager,
            OperationsControlService,
            RetryOptions,
            Logger,
            TimeProvider);
    }
    public class TestSingleChatClientFactory : ILlmChatClientFactory
    {
        private readonly IChatClient _client;
        public TestSingleChatClientFactory(IChatClient client) => _client = client;
        public IChatClient CreateClient(string? modelId = null) => _client;
        public IChatClient CreateClient(string? modelId, OllamaRoutingTarget routingTarget) => _client;
        public IChatClient CreateClient(AgentProfile? profile) => _client;
        public IChatClient CreateClient(AgentProfile? profile, string? sessionId) => _client;
        public IChatClient CreateClient(string? modelId, OllamaRoutingTarget routingTarget, string? sessionId) => _client;
    }
}
