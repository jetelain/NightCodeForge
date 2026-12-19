using System.ClientModel.Primitives;
using NightCodeForge.Core.Security;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Ideation;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using System.Text.Json;
using NightCodeForge.Core.Interfaces;
using Pmad.AI.OpenAI;
using ChatDoneResponseStream = OllamaSharp.Models.Chat.ChatDoneResponseStream;
using ChatTokenUsage = OpenAI.Chat.ChatTokenUsage;
using ChatToolCallKind = OpenAI.Chat.ChatToolCallKind;
using OpenAIChatModelFactory = OpenAI.Chat.OpenAIChatModelFactory;

namespace NightCodeForge.Agents.Tests;

/// <summary>
/// Verifies that the transcript exposes what the agent framework actually sends to the model
/// (effective instructions, injected/rewritten messages, tool schemas, options).
/// </summary>
public class ModelCallTracingTests
{
    private sealed class EchoClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.Yield();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static AIFunction SampleTool() =>
        AIFunctionFactory.Create(
            ([Description("A path")] string path) => path,
            "sample_tool",
            "Returns the path.");

    private static ChatOptions Options(string? instructions = "base instructions") => new()
    {
        Instructions = instructions,
        ModelId = "test-model",
        Temperature = 0.2f,
        Tools = new List<AITool> { SampleTool() },
        AdditionalProperties = new AdditionalPropertiesDictionary { ["think"] = "high" }
    };

