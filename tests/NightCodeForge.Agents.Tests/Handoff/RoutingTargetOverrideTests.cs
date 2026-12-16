using System.Net;
using NightCodeForge.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Stages;

namespace NightCodeForge.Agents.Tests.Handoff;

public class RoutingTargetOverrideTests
{
    private sealed class MutableRoutingOverrideProvider : IMachineRoutingOverrideProvider
    {
        private MachineRoutingTargetOverride _current;

        public MutableRoutingOverrideProvider(MachineRoutingTargetOverride initial = MachineRoutingTargetOverride.None)
        {
            _current = initial;
        }

        public MachineRoutingTargetOverride CurrentOverride => _current;

        public event Action<MachineRoutingTargetOverride>? RoutingOverrideChanged;

        public void Set(MachineRoutingTargetOverride next)
        {
            _current = next;
            RoutingOverrideChanged?.Invoke(next);
        }
    }

    private sealed class InspectableRouterFactory : LlmChatClientFactoryBase
    {
        public List<(string Model, OllamaRoutingTarget Target, string? SessionId)> CreatedRawCalls { get; } = [];

        public InspectableRouterFactory(IMachineRoutingOverrideProvider routingOverrideProvider)
            : base(
                new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { Endpoint = "http://localhost:11434", ModelId = "qwen3:8b" }),
                NullLoggerFactory.Instance,
                new Mock<IOperationsTelemetryService>().Object,
                new Mock<IOperationsControlService>().Object,
                TimeProvider.System,
                Options.Create(new LlmRetryPolicyOptions()),
                new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly()),
                routingOverrideProvider)
        {
        }

        protected override IChatClient CreateRawChatClient(
            LlmProviderOptions options,
            string effectiveModel,
            OllamaRoutingTarget routingTarget,
            string? sessionId,
            SocketsHttpHandler socketsHandler)
        {
            CreatedRawCalls.Add((effectiveModel, routingTarget, sessionId));
            return new Mock<IChatClient>().Object;
        }
    }

    [Theory]
    [InlineData(OllamaRoutingTarget.Local, MachineRoutingTargetOverride.None, OllamaRoutingTarget.Local)]
    [InlineData(OllamaRoutingTarget.Remote, MachineRoutingTargetOverride.None, OllamaRoutingTarget.Remote)]
    [InlineData(OllamaRoutingTarget.Local, MachineRoutingTargetOverride.RemapLocalToRemote, OllamaRoutingTarget.Remote)]
    [InlineData(OllamaRoutingTarget.Auto, MachineRoutingTargetOverride.RemapLocalToRemote, OllamaRoutingTarget.Auto)]
    [InlineData(OllamaRoutingTarget.Cloud, MachineRoutingTargetOverride.RemapLocalToRemote, OllamaRoutingTarget.Cloud)]
    [InlineData(OllamaRoutingTarget.Local, MachineRoutingTargetOverride.ForceRemote, OllamaRoutingTarget.Remote)]
    [InlineData(OllamaRoutingTarget.Auto, MachineRoutingTargetOverride.ForceRemote, OllamaRoutingTarget.Remote)]
    [InlineData(OllamaRoutingTarget.Local, MachineRoutingTargetOverride.ForceAuto, OllamaRoutingTarget.Auto)]
    [InlineData(OllamaRoutingTarget.Remote, MachineRoutingTargetOverride.ForceAuto, OllamaRoutingTarget.Auto)]
    public void Resolver_AppliesOverridePolicyCorrectly(
        OllamaRoutingTarget profileTarget,
        MachineRoutingTargetOverride overridePolicy,
        OllamaRoutingTarget expected)
    {
        var actual = MachineRoutingOverrideResolver.Apply(profileTarget, overridePolicy);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Resolver_TryApplyToTargetString_ThrowsOnUndefinedOverridePolicy()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MachineRoutingOverrideResolver.TryApplyToTargetString("Local", (MachineRoutingTargetOverride)999));
    }

    [Fact]
    public void ChatClientFactory_AppliesOverrideAfterDifficultyResolution_AndInvalidatesCacheOnChange()
    {
        var provider = new MutableRoutingOverrideProvider(MachineRoutingTargetOverride.RemapLocalToRemote);
        using var factory = new InspectableRouterFactory(provider);

        var profile = new AgentProfile
        {
            Id = StandardStageIds.Implementation,
            ModelName = "coder-standard",
            RoutingTarget = OllamaRoutingTarget.Local,
            DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
            {
                [TaskDifficulty.Expert] = new DifficultyStageOverride
                {
                    ModelName = "coder-expert",
                    RoutingTarget = OllamaRoutingTarget.Local
                }
            }
        };

        var resolvedExpert = profile.ResolveForDifficulty(TaskDifficulty.Expert);
        var client1 = factory.CreateClient(resolvedExpert);
        var client2 = factory.CreateClient(resolvedExpert);

        Assert.Same(client1, client2);
        var call = Assert.Single(factory.CreatedRawCalls);
        Assert.Equal("coder-expert", call.Model);
        Assert.Equal(OllamaRoutingTarget.Remote, call.Target);
        // Persisted/domain profile object remains untouched
        Assert.Equal(OllamaRoutingTarget.Local, profile.RoutingTarget);
        Assert.Equal(OllamaRoutingTarget.Local, profile.DifficultyOverrides[TaskDifficulty.Expert].RoutingTarget);

        // Runtime change to ForceAuto must invalidate cache and build a new client under Auto
        provider.Set(MachineRoutingTargetOverride.ForceAuto);
        var client3 = factory.CreateClient(resolvedExpert);
        Assert.NotSame(client1, client3);
        Assert.Equal(2, factory.CreatedRawCalls.Count);
        Assert.Equal(OllamaRoutingTarget.Auto, factory.CreatedRawCalls[1].Target);
    }

    [Fact]
    public async Task DeterministicBuildStage_LookaheadPreload_AppliesMachineRoutingOverride()
    {
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Build succeeded", string.Empty, TimeSpan.FromMilliseconds(10)));
        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock.Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        ModelPreloadOptions? capturedPreload = null;
        var preloadMock = new Mock<ILlmModelPreloadService>();
        preloadMock.Setup(p => p.PreloadModelAsync(It.IsAny<string>(), It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<string, ModelPreloadOptions?, CancellationToken>((_, opts, _) => capturedPreload = opts)
            .ReturnsAsync((string m, ModelPreloadOptions? opts, CancellationToken _) => new ModelPreloadResult(true, m, opts?.Target));

        var wsRepo = new InMemoryWorkspaceRepository();
        wsRepo.SeedGlobalProfiles([
            new AgentProfile
            {
                Id = StandardStageIds.Implementation,
                ModelName = "qwen3:32b",
                RoutingTarget = OllamaRoutingTarget.Local
            }
        ]);

        var overrideProvider = new MutableRoutingOverrideProvider(MachineRoutingTargetOverride.RemapLocalToRemote);
        var stage = new DeterministicBuildStage(
            envProviderMock.Object,
            new Mock<IWorkspacePathResolver> { CallBase = true }.Object,
            preloadMock.Object,
            new SynchronousBackgroundTaskRunner(),
            NullLogger<DeterministicBuildStage>.Instance,
            wsRepo,
            null,
            overrideProvider);

        var ws = new Workspace { Id = 1, Name = "Repo", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" };
        var task = new ForgeTask { Id = 10, WorkspaceId = 1, CurrentStageId = StandardStageIds.Implementation };
        var pipeline = new WorkflowPipeline([
            stage,
            new StubAgenticStage(StandardStageIds.Implementation)
        ]);
        var ctx = new PipelineContext(task, ws)
        {
            Pipeline = pipeline,
            WorkingDirectory = Path.GetTempPath()
        };

        await stage.ExecuteAsync(ctx);

        Assert.NotNull(capturedPreload);
        Assert.Equal("Remote", capturedPreload!.Target);
    }

    [Fact]
    public async Task IdeationConversationCoordinator_WarmupPreload_AppliesOverrideAndUpdatesSignatureOnChange()
    {
        var preloads = new List<ModelPreloadOptions?>();
        var preloadMock = new Mock<ILlmModelPreloadService>();
        preloadMock.Setup(p => p.PreloadModelAsync(It.IsAny<string>(), It.IsAny<ModelPreloadOptions?>(), It.IsAny<CancellationToken>()))
            .Callback<string, ModelPreloadOptions?, CancellationToken>((_, opts, _) => preloads.Add(opts))
            .ReturnsAsync((string m, ModelPreloadOptions? opts, CancellationToken _) => new ModelPreloadResult(true, m, opts?.Target));

        var overrideProvider = new MutableRoutingOverrideProvider(MachineRoutingTargetOverride.RemapLocalToRemote);
        var syncRunner = new SynchronousBackgroundTaskRunner();
        await using var builder = new TestIdeationCoordinatorBuilder
        {
            PreloadService = preloadMock.Object,
            RoutingOverrideProvider = overrideProvider,
            BackgroundTaskRunner = syncRunner
        };

        var ws = await builder.WorkspaceRepository.CreateAsync(new Workspace
        {
            Id = 5,
            Name = "IdeationWs",
            RepositoryPath = Path.GetTempPath(),
            DefaultBaseBranch = "main",
            AgentProfiles =
            [
                new AgentProfile
                {
                    Id = StandardStageIds.Ideation,
                    WorkspaceId = 5,
                    ModelName = "arch-local",
                    RoutingTarget = OllamaRoutingTarget.Local,
                    PermittedTools = DefaultAgentTools.Ideation
                }
            ]
        });

        var coordinator = builder.Build();
        var handle = await coordinator.GetOrCreateActiveConversationAsync(ws.Id);
        await coordinator.WarmupSessionAsync(ws.Id, handle.Conversation.Id);

        Assert.NotEmpty(preloads);
        Assert.Equal("Remote", preloads[^1]!.Target);

        // Changing override at runtime changes preload signature and triggers a fresh preload under Auto
        overrideProvider.Set(MachineRoutingTargetOverride.ForceAuto);
        await coordinator.WarmupSessionAsync(ws.Id, handle.Conversation.Id);

        Assert.Null(preloads[^1]!.Target);
    }

    private sealed class SynchronousBackgroundTaskRunner : IBackgroundTaskRunner
    {
        public void RunTracked(Func<CancellationToken, Task> work, string description, CancellationToken cancellationToken = default)
        {
            work(cancellationToken).GetAwaiter().GetResult();
        }

        public void RunTracked(Func<Task> work, string description)
        {
            work().GetAwaiter().GetResult();
        }

        public Task WaitAllAsync(TimeSpan timeout) => Task.CompletedTask;
    }

    private sealed class StubAgenticStage : IWorkflowStage
    {
        public StubAgenticStage(string stageId) => StageId = stageId;
        public string StageId { get; }
        public string DisplayName => StageId;
        public WorkflowStageKind Kind => WorkflowStageKind.Agentic;
        public StageQueueTier QueueTier { get; set; } = StageQueueTier.Implementation;
        public Task<StageExecutionResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(StageExecutionResult.Success());
    }
}
