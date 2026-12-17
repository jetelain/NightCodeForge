using Microsoft.Agents.AI;
using NightCodeForge.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public class CrucibleConversationCoordinatorLifecycleTests
{
    private readonly InMemoryTaskRepository _repository = new();
    private readonly Mock<ILlmGatewayService> _mockGateway = new();
    private readonly SessionTranscriptService _transcriptService = new(SecretRedactor.CreatePatternOnly());

    private CrucibleConversationCoordinator CreateCoordinator() =>
        new(_repository, _transcriptService, _mockGateway.Object, NullLogger<CrucibleConversationCoordinator>.Instance);

    private static AgentSessionContext CreateContext(int taskId = 42, string stageId = "stage-1", string? workspacePath = null)
    {
        var task = new ForgeTask { Id = taskId, Title = "Test Task" };
        var profile = new AgentProfile
        {
            Id = "test-profile",
            Name = "Test Profile",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen2.5-coder:32b"
        };
        return new AgentSessionContext
        {
            ForgeTask = task,
            StageId = stageId,
            Profile = profile,
            Workspace = workspacePath != null ? new Workspace { Id = 1, Name = "Test WS", RepositoryPath = workspacePath } : null,
            WorkspacePath = workspacePath ?? string.Empty
        };
    }

    [Fact]
    public async Task BeginAsync_CapturesBaselineSnapshotForDerivedStageSessionId()
    {
        var context = CreateContext(taskId: 10, stageId: "implementation");
        var expectedSessionId = LlmSessionIds.ForStage(10, "implementation");

        var baselineUsage = new RouterSessionUsage(
            SessionId: expectedSessionId,
            Requests: 3,
            InputTokens: 1200,
            CachedInputTokens: 800,
            OutputTokens: 300,
            ElapsedMs: 2500.0,
            LastSeenAt: DateTimeOffset.UtcNow,
            CloudValue: 0.05,
            ElectricityCost: 0.002,
            Savings: 0.048,
            ActualCloudCost: 0.0,
            Cost: 0.002,
            Currency: "$",
            PerTarget: null);

        _mockGateway.Setup(g => g.GetSessionUsageBaselineAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(baselineUsage);

        var coordinator = CreateCoordinator();
        var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);

        Assert.Equal(expectedSessionId, state.SessionId);
        Assert.NotNull(state.BaselineUsage);
        Assert.Equal(1200, state.BaselineUsage.InputTokens);
        _mockGateway.Verify(g => g.GetSessionUsageBaselineAsync(expectedSessionId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(AgentRunStatus.Completed)]
    [InlineData(AgentRunStatus.WaitingForHuman)]
    [InlineData(AgentRunStatus.Failed)]
    [InlineData(AgentRunStatus.Cancelled)]
    [InlineData(AgentRunStatus.Interrupted)]
    public async Task SaveTranscriptAsync_AcrossAllTerminationPaths_CapturesFinalUsageAccumulatesCostAndReleasesAffinity(
        AgentRunStatus status)
    {
        var context = CreateContext(taskId: 15, stageId: "review");
        var expectedSessionId = LlmSessionIds.ForStage(15, "review");

        var baselineUsage = new RouterSessionUsage(
            SessionId: expectedSessionId,
            Requests: 2,
            InputTokens: 1000,
            CachedInputTokens: 600,
            OutputTokens: 200,
            ElapsedMs: 1500.0,
            LastSeenAt: DateTimeOffset.UtcNow.AddMinutes(-2),
            CloudValue: 0.04,
            ElectricityCost: 0.002,
            Savings: 0.038,
            ActualCloudCost: 0.0,
            Cost: 0.002,
            Currency: "$",
            PerTarget: null);

        var finalUsage = new RouterSessionUsage(
            SessionId: expectedSessionId,
            Requests: 5,
            InputTokens: 2500,
            CachedInputTokens: 1600,
            OutputTokens: 500,
            ElapsedMs: 4000.0,
            LastSeenAt: DateTimeOffset.UtcNow,
            CloudValue: 0.10,
            ElectricityCost: 0.005,
            Savings: 0.095,
            ActualCloudCost: 0.001,
            Cost: 0.006,
            Currency: "$",
            PerTarget: null);

        _mockGateway.Setup(g => g.GetSessionUsageBaselineAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(baselineUsage);

        var coordinator = CreateCoordinator();
        var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);

        // When ending, final usage is returned
        _mockGateway.Setup(g => g.GetSessionUsageAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(finalUsage);
        _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var request = new CrucibleTranscriptRequest(
                Context: context,
                WorkspacePath: tempDir,
                ChatHistory: [],
                ElapsedMs: 2500,
                PromptTokens: 1500,
                CompletionTokens: 300,
                Status: status,
                Summary: "Finished stage run",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null);

            var transcriptName = await coordinator.SaveTranscriptAsync(state, request, CancellationToken.None);

            // Assert delta computed on state
            Assert.NotNull(state.LastUsageDelta);
            Assert.Equal(1500, state.LastUsageDelta.InputTokens);
            Assert.Equal(1000, state.LastUsageDelta.CachedInputTokens);
            Assert.Equal(300, state.LastUsageDelta.OutputTokens);
            Assert.Equal(0.004, state.LastUsageDelta.Cost!.Value, precision: 6);
            Assert.Equal(0.001, state.LastUsageDelta.ActualCloudCost!.Value, precision: 6);
            Assert.Equal(0.003, state.LastUsageDelta.ElectricityCost!.Value, precision: 6);
            Assert.Equal(0.057, state.LastUsageDelta.CloudSavings!.Value, precision: 6);
            Assert.Equal("$", state.LastUsageDelta.Currency);

            // Assert Conversation entity was updated
            var conv = await _repository.GetConversationWithTurnsAsync(state.Conversation.Id);
            Assert.NotNull(conv);
            Assert.Equal(1500, conv.InputTokens);
            Assert.Equal(300, conv.OutputTokens);
            Assert.Equal(1000, conv.CachedInputTokens);
            Assert.Equal(0.004, conv.Cost!.Value, precision: 6);
            Assert.Equal(0.001, conv.ActualCloudCost!.Value, precision: 6);
            Assert.Equal(0.003, conv.ElectricityCost!.Value, precision: 6);
            Assert.Equal(0.057, conv.CloudSavings!.Value, precision: 6);
            Assert.Equal("$", conv.Currency);

            // Assert affinity release was called
            _mockGateway.Verify(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TaskOrchestrator_MapsAgentRunMetricsCostFieldsToStageExecutionRecord()
    {
        var metrics = new AgentRunMetrics(
            DurationMs: 1200,
            PromptTokens: 3000,
            CompletionTokens: 500,
            TotalTokens: 3500,
            CachedInputTokens: 2000,
            Cost: 0.0075,
            ActualCloudCost: 0.002,
            ElectricityCost: 0.0055,
            CloudSavings: 0.045,
            Currency: "$");

        var agentResult = AgentRunResult.Completed(metrics, summary: "Implementation completed");

        // Use reflection or invoke MapAgentRunResultToStageResult
        var stageMock = new Mock<IWorkflowStage>();
        stageMock.Setup(s => s.StageId).Returns("implementation");
        stageMock.Setup(s => s.Kind).Returns(WorkflowStageKind.Agentic);

        var profile = new AgentProfile
        {
            Id = "prof-1",
            HarnessId = StandardHarnessIds.Crucible,
            ModelName = "qwen2.5-coder:32b"
        };

        var method = typeof(TaskOrchestrator).GetMethod("MapAgentRunResultToStageResult", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        var stageResult = (StageExecutionResult)method.Invoke(null, [agentResult, stageMock.Object, profile, DateTime.UtcNow.AddSeconds(-2)])!;

        Assert.NotNull(stageResult.ExecutionRecord);
        Assert.Equal(2000, stageResult.ExecutionRecord.CachedInputTokens);
        Assert.Equal(0.0075, stageResult.ExecutionRecord.Cost);
        Assert.Equal(0.002, stageResult.ExecutionRecord.ActualCloudCost);
        Assert.Equal(0.0055, stageResult.ExecutionRecord.ElectricityCost);
        Assert.Equal(0.045, stageResult.ExecutionRecord.CloudSavings);
        Assert.Equal("$", stageResult.ExecutionRecord.Currency);
    }

    [Fact]
    public async Task CrucibleAgentHarness_RunStageAsync_PropagatesSessionUsageDeltaAndFallbackTokensToAgentRunMetrics()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-harness-delta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var expectedSessionId = LlmSessionIds.ForStage(77, StandardStageIds.Implementation);
            var finalUsage = new RouterSessionUsage(
                SessionId: expectedSessionId,
                Requests: 4,
                InputTokens: 4200,
                CachedInputTokens: 3100,
                OutputTokens: 650,
                ElapsedMs: 3200.0,
                LastSeenAt: DateTimeOffset.UtcNow,
                CloudValue: 0.08,
                ElectricityCost: 0.004,
                Savings: 0.076,
                ActualCloudCost: 0.001,
                Cost: 0.005,
                Currency: "$",
                PerTarget: null);

            _mockGateway.Setup(g => g.GetSessionUsageBaselineAsync(expectedSessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((RouterSessionUsage?)null);
            _mockGateway.Setup(g => g.GetSessionUsageAsync(expectedSessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(finalUsage);
            _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            _mockGateway.Setup(g => g.ResolveContextWindowAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(131072);

            var chatClientMock = new Mock<IChatClient>();
            chatClientMock
                .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(new[]
                {
                    new ChatResponseUpdate(ChatRole.Assistant, "Implementation completed. <summary>Done</summary>")
                }.ToAsyncEnumerable());

            var harness = new TestCrucibleHarnessBuilder
            {
                TaskRepository = _repository,
                GatewayService = _mockGateway.Object,
                BaseChatClient = chatClientMock.Object
            }.Build();

            var context = CreateContext(taskId: 77, stageId: StandardStageIds.Implementation, workspacePath: tempDir);

            var result = await harness.RunStageAsync(context, CancellationToken.None);

            Assert.Equal(AgentRunStatus.Completed, result.Status);
            Assert.Equal(4200, result.Metrics.PromptTokens);
            Assert.Equal(650, result.Metrics.CompletionTokens);
            Assert.Equal(4850, result.Metrics.TotalTokens);
            Assert.Equal(3100, result.Metrics.CachedInputTokens);
            Assert.Equal(0.005, result.Metrics.Cost!.Value, precision: 6);
            Assert.Equal(0.001, result.Metrics.ActualCloudCost!.Value, precision: 6);
            Assert.Equal(0.004, result.Metrics.ElectricityCost!.Value, precision: 6);
            Assert.Equal(0.076, result.Metrics.CloudSavings!.Value, precision: 6);
            Assert.Equal("$", result.Metrics.Currency);
            _mockGateway.Verify(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveTranscriptAsync_WhenNonRouterProviderReturnsNullUsage_AccumulatesSdkTokensOntoConversation()
    {
        var context = CreateContext(taskId: 88, stageId: "implementation");
        var expectedSessionId = LlmSessionIds.ForStage(88, "implementation");

        _mockGateway.Setup(g => g.GetSessionUsageAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RouterSessionUsage?)null);
        _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var coordinator = CreateCoordinator();
        var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);

        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-nonrouter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var request = new CrucibleTranscriptRequest(
                Context: context,
                WorkspacePath: tempDir,
                ChatHistory: [],
                ElapsedMs: 1200,
                PromptTokens: 2100,
                CompletionTokens: 450,
                Status: AgentRunStatus.Completed,
                Summary: "Completed on standalone Ollama",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null);

            await coordinator.SaveTranscriptAsync(state, request, CancellationToken.None);

            var conv = await _repository.GetConversationWithTurnsAsync(state.Conversation.Id);
            Assert.NotNull(conv);
            Assert.Equal(2100, conv.InputTokens);
            Assert.Equal(450, conv.OutputTokens);
            Assert.Null(conv.Cost);
            Assert.Null(conv.Currency);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveTranscriptAsync_WhenRouterReportsHigherTokensThanSdk_ReconcilesConversationAndStateWithHigherRouterTotal()
    {
        var context = CreateContext(taskId: 89, stageId: "implementation");
        var expectedSessionId = LlmSessionIds.ForStage(89, "implementation");

        var finalUsage = new RouterSessionUsage(
            SessionId: expectedSessionId,
            Requests: 3,
            InputTokens: 5400,
            CachedInputTokens: 3200,
            OutputTokens: 900,
            ElapsedMs: 2100.0,
            LastSeenAt: DateTimeOffset.UtcNow,
            CloudValue: 0.05,
            ElectricityCost: 0.002,
            Savings: 0.048,
            ActualCloudCost: 0.0,
            Cost: 0.002,
            Currency: "$",
            PerTarget: null);

        _mockGateway.Setup(g => g.GetSessionUsageBaselineAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RouterSessionUsage?)null);
        _mockGateway.Setup(g => g.GetSessionUsageAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(finalUsage);
        _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var coordinator = CreateCoordinator();
        var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);

        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-reconcile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // SDK only reported 1200 prompt / 200 completion (e.g. missed a call), while router recorded 5400 / 900
            var request = new CrucibleTranscriptRequest(
                Context: context,
                WorkspacePath: tempDir,
                ChatHistory: [],
                ElapsedMs: 2100,
                PromptTokens: 1200,
                CompletionTokens: 200,
                Status: AgentRunStatus.Completed,
                Summary: "Completed with router reconciliation",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null);

            var transcriptName = await coordinator.SaveTranscriptAsync(state, request, CancellationToken.None);
            Assert.NotNull(transcriptName);

            var transcriptPath = Path.Combine(tempDir, "docs", "transcripts", transcriptName);
            var transcriptContent = await File.ReadAllTextAsync(transcriptPath);
            Assert.Contains("5400", transcriptContent);
            Assert.Contains("900", transcriptContent);

            var conv = await _repository.GetConversationWithTurnsAsync(state.Conversation.Id);
            Assert.NotNull(conv);
            Assert.Equal(5400, conv.InputTokens);
            Assert.Equal(900, conv.OutputTokens);
            Assert.Equal(3200, conv.CachedInputTokens);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveTranscriptAsync_WhenCallerCancellationTokenIsCancelled_StillReleasesSessionAffinityWithoutThrowing()
    {
        var context = CreateContext(taskId: 90, stageId: "implementation");
        var expectedSessionId = LlmSessionIds.ForStage(90, "implementation");

        _mockGateway.Setup(g => g.GetSessionUsageAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RouterSessionUsage?)null);

        bool releaseCalledWithNonCancelledToken = false;
        _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((_, ct) => releaseCalledWithNonCancelledToken = !ct.IsCancellationRequested)
            .ReturnsAsync(true);

        var coordinator = CreateCoordinator();
        var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);

        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-cancelled-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();

            var request = new CrucibleTranscriptRequest(
                Context: context,
                WorkspacePath: tempDir,
                ChatHistory: [],
                ElapsedMs: 500,
                PromptTokens: 100,
                CompletionTokens: 20,
                Status: AgentRunStatus.Cancelled,
                Summary: "Stage cancelled",
                TracingClient: null,
                HarnessOptions: null,
                ActiveSkills: null);

            await coordinator.SaveTranscriptAsync(state, request, cancelledCts.Token);

            Assert.True(releaseCalledWithNonCancelledToken);
            _mockGateway.Verify(g => g.ReleaseSessionAffinityAsync(expectedSessionId, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CrucibleAgentHarness_And_Coordinator_WhenRouterUsageIsNull_PropagateTracingCachedTokensAndPrefill_AndPreserveNullWhenOmitted()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-null-router-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Case 1: GetSessionUsageAsync returns null & provider omits cached tokens -> CachedInputTokens stays null, PrefillDurationMs propagated
            var session1 = LlmSessionIds.ForStage(191, StandardStageIds.CodeReviewAndFix);
            _mockGateway.Setup(g => g.GetSessionUsageAsync(session1, It.IsAny<CancellationToken>()))
                .ReturnsAsync((RouterSessionUsage?)null);
            _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(session1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            _mockGateway.Setup(g => g.ResolveContextWindowAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(131072);

            var client1 = new Mock<IChatClient>();
            client1.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(new[]
                {
                    new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        Contents =
                        [
                            new TextContent("Approved."),
                            new UsageContent(new UsageDetails { InputTokenCount = 300, OutputTokenCount = 30 })
                        ],
                        AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = TimeSpan.FromMilliseconds(140) }
                    }
                }.ToAsyncEnumerable());

            var harness1 = new TestCrucibleHarnessBuilder
            {
                TaskRepository = _repository,
                GatewayService = _mockGateway.Object,
                BaseChatClient = client1.Object
            }.Build();

            var result1 = await harness1.RunStageAsync(CreateContext(taskId: 191, stageId: StandardStageIds.CodeReviewAndFix, workspacePath: tempDir), CancellationToken.None);
            Assert.Equal(AgentRunStatus.Completed, result1.Status);
            Assert.Null(result1.Metrics.CachedInputTokens);
            Assert.Equal(140, result1.Metrics.PrefillDurationMs);

            var conv1 = (await _repository.GetConversationsAsync(191)).Single();
            Assert.Null(conv1.CachedInputTokens);

            // Case 2: GetSessionUsageAsync returns null & tracing client reports cached tokens + prefill -> both propagated
            var session2 = LlmSessionIds.ForStage(192, StandardStageIds.CodeReviewAndFix);
            _mockGateway.Setup(g => g.GetSessionUsageAsync(session2, It.IsAny<CancellationToken>()))
                .ReturnsAsync((RouterSessionUsage?)null);
            _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(session2, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            var client2 = new Mock<IChatClient>();
            client2.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(new[]
                {
                    new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        Contents =
                        [
                            new TextContent("Approved with cache."),
                            new UsageContent(new UsageDetails { InputTokenCount = 500, OutputTokenCount = 45, CachedInputTokenCount = 360 })
                        ],
                        AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = 95_000_000L }
                    }
                }.ToAsyncEnumerable());

            var harness2 = new TestCrucibleHarnessBuilder
            {
                TaskRepository = _repository,
                GatewayService = _mockGateway.Object,
                BaseChatClient = client2.Object
            }.Build();

            var result2 = await harness2.RunStageAsync(CreateContext(taskId: 192, stageId: StandardStageIds.CodeReviewAndFix, workspacePath: tempDir), CancellationToken.None);
            Assert.Equal(AgentRunStatus.Completed, result2.Status);
            Assert.Equal(360, result2.Metrics.CachedInputTokens);
            Assert.Equal(95, result2.Metrics.PrefillDurationMs);

            var conv2 = (await _repository.GetConversationsAsync(192)).Single();
            Assert.Equal(360, conv2.CachedInputTokens);

            // Case 3: Both router and tracing client report cached tokens -> merged via Math.Max and PrefillDurationMs preserved
            var session3 = LlmSessionIds.ForStage(193, StandardStageIds.CodeReviewAndFix);
            var routerFinal = new RouterSessionUsage(
                SessionId: session3,
                Requests: 1,
                InputTokens: 800,
                CachedInputTokens: 420,
                OutputTokens: 60,
                ElapsedMs: 500.0,
                LastSeenAt: DateTimeOffset.UtcNow,
                CloudValue: 0.02,
                ElectricityCost: 0.001,
                Savings: 0.019,
                ActualCloudCost: 0.0,
                Cost: 0.001,
                Currency: "$",
                PerTarget: null);

            _mockGateway.Setup(g => g.GetSessionUsageBaselineAsync(session3, It.IsAny<CancellationToken>()))
                .ReturnsAsync((RouterSessionUsage?)null);
            _mockGateway.Setup(g => g.GetSessionUsageAsync(session3, It.IsAny<CancellationToken>()))
                .ReturnsAsync(routerFinal);
            _mockGateway.Setup(g => g.ReleaseSessionAffinityAsync(session3, It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var client3 = new Mock<IChatClient>();
            client3.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
                .Returns(new[]
                {
                    new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        Contents =
                        [
                            new TextContent("Approved merged."),
                            new UsageContent(new UsageDetails { InputTokenCount = 800, OutputTokenCount = 60, CachedInputTokenCount = 610 })
                        ],
                        AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = TimeSpan.FromMilliseconds(210) }
                    }
                }.ToAsyncEnumerable());

            var harness3 = new TestCrucibleHarnessBuilder
            {
                TaskRepository = _repository,
                GatewayService = _mockGateway.Object,
                BaseChatClient = client3.Object
            }.Build();

            var result3 = await harness3.RunStageAsync(CreateContext(taskId: 193, stageId: StandardStageIds.CodeReviewAndFix, workspacePath: tempDir), CancellationToken.None);
            Assert.Equal(AgentRunStatus.Completed, result3.Status);
            Assert.Equal(610, result3.Metrics.CachedInputTokens);
            Assert.Equal(210, result3.Metrics.PrefillDurationMs);

            var conv3 = (await _repository.GetConversationsAsync(193)).Single();
            Assert.Equal(610, conv3.CachedInputTokens);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveTranscriptAsync_OpenAiCompatibleGatewaySessionStore_AccumulatesMixedPrimaryAndSummarizerCalls_WhileOllamaRemainsUnbilled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "crucible-openai-cost-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var allowlistCache = new Mock<IOpenAiModelAllowlistCache>();
            var primaryModel = new AvailableModelInfo(
                ModelId: "primary/expensive",
                DisplayName: "Primary",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 10.0m,
                CompletionCostPerMillion: 20.0m,
                CachedInputCostPerMillion: 2.0m);
            var summarizerModel = new AvailableModelInfo(
                ModelId: "summarizer/cheap",
                DisplayName: "Summarizer",
                ProviderType: LlmProviderType.OpenAiCompatible,
                PromptCostPerMillion: 1.0m,
                CompletionCostPerMillion: 2.0m,
                CachedInputCostPerMillion: 0.5m);
            allowlistCache.Setup(c => c.TryGetModel("primary/expensive", out primaryModel)).Returns(true);
            allowlistCache.Setup(c => c.TryGetModel("summarizer/cheap", out summarizerModel)).Returns(true);

            var optionsMonitor = new Mock<IOptionsMonitor<LlmProviderOptions>>();
            optionsMonitor.SetupGet(m => m.CurrentValue).Returns(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible });
            var calculator = new OpenAiCallCostCalculator(optionsMonitor.Object, allowlistCache.Object);
            var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);

            var openAiGateway = new OpenAiCompatibleGatewayService(
                new HttpClient(),
                new NightCodeForge.Core.Inference.StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible }),
                allowlistCache.Object,
                new OpenAiDefaultModelSelector(),
                sessionStore,
                Mock.Of<IApiKeySecretStore>(),
                new NightCodeForge.Core.Inference.StaticOptionsMonitor<NightCodeForge.Core.Security.SecurityOptions>(new NightCodeForge.Core.Security.SecurityOptions()),
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                NullLogger<OpenAiCompatibleGatewayService>.Instance);

            var openAiCoordinator = new CrucibleConversationCoordinator(
                _repository,
                _transcriptService,
                openAiGateway,
                NullLogger<CrucibleConversationCoordinator>.Instance);

            var ctx = CreateContext(taskId: 301, stageId: StandardStageIds.Implementation, workspacePath: tempDir);
            ctx.Profile.ModelName = "primary/expensive";
            var state = await openAiCoordinator.BeginAsync(ctx, StandardHarnessIds.Crucible, CancellationToken.None);

            // Simulate primary calls (Call 1: provider cost $0.0040; Call 2: catalog cost $0.0080) + compaction summarizer call ($0.00175)
            // all flowing through the session-bound TelemetryChatClient.
            int callIndex = 0;
            var rawInner = new Mock<IChatClient>();
            rawInner
                .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<ChatMessage> _, ChatOptions? opts, CancellationToken _) =>
                {
                    if (string.Equals(opts?.ModelId, "summarizer/cheap", StringComparison.Ordinal))
                    {
                        return new ChatResponse(new ChatMessage(ChatRole.Assistant, "## Goal\nSummary"))
                        {
                            // 500 uncached ($0.00050) + 500 cached ($0.00025) + 500 output ($0.0010) = $0.00175
                            Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 500, CachedInputTokenCount = 500 }
                        };
                    }

                    callIndex++;
                    if (callIndex == 1)
                    {
                        var usageJson = System.Text.Json.JsonDocument.Parse("""{"cost":0.0040}""").RootElement.Clone();
                        return new ChatResponse(new ChatMessage(ChatRole.Assistant, "first"))
                        {
                            AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = usageJson },
                            Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100, CachedInputTokenCount = 200 }
                        };
                    }

                    // 500 uncached ($0.0050) + 500 cached ($0.0010) + 100 output ($0.0020) = $0.0080
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant, "second"))
                    {
                        Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100, CachedInputTokenCount = 500 }
                    };
                });

            var telemetryClient = new TelemetryChatClient(
                rawInner.Object,
                Mock.Of<IOperationsTelemetryService>(),
                NullLogger<TelemetryChatClient>.Instance,
                TimeProvider.System,
                new TelemetryChatClientSettings(
                    "primary/expensive",
                    "OpenAI Compatible",
                    "https://openrouter.ai/api/v1",
                    state.SessionId,
                    TimeSpan.FromMinutes(10),
                    TimeSpan.FromMinutes(5),
                    LlmProviderType.OpenAiCompatible,
                    calculator,
                    sessionStore));

            var compaction = new PiStyleCrucibleCompactionStrategy(
                new CrucibleCompactionOptions
                {
                    ContextWindowTokens = 4000,
                    ReserveTokens = 1000,
                    KeepRecentTokens = 500,
                    SummarizerModelId = "summarizer/cheap"
                },
                telemetryClient,
                NullLogger.Instance);
            var index = PiStyleCrucibleCompactionStrategy.CreateIndex(new List<ChatMessage>
            {
                new(ChatRole.User, new string('a', 1500)),
                new(ChatRole.Assistant, new string('b', 6000)),
                new(ChatRole.User, new string('c', 6000)),
                new(ChatRole.Assistant, "recent")
            });
            Assert.True(await compaction.CompactAsync(index, NullLogger.Instance, CancellationToken.None));

            var tracing = new ThinkingAndActivityTracingChatClient(telemetryClient);
            await tracing.GetResponseAsync([new ChatMessage(ChatRole.User, "1")]);
            await tracing.GetResponseAsync([new ChatMessage(ChatRole.User, "2")]);

            await openAiCoordinator.SaveTranscriptAsync(
                state,
                new CrucibleTranscriptRequest(
                    Context: ctx,
                    WorkspacePath: tempDir,
                    ChatHistory: [],
                    ElapsedMs: 1200,
                    PromptTokens: tracing.TotalMeasuredInputTokens + compaction.TotalSummarizerInputTokens,
                    CompletionTokens: tracing.TotalMeasuredOutputTokens + compaction.TotalSummarizerOutputTokens,
                    Status: AgentRunStatus.Completed,
                    Summary: "Done",
                    TracingClient: tracing,
                    HarnessOptions: new HarnessAgentOptions { CompactionStrategy = compaction },
                    ActiveSkills: null),
                CancellationToken.None);

            var persistedConv = (await _repository.GetConversationsAsync(ctx.ForgeTask.Id)).Single();

            // Expected total: $0.0040 + $0.0080 + $0.00175 = $0.01375; cached: 200 + 500 + 500 = 1,200
            Assert.NotNull(state.LastUsageDelta);
            Assert.Equal(0.01375, state.LastUsageDelta!.Cost);
            Assert.Equal(0.01375, state.LastUsageDelta.ActualCloudCost);
            Assert.Equal(1_200, state.LastUsageDelta.CachedInputTokens);
            Assert.Equal(TaskCostSummary.DefaultCurrency, state.LastUsageDelta.Currency);

            Assert.Equal(0.01375, persistedConv.Cost);
            Assert.Equal(0.01375, persistedConv.ActualCloudCost);
            Assert.Equal(1_200, persistedConv.CachedInputTokens);
            Assert.Equal("$", persistedConv.Currency);

            // Non-OpenAI gateway returning null GetSessionUsageAsync leaves Cost/Currency null
            var ollamaGateway = new Mock<ILlmGatewayService>();
            ollamaGateway.SetupGet(g => g.ProviderType).Returns(LlmProviderType.Ollama);
            ollamaGateway.Setup(g => g.GetSessionUsageAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((RouterSessionUsage?)null);
            ollamaGateway.Setup(g => g.ReleaseSessionAffinityAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            var ollamaCoordinator = new CrucibleConversationCoordinator(
                _repository,
                _transcriptService,
                ollamaGateway.Object,
                NullLogger<CrucibleConversationCoordinator>.Instance);

            var ollamaCtx = CreateContext(taskId: 302, stageId: StandardStageIds.Implementation, workspacePath: tempDir);
            var ollamaState = await ollamaCoordinator.BeginAsync(ollamaCtx, StandardHarnessIds.Crucible, CancellationToken.None);
            await ollamaCoordinator.SaveTranscriptAsync(
                ollamaState,
                new CrucibleTranscriptRequest(ollamaCtx, tempDir, [], 500, 1000, 200, AgentRunStatus.Completed, "Done", null, null, null),
                CancellationToken.None);

            var ollamaConv = (await _repository.GetConversationsAsync(ollamaCtx.ForgeTask.Id)).Single();
            Assert.Null(ollamaState.LastUsageDelta);
            Assert.Null(ollamaConv.Cost);
            Assert.Null(ollamaConv.Currency);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