    [Fact]
    public async Task Tracer_RecordsEachCall_WithFullFirstRequestAndIncrementalDiffs()
    {
        var tracer = new ThinkingAndActivityTracingChatClient(new EchoClient());
        var user = new ChatMessage(ChatRole.User, "hello");
        var assistantCall = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new FunctionCallContent("c1", "sample_tool", new Dictionary<string, object?> { ["path"] = "a.txt" })
        });
        var toolResult = new ChatMessage(ChatRole.Tool, new List<AIContent> { new FunctionResultContent("c1", "file body") });

        await tracer.GetResponseAsync(new[] { user }, Options());
        await tracer.GetResponseAsync(new[] { user, assistantCall, toolResult }, Options());

        var calls = tracer.ModelCalls;
        Assert.Equal(2, calls.Count);

        var first = calls[0];
        Assert.Equal(1, first.TotalMessages);
        Assert.Equal(0, first.UnchangedPrefixCount);
        Assert.True(first.InstructionsChanged);
        Assert.Equal("base instructions", first.Instructions);
        Assert.True(first.ToolsChanged);
        var tool = Assert.Single(first.Tools!);
        Assert.Equal("sample_tool", tool.Name);
        Assert.Equal("Returns the path.", tool.Description);
        Assert.Contains("path", tool.JsonSchema);
        Assert.Contains("model: test-model", first.OptionsSummary);

        var second = calls[1];
        Assert.Equal(3, second.TotalMessages);
        Assert.Equal(1, second.UnchangedPrefixCount);
        Assert.False(second.HistoryRewritten);
        Assert.False(second.InstructionsChanged);
        Assert.Null(second.Instructions);
        Assert.False(second.ToolsChanged);
        Assert.Null(second.Tools);
        Assert.Equal(2, second.Messages.Count);
        Assert.Contains("[tool call] sample_tool", second.Messages[0].Text);
        Assert.Contains("[tool result c1] file body", second.Messages[1].Text);
    }

    [Fact]
    public async Task Tracer_FlagsRewrittenHistory_WhenEarlierMessagesChange()
    {
        var tracer = new ThinkingAndActivityTracingChatClient(new EchoClient());
        var m1 = new ChatMessage(ChatRole.User, "first");
        var m2 = new ChatMessage(ChatRole.Assistant, "long reasoning answer");
        var m3 = new ChatMessage(ChatRole.User, "second");

        await tracer.GetResponseAsync(new[] { m1, m2, m3 }, Options());
        await tracer.GetResponseAsync(
            new[] { m1, new ChatMessage(ChatRole.Assistant, "[compacted]"), m3 },
            Options("changed instructions"));

        var second = tracer.ModelCalls[1];
        Assert.True(second.HistoryRewritten);
        Assert.Equal(1, second.UnchangedPrefixCount);
        Assert.Equal(2, second.Messages.Count);
        Assert.True(second.InstructionsChanged);
        Assert.Equal("changed instructions", second.Instructions);
    }

    [Fact]
    public async Task Tracer_CapturesInstructionsAndSystemMessagesTogether()
    {
        var tracer = new ThinkingAndActivityTracingChatClient(new EchoClient());

        await tracer.GetResponseAsync(
            new[] { new ChatMessage(ChatRole.System, "injected system"), new ChatMessage(ChatRole.User, "hi") },
            Options("base instructions"));

        Assert.NotNull(tracer.LastCapturedSystemPrompt);
        Assert.Contains("base instructions", tracer.LastCapturedSystemPrompt);
        Assert.Contains("injected system", tracer.LastCapturedSystemPrompt);
        Assert.Contains("[System message in chat history]", tracer.LastCapturedSystemPrompt);

        // The injected System message is also visible as an actual message of the request.
        Assert.Contains(tracer.ModelCalls[0].Messages, m => m.Role == "system" && m.Text == "injected system");
    }

    [Fact]
    public async Task Tracer_RecordsStreamingRequests()
    {
        var tracer = new ThinkingAndActivityTracingChatClient(new EchoClient());

        await foreach (var _ in tracer.GetStreamingResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") }, Options()))
        {
        }

        Assert.Single(tracer.ModelCalls);
    }

    [Fact]
    public async Task Tracer_BoundsRetainedCalls_KeepingFirstAndMostRecent()
    {
        var tracer = new ThinkingAndActivityTracingChatClient(new EchoClient());
        var messages = new List<ChatMessage>();

        for (int i = 0; i < ThinkingAndActivityTracingChatClient.MaxRetainedModelCalls + 25; i++)
        {
            messages.Add(new ChatMessage(ChatRole.User, $"m{i}"));
            await tracer.GetResponseAsync(messages.ToList(), Options());
        }

        var calls = tracer.ModelCalls;
        Assert.Equal(ThinkingAndActivityTracingChatClient.MaxRetainedModelCalls, calls.Count);
        Assert.Equal(1, calls[0].Index);
        Assert.Equal(ThinkingAndActivityTracingChatClient.MaxRetainedModelCalls + 25, calls[^1].Index);
    }

    [Fact]
    public async Task SessionTranscriptService_RendersModelCallsSection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ncf-modelcalls-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tracer = new ThinkingAndActivityTracingChatClient(new EchoClient());
            var m1 = new ChatMessage(ChatRole.User, "first");
            var m2 = new ChatMessage(ChatRole.Assistant, "answer");
            await tracer.GetResponseAsync(new[] { m1, m2 }, Options());
            await tracer.GetResponseAsync(new[] { m1, new ChatMessage(ChatRole.Assistant, "[compacted]") }, Options());

            var metadata = new TranscriptMetadata(
                TaskId: 9,
                StageId: "execution",
                AgentProfile: "p",
                ModelName: "m",
                DurationMs: 1,
                Metrics: new AgentRunMetrics(1, 0, 0, 0),
                Optimizations: new LocalOptimizationFlags(),
                Status: AgentRunStatus.Completed,
                ModelCalls: tracer.ModelCalls);

            var path = await new SessionTranscriptService(dir, SecretRedactor.CreatePatternOnly()).SaveTranscriptAsync(
                metadata, new List<TranscriptEntry> { new(DateTime.UtcNow, "USER", "first") });
            var markdown = await File.ReadAllTextAsync(path);

            Assert.Contains("### Model calls (requests as sent to the model)", markdown);
            Assert.Contains("Call 1", markdown);
            Assert.Contains("Call 2", markdown);
            Assert.Contains("**Instructions**", markdown);
            Assert.Contains("base instructions", markdown);
            Assert.Contains("**Instructions:** unchanged", markdown);
            Assert.Contains("**Tools (1)**", markdown);
            Assert.Contains("- `sample_tool` — Returns the path.", markdown);
            Assert.Contains("**Tools:** unchanged (1)", markdown);
            Assert.Contains("History rewritten", markdown);
            Assert.Contains("[compacted]", markdown);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }

    [Fact]
    public async Task IdeationTranscript_ContainsModelCallsWithEffectiveInstructionsAndToolSchemas()
    {
        var repo = Path.Combine(Path.GetTempPath(), "ncf-ideation-modelcalls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        try
        {
            using var builder = new NightCodeForge.Agents.Tests.Fixtures.TestIdeationCoordinatorBuilder
            {
                PathResolver = NightCodeForge.Agents.Tests.Fixtures.TestPathResolver.Create(),
                BaseChatClient = new EchoClient(),
                TranscriptService = new SessionTranscriptService(Path.Combine(repo, "t"), SecretRedactor.CreatePatternOnly())
            };
            var coordinator = builder.Build();
            var workspace = new Workspace { Id = 5, RepositoryPath = repo };
            workspace.AgentProfiles.Add(AgentProfile.CreateDefaultIdeationProfile(5));

            var result = await builder.ConverseAsync(coordinator, workspace, "Hello");

            Assert.NotNull(result?.FullTranscriptMarkdown);
            var markdown = result.FullTranscriptMarkdown;
            Assert.Contains("### Model calls (requests as sent to the model)", markdown);
            Assert.Contains("Call 1", markdown);
            Assert.Contains("<environment>", markdown);
            Assert.Contains("````json", markdown);
            Assert.Contains("- `read`", markdown);
        }
        finally
        {
            if (Directory.Exists(repo))
            {
                try { Directory.Delete(repo, true); } catch { }
            }
        }
    }

    private sealed class DelayedInferenceClient(int nonStreamDelayMs, int chunkDelayMs, bool throwOnSecondChunk = false) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(nonStreamDelayMs, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(chunkDelayMs, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "part1");
            await Task.Delay(chunkDelayMs, cancellationToken);
            if (throwOnSecondChunk)
            {
                throw new OperationCanceledException("Simulated timeout");
            }
            yield return new ChatResponseUpdate(ChatRole.Assistant, "part2");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Tracer_TracksPureInferenceDurationAcrossTurns_ExcludingToolExecutionAndRecordingAborts()
    {
        var tracer = new ThinkingAndActivityTracingChatClient(new DelayedInferenceClient(nonStreamDelayMs: 60, chunkDelayMs: 40));
        var totalSw = Stopwatch.StartNew();

        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "turn1")], Options());
        // Simulate slow tool execution between turns; must NOT count toward TotalInferenceDurationMs.
        await Task.Delay(150);

        await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "turn2")], Options()))
        {
            // Simulate slow consumer/tool work between stream yields; must NOT count toward inference duration.
            await Task.Delay(120);
        }

        totalSw.Stop();
        long wallClockMs = totalSw.ElapsedMilliseconds;
        long normalInferenceMs = tracer.TotalInferenceDurationMs;
        Assert.True(normalInferenceMs >= 90, $"Expected pure inference >= 90ms, got {normalInferenceMs}ms.");
        Assert.True(normalInferenceMs <= wallClockMs - 200,
            $"Expected pure inference ({normalInferenceMs}ms) to exclude ~390ms of non-inference delays (wall clock {wallClockMs}ms).");

        var failingTracer = new ThinkingAndActivityTracingChatClient(new DelayedInferenceClient(nonStreamDelayMs: 10, chunkDelayMs: 45, throwOnSecondChunk: true));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in failingTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "abort")], Options()))
            {
            }
        });
        Assert.True(failingTracer.TotalInferenceDurationMs >= 50,
            $"Expected partial streaming inference duration >= 50ms before abort, got {failingTracer.TotalInferenceDurationMs}ms.");
    }

    [Fact]
    public async Task Tracer_ExcludesFlushStreamLatency_WhenStreamingThrows()
    {
        var sw = Stopwatch.StartNew();
        var tracer = new ThinkingAndActivityTracingChatClient(
            new DelayedInferenceClient(nonStreamDelayMs: 10, chunkDelayMs: 25, throwOnSecondChunk: true),
            onEntry: _ => Thread.Sleep(150),
            activityStreamer: null,
            sessionId: "s1",
            taskId: 1,
            stageId: StandardStageIds.Implementation);

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "abort")], Options()))
            {
            }
        });
        sw.Stop();

        Assert.True(tracer.TotalInferenceDurationMs >= 30);
        Assert.True(tracer.TotalInferenceDurationMs <= sw.ElapsedMilliseconds - 100,
            $"Expected FlushStream callback delay (150ms) to be excluded from TotalInferenceDurationMs ({tracer.TotalInferenceDurationMs}ms vs wall {sw.ElapsedMilliseconds}ms).");
    }

    [Fact]
    public async Task InMemoryCrucibleConversationCoordinator_PropagatesInferenceDurationMsIntoCapturedMetrics()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ncf-inmem-inf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var coordinator = new InMemoryCrucibleConversationCoordinator(
                new SessionTranscriptService(dir, SecretRedactor.CreatePatternOnly()),
                NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);
            var capture = new InMemoryConversationCapture(Path.Combine(dir, "transcript.md"));
            using var scope = InMemoryCrucibleConversationCoordinator.BeginCapture(capture);

            var tracer = new ThinkingAndActivityTracingChatClient(new DelayedInferenceClient(nonStreamDelayMs: 55, chunkDelayMs: 20));
            await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());

            var context = new AgentSessionContext
            {
                ForgeTask = new ForgeTask { Id = 1, Title = "T", Description = "D" },
                Workspace = new Workspace { Id = 1, Name = "W", RepositoryPath = dir },
                Profile = new AgentProfile { Id = "p", Name = "p", ModelName = "m" },
                StageId = StandardStageIds.Implementation,
                StageDirective = string.Empty,
                RequiredMode = AgentMode.Full,
                BootstrapPrompt = "hi",
                WorkspacePath = dir
            };

            var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);
            await coordinator.SaveTranscriptAsync(
                state,
                new CrucibleTranscriptRequest(
                    context,
                    dir,
                    [],
                    ElapsedMs: 500,
                    PromptTokens: 100,
                    CompletionTokens: 50,
                    Status: AgentRunStatus.Completed,
                    Summary: "ok",
                    TracingClient: tracer,
                    HarnessOptions: null,
                    ActiveSkills: null),
                CancellationToken.None);

            Assert.NotNull(capture.CapturedMetrics);
            Assert.Equal(500, capture.CapturedMetrics!.DurationMs);
            Assert.Equal(tracer.TotalInferenceDurationMs, capture.CapturedMetrics.InferenceDurationMs);
            Assert.True(capture.CapturedMetrics.InferenceDurationMs >= 35);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort temp directory cleanup in test teardown.
                }
            }
        }
    }

    [Fact]
    public async Task InMemoryCrucibleConversationCoordinator_IncludesCompactionSummarizerInferenceDurationMs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ncf-inmem-comp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var summarizerClient = new DelayedInferenceClient(nonStreamDelayMs: 65, chunkDelayMs: 10);
            var compactionOptions = new CrucibleCompactionOptions
            {
                ContextWindowTokens = 4000,
                ReserveTokens = 1000,
                KeepRecentTokens = 500
            };
            var strategy = new PiStyleCrucibleCompactionStrategy(compactionOptions, summarizerClient, NullLogger.Instance);
            var index = PiStyleCrucibleCompactionStrategy.CreateIndex(new List<ChatMessage>
            {
                new(ChatRole.User, new string('a', 1500)),
                new(ChatRole.Assistant, new string('b', 6000)),
                new(ChatRole.User, new string('c', 6000)),
                new(ChatRole.Assistant, "recent")
            });

            bool compacted = await strategy.CompactAsync(index, NullLogger.Instance, CancellationToken.None);
            Assert.True(compacted);
            Assert.True(strategy.TotalSummarizerInferenceDurationMs >= 45,
                $"Expected summarizer inference duration >= 45ms, got {strategy.TotalSummarizerInferenceDurationMs}ms.");

            var tracer = new ThinkingAndActivityTracingChatClient(new DelayedInferenceClient(nonStreamDelayMs: 50, chunkDelayMs: 10));
            await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());

            var coordinator = new InMemoryCrucibleConversationCoordinator(
                new SessionTranscriptService(dir, SecretRedactor.CreatePatternOnly()),
                NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);
            var capture = new InMemoryConversationCapture(Path.Combine(dir, "transcript.md"));
            using var scope = InMemoryCrucibleConversationCoordinator.BeginCapture(capture);

            var context = new AgentSessionContext
            {
                ForgeTask = new ForgeTask { Id = 2, Title = "T", Description = "D" },
                Workspace = new Workspace { Id = 1, Name = "W", RepositoryPath = dir },
                Profile = new AgentProfile { Id = "p", Name = "p", ModelName = "m" },
                StageId = StandardStageIds.Implementation,
                StageDirective = string.Empty,
                RequiredMode = AgentMode.Full,
                BootstrapPrompt = "hi",
                WorkspacePath = dir
            };

            var state = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);
            await coordinator.SaveTranscriptAsync(
                state,
                new CrucibleTranscriptRequest(
                    context,
                    dir,
                    [],
                    ElapsedMs: 1000,
                    PromptTokens: 100,
                    CompletionTokens: 50,
                    Status: AgentRunStatus.Completed,
                    Summary: "ok",
                    TracingClient: tracer,
                    HarnessOptions: new HarnessAgentOptions { CompactionStrategy = strategy },
                    ActiveSkills: null),
                CancellationToken.None);

            Assert.NotNull(capture.CapturedMetrics);
            Assert.Equal(
                tracer.TotalInferenceDurationMs + strategy.TotalSummarizerInferenceDurationMs,
                capture.CapturedMetrics!.InferenceDurationMs);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort temp directory cleanup in test teardown.
                }
            }
        }
    }

    private sealed class ScriptedTelemetryChatClient(
        Func<IEnumerable<ChatMessage>, ChatResponse>? responseFactory = null,
        Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? streamFactory = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(responseFactory!(chatMessages));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            streamFactory!(chatMessages);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Tracer_AccumulatesCachedInputTokens_AcrossUsageDetailsAdditionalCountsAndRawFallback_PreservingNullAndZero()
    {
        // 1. Omitted -> stays null
        var omittedTracer = new ThinkingAndActivityTracingChatClient(new EchoClient());
        await omittedTracer.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());
        await foreach (var _ in omittedTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options())) { }
        Assert.Null(omittedTracer.TotalMeasuredCachedInputTokens);

        // 2. Explicit 0 -> preserved as 0 (not null)
        var zeroClient = new ScriptedTelemetryChatClient(
            responseFactory: _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10, CachedInputTokenCount = 0 }
            });
        var zeroTracer = new ThinkingAndActivityTracingChatClient(zeroClient);
        await zeroTracer.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());
        Assert.Equal(0L, zeroTracer.TotalMeasuredCachedInputTokens);

        // 3. CachedInputTokenCount takes precedence over AdditionalCounts; fallback to AdditionalCounts and raw streaming usage
        int syncCall = 0;
        var mixedClient = new ScriptedTelemetryChatClient(
            responseFactory: _ =>
            {
                syncCall++;
                if (syncCall == 1)
                {
                    return new ChatResponse(new ChatMessage(ChatRole.Assistant, "one"))
                    {
                        Usage = new UsageDetails
                        {
                            InputTokenCount = 500,
                            OutputTokenCount = 20,
                            CachedInputTokenCount = 400,
                            AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cached_tokens"] = 123 }
                        }
                    };
                }

                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "two"))
                {
                    Usage = new UsageDetails
                    {
                        InputTokenCount = 300,
                        OutputTokenCount = 10,
                        AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_read_input_tokens"] = 250 }
                    }
                };
            },
            streamFactory: _ => StreamWithMultipleUsageSources());

        var tracer = new ThinkingAndActivityTracingChatClient(mixedClient);
        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "1")], Options());
        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "2")], Options());
        await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "3")], Options())) { }
        await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "4")], Options())) { }

        Assert.Equal(400L + 250L + 150L + 150L, tracer.TotalMeasuredCachedInputTokens);

        static async IAsyncEnumerable<ChatResponseUpdate> StreamWithMultipleUsageSources()
        {
            await Task.Yield();
            using var rawUsageDoc = JsonDocument.Parse("""{"prompt_tokens": 300, "completion_tokens": 30, "prompt_tokens_details": {"cached_tokens": 90}}""");
            yield return new ChatResponseUpdate(ChatRole.Assistant, "hello")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = rawUsageDoc.RootElement.Clone() }
            };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = 300,
                        OutputTokenCount = 30,
                        AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cached_tokens"] = 150 }
                    })
                ]
            };
        }

        // 4. Raw-only streaming usage fallback without UsageContent
        var rawOnlyClient = new ScriptedTelemetryChatClient(streamFactory: _ => RawOnlyUsageStream());
        var rawOnlyTracer = new ThinkingAndActivityTracingChatClient(rawOnlyClient);
        await foreach (var _ in rawOnlyTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "raw")], Options())) { }
        Assert.Equal(175L, rawOnlyTracer.TotalMeasuredCachedInputTokens);

        static async IAsyncEnumerable<ChatResponseUpdate> RawOnlyUsageStream()
        {
            await Task.Yield();
            using var doc = JsonDocument.Parse("""{"prompt_tokens": 250, "completion_tokens": 15, "prompt_tokens_details": {"cached_tokens": 175}}""");
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("ok")],
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = doc.RootElement.Clone() }
            };
        }
    }

    [Fact]
    public async Task Tracer_TracksPrefillDuration_FromProviderTimingsAndStreamingTtfcFallback()
    {
        // 1. Non-streaming with no provider timing -> 0
        var plainSyncTracer = new ThinkingAndActivityTracingChatClient(new DelayedInferenceClient(nonStreamDelayMs: 40, chunkDelayMs: 10));
        await plainSyncTracer.GetResponseAsync([new ChatMessage(ChatRole.User, "sync")], Options());
        Assert.Equal(0, plainSyncTracer.TotalPrefillDurationMs);

        // 2. Non-streaming with TimeSpan AdditionalProperties["prompt_eval_duration"] + ChatDoneResponseStream.PromptEvalDuration (ns)
        int syncCall = 0;
        var providerSyncClient = new ScriptedTelemetryChatClient(responseFactory: _ =>
        {
            syncCall++;
            if (syncCall == 1)
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "one"))
                {
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = TimeSpan.FromMilliseconds(125) }
                };
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "two"))
            {
                RawRepresentation = new ChatDoneResponseStream { PromptEvalDuration = 75_000_000 }
            };
        });
        var providerSyncTracer = new ThinkingAndActivityTracingChatClient(providerSyncClient);
        await providerSyncTracer.GetResponseAsync([new ChatMessage(ChatRole.User, "1")], Options());
        await providerSyncTracer.GetResponseAsync([new ChatMessage(ChatRole.User, "2")], Options());
        Assert.Equal(200, providerSyncTracer.TotalPrefillDurationMs);

        // 3. Streaming TTFC fallback ignores empty/role-only/usage-only chunks and stops at first non-empty content
        var ttfcClient = new ScriptedTelemetryChatClient(streamFactory: _ => DelayedMetadataThenContentStream());
        var ttfcTracer = new ThinkingAndActivityTracingChatClient(ttfcClient);
        await foreach (var _ in ttfcTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "ttfc")], Options())) { }
        Assert.InRange(ttfcTracer.TotalPrefillDurationMs, 60, ttfcTracer.TotalInferenceDurationMs);
        Assert.True(ttfcTracer.TotalInferenceDurationMs - ttfcTracer.TotalPrefillDurationMs >= 30,
            $"Expected decode time (>=30ms) after first content chunk; prefill={ttfcTracer.TotalPrefillDurationMs}ms, total={ttfcTracer.TotalInferenceDurationMs}ms.");

        // 4. Streaming TTFC also triggers on OpenAI StreamingChatToolCallUpdate deltas
#pragma warning disable OPENAI001
        var openAiToolDeltaChunk = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-ttfc",
            toolCallUpdates:
            [
                OpenAIChatModelFactory.StreamingChatToolCallUpdate(
                    index: 0,
                    toolCallId: "call_1",
                    kind: ChatToolCallKind.Function,
                    functionName: "read")
            ]);
#pragma warning restore OPENAI001
        var toolDeltaClient = new ScriptedTelemetryChatClient(streamFactory: _ => ToolDeltaStream(openAiToolDeltaChunk));
        var toolDeltaTracer = new ThinkingAndActivityTracingChatClient(toolDeltaClient);
        await foreach (var _ in toolDeltaTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "tool")], Options())) { }
        Assert.True(toolDeltaTracer.TotalPrefillDurationMs >= 45);

        // 5. Provider prompt_eval_duration on final streaming chunk overrides provisional TTFC without changing TotalInferenceDurationMs
        var overrideClient = new ScriptedTelemetryChatClient(streamFactory: _ => StreamWithFinalProviderPrefill());
        var overrideTracer = new ThinkingAndActivityTracingChatClient(overrideClient);
        await foreach (var _ in overrideTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "override")], Options())) { }
        Assert.Equal(300_000, overrideTracer.TotalPrefillDurationMs);
        Assert.True(
            overrideTracer.TotalInferenceDurationMs < overrideTracer.TotalPrefillDurationMs,
            $"Expected wall-clock TotalInferenceDurationMs ({overrideTracer.TotalInferenceDurationMs}ms) to remain below provider-reported TotalPrefillDurationMs ({overrideTracer.TotalPrefillDurationMs}ms).");

        static async IAsyncEnumerable<ChatResponseUpdate> DelayedMetadataThenContentStream()
        {
            await Task.Delay(35);
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant }; // role-only
            await Task.Delay(35);
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new UsageContent(new UsageDetails { InputTokenCount = 50 })] }; // usage-only
            await Task.Delay(35);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "first"); // first real content (~105ms)
            await Task.Delay(60);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "decode");
        }

        static async IAsyncEnumerable<ChatResponseUpdate> ToolDeltaStream(object rawUpdate)
        {
            await Task.Delay(60);
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = rawUpdate };
        }

        static async IAsyncEnumerable<ChatResponseUpdate> StreamWithFinalProviderPrefill()
        {
            await Task.Delay(25);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "chunk");
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = 300_000_000_000L }
            };
        }
    }

    [Fact]
    public async Task InMemoryCrucibleConversationCoordinator_PropagatesCachedInputTokensAndPrefillDurationMs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ncf-inmem-prefill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var coordinator = new InMemoryCrucibleConversationCoordinator(
                new SessionTranscriptService(dir, SecretRedactor.CreatePatternOnly()),
                NullLogger<InMemoryCrucibleConversationCoordinator>.Instance);
            var context = new AgentSessionContext
            {
                ForgeTask = new ForgeTask { Id = 3, Title = "T", Description = "D" },
                Workspace = new Workspace { Id = 1, Name = "W", RepositoryPath = dir },
                Profile = new AgentProfile { Id = "p", Name = "p", ModelName = "m" },
                StageId = StandardStageIds.Implementation,
                StageDirective = string.Empty,
                RequiredMode = AgentMode.Full,
                BootstrapPrompt = "hi",
                WorkspacePath = dir
            };

            // Case 1: Reported cached tokens + prefill duration
            var capture1 = new InMemoryConversationCapture(Path.Combine(dir, "t1.md"));
            using (InMemoryCrucibleConversationCoordinator.BeginCapture(capture1))
            {
                var client1 = new ScriptedTelemetryChatClient(responseFactory: _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                {
                    Usage = new UsageDetails { InputTokenCount = 400, OutputTokenCount = 40, CachedInputTokenCount = 275 },
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = TimeSpan.FromMilliseconds(185) }
                });
                var tracer1 = new ThinkingAndActivityTracingChatClient(client1);
                await tracer1.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());

                var state1 = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);
                await coordinator.SaveTranscriptAsync(
                    state1,
                    new CrucibleTranscriptRequest(context, dir, [], 500, 400, 40, AgentRunStatus.Completed, "ok", tracer1, null, null),
                    CancellationToken.None);

                Assert.NotNull(capture1.CapturedMetrics);
                Assert.Equal(275, capture1.CapturedMetrics!.CachedInputTokens);
                Assert.Equal(185, capture1.CapturedMetrics.PrefillDurationMs);
            }

            // Case 2: Omitted cached tokens -> stays null
            var capture2 = new InMemoryConversationCapture(Path.Combine(dir, "t2.md"));
            using (InMemoryCrucibleConversationCoordinator.BeginCapture(capture2))
            {
                var tracer2 = new ThinkingAndActivityTracingChatClient(new EchoClient());
                await tracer2.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());

                var state2 = await coordinator.BeginAsync(context, StandardHarnessIds.Crucible, CancellationToken.None);
                await coordinator.SaveTranscriptAsync(
                    state2,
                    new CrucibleTranscriptRequest(context, dir, [], 200, 100, 20, AgentRunStatus.Completed, "ok", tracer2, null, null),
                    CancellationToken.None);

                Assert.NotNull(capture2.CapturedMetrics);
                Assert.Null(capture2.CapturedMetrics!.CachedInputTokens);
                Assert.Equal(0, capture2.CapturedMetrics.PrefillDurationMs);
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Best-effort temp cleanup */ }
            }
        }
    }

    [Fact]
    public async Task Tracer_ProviderPrefillDuration_RejectsBareNumericStrings_HandlesFractionalJsonAndOverflow()
    {
        using var bareJsonNumberStringDoc = JsonDocument.Parse("""{"v":"500"}""");
        using var colonJsonStringDoc = JsonDocument.Parse("""{"v":"00:00:00.150"}""");
        using var fractionalJsonDoc = JsonDocument.Parse("""{"v":125000000.5}""");

        int call = 0;
        var client = new ScriptedTelemetryChatClient(responseFactory: _ =>
        {
            call++;
            object rawPrefill = call switch
            {
                1 => "500",
                2 => bareJsonNumberStringDoc.RootElement.GetProperty("v").Clone(),
                3 => 1e25,
                4 => double.PositiveInfinity,
                5 => double.NaN,
                6 => "00:00:00.150",
                7 => colonJsonStringDoc.RootElement.GetProperty("v").Clone(),
                _ => fractionalJsonDoc.RootElement.GetProperty("v").Clone()
            };

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, $"resp-{call}"))
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["prompt_eval_duration"] = rawPrefill }
            };
        });

        var tracer = new ThinkingAndActivityTracingChatClient(client);

        // Calls 1..5: bare numeric strings and huge/non-finite doubles are safely ignored
        for (int i = 0; i < 5; i++)
        {
            await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, $"bad-{i}")], Options());
        }
        Assert.Equal(0, tracer.TotalPrefillDurationMs);

        // Calls 6..8: valid colon TimeSpan strings + fractional JSON number accumulate (150 + 150 + 125 = 425 ms)
        for (int i = 0; i < 3; i++)
        {
            await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, $"good-{i}")], Options());
        }
        Assert.Equal(425, tracer.TotalPrefillDurationMs);
    }

    [Fact]
    public async Task Tracer_StreamingCachedInputTokens_UpdatesAcrossRawUsageChunks_AndPreservesUsageContentPrecedence()
    {
        // Case 1: Intermediate raw usage with cached_tokens: 0 -> later raw usage with 175 -> trailing usage without cached_tokens
        var rawMultiChunkClient = new ScriptedTelemetryChatClient(streamFactory: _ => MultiChunkRawUsageStream());
        var rawMultiTracer = new ThinkingAndActivityTracingChatClient(rawMultiChunkClient);
        await foreach (var _ in rawMultiTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "raw-multi")], Options())) { }
        Assert.Equal(175L, rawMultiTracer.TotalMeasuredCachedInputTokens);

        // Case 2: UsageContent cached tokens arrive before trailing raw usage chunk -> UsageContent value (240) is preserved
        var usageContentFirstClient = new ScriptedTelemetryChatClient(streamFactory: _ => UsageContentThenRawUsageStream());
        var usageContentFirstTracer = new ThinkingAndActivityTracingChatClient(usageContentFirstClient);
        await foreach (var _ in usageContentFirstTracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "uc-first")], Options())) { }
        Assert.Equal(240L, usageContentFirstTracer.TotalMeasuredCachedInputTokens);

        static async IAsyncEnumerable<ChatResponseUpdate> MultiChunkRawUsageStream()
        {
            await Task.Yield();
            using var doc1 = JsonDocument.Parse("""{"prompt_tokens": 100, "completion_tokens": 5, "prompt_tokens_details": {"cached_tokens": 0}}""");
            using var doc2 = JsonDocument.Parse("""{"prompt_tokens": 250, "completion_tokens": 15, "prompt_tokens_details": {"cached_tokens": 175}}""");
            using var doc3 = JsonDocument.Parse("""{"prompt_tokens": 250, "completion_tokens": 15}""");

            yield return new ChatResponseUpdate(ChatRole.Assistant, "part1")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = doc1.RootElement.Clone() }
            };
            yield return new ChatResponseUpdate(ChatRole.Assistant, "part2")
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = doc2.RootElement.Clone() }
            };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = doc3.RootElement.Clone() }
            };
        }

        static async IAsyncEnumerable<ChatResponseUpdate> UsageContentThenRawUsageStream()
        {
            await Task.Yield();
            using var trailingRaw = JsonDocument.Parse("""{"prompt_tokens": 400, "completion_tokens": 20, "prompt_tokens_details": {"cached_tokens": 50}}""");

            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new TextContent("answer"),
                    new UsageContent(new UsageDetails { InputTokenCount = 400, OutputTokenCount = 20, CachedInputTokenCount = 240 })
                ]
            };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = trailingRaw.RootElement.Clone() }
            };
        }
    }

    [Fact]
    public async Task Tracer_OpenAiChatTokenUsagePatchCostAndCachedTokens_AccumulateAcrossStreamingAndNonStreaming()
    {
        var nonStreamTokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":1000,"completion_tokens":120,"total_tokens":1120,"prompt_tokens_details":{"cached_tokens":450},"cost":0.0042}"""));
        Assert.NotNull(nonStreamTokenUsage);

#pragma warning disable OPENAI001
        var nonStreamCompletion = OpenAIChatModelFactory.ChatCompletion(
            id: "chatcmpl-1",
            model: "anthropic/claude-sonnet-4",
            usage: nonStreamTokenUsage);

        var streamTokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":800,"completion_tokens":80,"total_tokens":880,"prompt_tokens_details":{"cached_tokens":300},"cost":"0.0028"}"""));
        Assert.NotNull(streamTokenUsage);

        var streamChunkWithUsage = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-2",
            model: "anthropic/claude-sonnet-4",
            usage: streamTokenUsage);
#pragma warning restore OPENAI001

        int callCount = 0;
        var client = new ScriptedTelemetryChatClient(
            responseFactory: _ =>
            {
                callCount++;
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "non-stream"))
                {
                    RawRepresentation = nonStreamCompletion,
                    Usage = new UsageDetails
                    {
                        InputTokenCount = 1000,
                        OutputTokenCount = 120,
                        CachedInputTokenCount = 450
                    }
                };
            },
            streamFactory: _ => StreamWithPatchCost(streamChunkWithUsage));

        var tracer = new ThinkingAndActivityTracingChatClient(client);

        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], Options());
        Assert.Equal(450L, tracer.TotalMeasuredCachedInputTokens);

        await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")], Options())) { }
        Assert.Equal(750L, tracer.TotalMeasuredCachedInputTokens);

        static async IAsyncEnumerable<ChatResponseUpdate> StreamWithPatchCost(object rawUpdate)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "streamed");
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = rawUpdate,
                Contents =
                [
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = 800,
                        OutputTokenCount = 80,
                        CachedInputTokenCount = 300
                    })
                    {
                        RawRepresentation = (rawUpdate as OpenAI.Chat.StreamingChatCompletionUpdate)?.Usage
                    }
                ]
            };
        }
    }

    [Fact]
    public void OpenAiUsageMetadataExtractor_UnwrapsChatResponseAndUpdate_AndRejectsInvalidPatchCostStrings()
    {
        var tokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":500,"completion_tokens":50,"total_tokens":550,"prompt_tokens_details":{"cached_tokens":125},"cost":0.0033}"""));
        Assert.NotNull(tokenUsage);

        var negativeCostUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":500,"completion_tokens":50,"total_tokens":550,"cost":"-0.01"}"""));
        Assert.NotNull(negativeCostUsage);

        var nonNumericCostUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":500,"completion_tokens":50,"total_tokens":550,"cost":"n/a"}"""));
        Assert.NotNull(nonNumericCostUsage);

#pragma warning disable OPENAI001
        var completion = OpenAIChatModelFactory.ChatCompletion(id: "c1", model: "gpt-4o", usage: tokenUsage);
        var streamUpdate = OpenAIChatModelFactory.StreamingChatCompletionUpdate(completionId: "c2", model: "gpt-4o", usage: tokenUsage);
#pragma warning restore OPENAI001

        var wrappedResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { RawRepresentation = completion };
        var wrappedUpdate = new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = streamUpdate };

        Assert.Equal(125L, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, wrappedResponse));
        Assert.Equal(0.0033m, OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(wrappedResponse, null));
        Assert.Equal(125L, OpenAiUsageMetadataExtractor.ExtractCachedInputTokens(null, null, wrappedUpdate));
        Assert.Equal(0.0033m, OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(wrappedUpdate, null));

        Assert.Null(OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(negativeCostUsage, null));
        Assert.Null(OpenAiUsageMetadataExtractor.ExtractProviderReportedCostUsd(nonNumericCostUsage, null));
    }

    [Fact]
    public async Task Tracer_ClampsCachedTokensPerCall_ExtractsFromMessageUsageContent_AndTracksMixedPricedUnpricedCalls()
    {
        int nonStreamCall = 0;

        var client = new ScriptedTelemetryChatClient(
            responseFactory: _ =>
            {
                nonStreamCall++;
                if (nonStreamCall == 1)
                {
                    // Call 1: bogus cached tokens (500 > 100 input) inside Message UsageContent + empty UsageContent.AdditionalProperties
                    // with fallback cached tokens on response.AdditionalProperties when UsageDetails lacks cached count.
                    var uc = new UsageContent(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 20 })
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary()
                    };
                    var msg = new ChatMessage(ChatRole.Assistant, [new TextContent("call1"), uc]);
                    using var usageDoc = JsonDocument.Parse("""{"prompt_tokens":100,"completion_tokens":20,"prompt_tokens_details":{"cached_tokens":500},"cost":0.0025}""");
                    return new ChatResponse(msg)
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            ["usage"] = usageDoc.RootElement.Clone()
                        }
                    };
                }

                // Call 2: unpriced call with UsageContent inside Messages (cached 40, no provider cost)
                var uc2 = new UsageContent(new UsageDetails { InputTokenCount = 200, OutputTokenCount = 40, CachedInputTokenCount = 40 });
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("call2"), uc2]));
            },
            streamFactory: _ => StreamWithExcessCachedTokens());

        var tracer = new ThinkingAndActivityTracingChatClient(client);

        // Call 1: 100 input, cached clamped from 500 -> 100
        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "1")], Options());
        Assert.Equal(100L, tracer.TotalMeasuredCachedInputTokens);

        // Call 2: 200 input, 40 cached
        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "2")], Options());
        Assert.Equal(140L, tracer.TotalMeasuredCachedInputTokens);

        // Call 3 (streaming): 150 input, bogus 900 cached -> clamped to 150
        await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "3")], Options())) { }
        Assert.Equal(290L, tracer.TotalMeasuredCachedInputTokens);

        static async IAsyncEnumerable<ChatResponseUpdate> StreamWithExcessCachedTokens()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = 150,
                        OutputTokenCount = 30,
                        CachedInputTokenCount = 900
                    })
                ]
            };
        }
    }

    [Fact]
    public async Task Tracer_ZeroPromptTokensClampsCachedTokens_AndNullDetailsUsageContentExtractsRawCachedTokens()
    {
        Assert.Equal(0L, OpenAiUsageMetadataExtractor.ClampCachedInputTokens(500, 0));
        Assert.Equal(500L, OpenAiUsageMetadataExtractor.ClampCachedInputTokens(500, null));

        var rawTokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":300,"completion_tokens":25,"total_tokens":325,"prompt_tokens_details":{"cached_tokens":120}}"""));
        Assert.NotNull(rawTokenUsage);

        var client = new ScriptedTelemetryChatClient(
            responseFactory: _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "zero-prompt"))
            {
                Usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = 5, CachedInputTokenCount = 200 }
            },
            streamFactory: _ => NullDetailsUsageContentStream(rawTokenUsage));

        var tracer = new ThinkingAndActivityTracingChatClient(client);

        // Non-streaming call with explicit InputTokenCount == 0 clamps cached tokens to 0
        await tracer.GetResponseAsync([new ChatMessage(ChatRole.User, "1")], Options());
        Assert.Equal(0L, tracer.TotalMeasuredCachedInputTokens);

        // Streaming UsageContent with Details == null still extracts cached_tokens from RawRepresentation
        await foreach (var _ in tracer.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "2")], Options())) { }
        Assert.Equal(120L, tracer.TotalMeasuredCachedInputTokens);

        static async IAsyncEnumerable<ChatResponseUpdate> NullDetailsUsageContentStream(ChatTokenUsage usage)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent { RawRepresentation = usage }]
            };
        }
    }
}
