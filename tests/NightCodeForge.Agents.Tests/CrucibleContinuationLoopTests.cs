using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Crucible;
using NightCodeForge.Agents.Crucible.ChatClients;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Streaming;
using Xunit;

namespace NightCodeForge.Agents.Tests;

public class CrucibleContinuationLoopTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "crucible-cont-" + Guid.NewGuid().ToString("N"));

    public CrucibleContinuationLoopTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Func<IEnumerable<ChatMessage>, int, IAsyncEnumerable<ChatResponseUpdate>> _handler;
        private readonly Func<IEnumerable<ChatMessage>, int, Task<ChatResponse>>? _nonStreamingHandler;
        private int _calls;

        public ScriptedChatClient(
            Func<IEnumerable<ChatMessage>, int, IAsyncEnumerable<ChatResponseUpdate>> handler,
            Func<IEnumerable<ChatMessage>, int, Task<ChatResponse>>? nonStreamingHandler = null)
        {
            _handler = handler;
            _nonStreamingHandler = nonStreamingHandler;
        }

        public int Calls => _calls;
        public int StreamingCalls { get; private set; }
        public int NonStreamingCalls { get; private set; }
        public List<List<ChatMessage>> Requests { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (_nonStreamingHandler == null)
            {
                throw new NotImplementedException();
            }

            NonStreamingCalls++;
            var list = chatMessages.ToList();
            lock (Requests) Requests.Add(list);
            return _nonStreamingHandler(list, Interlocked.Increment(ref _calls));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            var list = chatMessages.ToList();
            lock (Requests) Requests.Add(list);
            return _handler(list, Interlocked.Increment(ref _calls));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private AgentSessionContext NewContext(
        string stageId = StandardStageIds.CodeReviewAndFix,
        string? serializedStateJson = null,
        AgentMode requiredMode = AgentMode.Full) => new()
    {
        ForgeTask = new ForgeTask { Id = 301, Title = "Continuation task", Description = "Implement" },
        Workspace = new Workspace { Id = 1, RepositoryPath = _tempDir },
        Profile = new AgentProfile { Id = "dev", Mode = AgentMode.Full },
        StageId = stageId,
        RequiredMode = requiredMode,
        WorkspacePath = _tempDir,
        SerializedStateJson = serializedStateJson
    };

    private static async IAsyncEnumerable<ChatResponseUpdate> Text(string text, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new TextContent(text)] };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ReasoningOnly(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new TextReasoningContent(text)] };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToolCall(string callId, string name, IDictionary<string, object?> args)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new FunctionCallContent(callId, name, args)] };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> EmptyWithUsage(ChatFinishReason? finishReason = null, int inputTokens = 100, int outputTokens = 8192)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new UsageContent(new UsageDetails { InputTokenCount = inputTokens, OutputTokenCount = outputTokens })],
            FinishReason = finishReason
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> EmptyStream()
    {
        await Task.Yield();
        yield break;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> EmptyZeroAiContent(ChatFinishReason? finishReason)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            FinishReason = finishReason
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextWithFinishReason(string text, ChatFinishReason? finishReason)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent(text)],
            FinishReason = finishReason
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToolCallWithTrailingReasoning(
        string callId,
        string name,
        IDictionary<string, object?> args,
        string trailingReasoning)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new FunctionCallContent(callId, name, args)] };
        yield return new ChatResponseUpdate { Contents = [new TextReasoningContent(trailingReasoning)] };
    }

    private static (IAgentActivityStreamer Streamer, List<AgentActivityEvent> Events) CreateCapturingStreamer()
    {
        var activityEvents = new List<AgentActivityEvent>();
        var streamerMock = new Moq.Mock<IAgentActivityStreamer>();
        streamerMock
            .Setup(s => s.BroadcastAsync(Moq.It.IsAny<AgentActivityEvent>(), Moq.It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((evt, _) =>
            {
                lock (activityEvents) activityEvents.Add(evt);
            })
            .Returns(Task.CompletedTask);
        return (streamerMock.Object, activityEvents);
    }

    [Fact]
    public async Task TruncatedTurn_IsNudged_AndStageContinuesToCompletion()
    {
        var client = new ScriptedChatClient((messages, call) => call == 1
            ? Text("Next steps:\n   - \\")
            : Text("All work is implemented and verified."));

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(2, client.Calls);
        Assert.Contains(client.Requests[1], m => m.Role == ChatRole.User && m.Text.Contains("interrupted mid-thought"));
        Assert.Contains("All work is implemented", result.Summary);
    }

    [Fact]
    public async Task ReasoningOnlyTurn_IsTreatedAsTruncated()
    {
        var client = new ScriptedChatClient((messages, call) => call == 1
            ? ReasoningOnly("I should now call the edit tool to")
            : Text("Done."));

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task RepeatedTruncation_TripsCircuitBreaker()
    {
        var client = new ScriptedChatClient((messages, call) => Text("```csharp\nvar x = 1;"));

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(CrucibleAgentHarness.MaxConsecutiveTruncationNudges + 1, client.Calls);
        Assert.Contains("truncated", result.Error ?? result.Summary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CleanCompletion_DoesNotNudge()
    {
        var client = new ScriptedChatClient((messages, call) => Text("Implementation complete. All tests pass."));

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task ToolCallInPass_ResetsConsecutiveTruncationCounter()
    {
        var sampleFile = Path.Combine(_tempDir, "Sample.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Sample {}");

        // Calls 1..3: 3 consecutive truncated turns (reaches MaxConsecutiveTruncationNudges = 3).
        // Call 4: executes a tool call ('read'), then Call 5 (in the same MAF pass) ends truncated again.
        // Because Call 4 executed a tool call, consecutiveTruncationNudges was reset to 0 before evaluating Call 5!
        // Call 6: completes cleanly.
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("Step 1:\n   - \\"),
            2 => Text("Step 2:\n   - \\"),
            3 => Text("Step 3:\n   - \\"),
            4 => ToolCall("call-read-1", "read", new Dictionary<string, object?> { ["filePath"] = "Sample.cs" }),
            5 => Text("After reading, next I will"),
            _ => Text("Implementation complete and verified.")
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(6, client.Calls);
        Assert.Contains("Implementation complete", result.Summary);
    }

    [Fact]
    public async Task TruncatedTurn_WhenTurnBudgetExhausted_FailsImmediately()
    {
        var client = new ScriptedChatClient((messages, call) => Text("Next, I will"));

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();
        var ctx = NewContext();
        ctx.Profile.MaxTurns = 2;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(2, client.Calls);
        Assert.Contains("turn budget", result.Error ?? result.Summary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("All done.", false)]
    [InlineData("Updated `Foo`", false)]
    [InlineData("Result is **good**", false)]
    [InlineData("```cs\ncode\n```\nDone.", false)]
    [InlineData("Here is the code:\n```csharp\nprivate const char Backtick = '`';\n```\nAll done.", false)]
    [InlineData("```cs\ncode", true)]
    [InlineData("Probe `abc", true)]
    [InlineData("   - \\", true)]
    [InlineData("3.", true)]
    [InlineData("Next, I will", true)]
    [InlineData("<tool_call>\n<function=bash>", true)]
    [InlineData("<tool_call>x</tool_call> done.", false)]
    public void IsTruncated_Text(string? text, bool expected)
        => Assert.Equal(expected, InterruptedGenerationDetector.IsTruncated(text));

    [Fact]
    public void IsTruncated_Message_ReasoningOnly_IsTruncated()
    {
        var msg = new ChatMessage(ChatRole.Assistant, new List<AIContent> { new TextReasoningContent("thinking") });
        Assert.True(InterruptedGenerationDetector.IsTruncated(msg));
    }

    [Fact]
    public void IsTruncated_Message_WithToolCall_IsNotTruncated()
    {
        var msg = new ChatMessage(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent("1", "bash"), new TextReasoningContent("x") });
        Assert.False(InterruptedGenerationDetector.IsTruncated(msg));
    }

    [Fact]
    public void IsTruncated_Message_EmptyWhitespaceUsageOnly_AndNullSemantics()
    {
        Assert.False(InterruptedGenerationDetector.IsTruncated((ChatMessage?)null));
        Assert.True(InterruptedGenerationDetector.IsTruncated(new ChatMessage(ChatRole.Assistant, new List<AIContent>())));
        Assert.True(InterruptedGenerationDetector.IsTruncated(new ChatMessage(ChatRole.Assistant, "   \r\n\t  ")));
        Assert.True(InterruptedGenerationDetector.IsTruncated(new ChatMessage(ChatRole.Assistant, [new UsageContent(new UsageDetails { OutputTokenCount = 50 })])));
        Assert.False(InterruptedGenerationDetector.IsTruncated(new ChatMessage(ChatRole.Assistant, "Implementation complete.")));

        Assert.Equal(
            InterruptedPassReason.FinishReasonLength,
            InterruptedGenerationDetector.EvaluatePass(null, ChatFinishReason.Length, finalCallHasSubstantiveOutput: false));
        Assert.Equal(
            InterruptedPassReason.FinishReasonLength,
            InterruptedGenerationDetector.EvaluatePass(new ChatMessage(ChatRole.Assistant, "Complete sentence."), ChatFinishReason.Length, finalCallHasSubstantiveOutput: true));
        Assert.Equal(
            InterruptedPassReason.EmptyAssistantPass,
            InterruptedGenerationDetector.EvaluatePass(null, ChatFinishReason.Stop, finalCallHasSubstantiveOutput: false));
        Assert.Equal(
            InterruptedPassReason.EmptyAssistantPass,
            InterruptedGenerationDetector.EvaluatePass(null, null, finalCallHasSubstantiveOutput: false));
        Assert.Equal(
            InterruptedPassReason.None,
            InterruptedGenerationDetector.EvaluatePass(new ChatMessage(ChatRole.Assistant, "All done."), ChatFinishReason.Stop, finalCallHasSubstantiveOutput: true));
    }

    [Fact]
    public async Task StreamingEmptyUsageOnlyWithFinishReasonLength_NudgesAndRecovers()
    {
        var (streamer, activityEvents) = CreateCapturingStreamer();

        var client = new ScriptedChatClient((messages, call) => call == 1
            ? EmptyWithUsage(ChatFinishReason.Length)
            : Text("Recovered and completed."));

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository(),
            ActivityStreamer = streamer
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(2, client.Calls);
        Assert.Contains(client.Requests[1], m => m.Role == ChatRole.User && m.Text.Contains("interrupted mid-thought"));
        Assert.DoesNotContain(client.Requests[1], m => m.Role == ChatRole.Assistant && string.IsNullOrWhiteSpace(m.Text));
        Assert.Contains(activityEvents, e => e.Kind == AgentActivityKind.Notice && e.Content.Contains("finish_reason: length", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Recovered and completed", result.Summary);
    }

    [Fact]
    public async Task StreamingZeroUpdatesEmptyPass_RepeatsUntilCircuitBreakerFails()
    {
        var client = new ScriptedChatClient((messages, call) => EmptyStream());

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository()
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(CrucibleAgentHarness.MaxConsecutiveTruncationNudges + 1, client.Calls);
        Assert.Contains("empty", result.Error ?? result.Summary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamingZeroAiContentWithFinishReasonLength_RepeatsUntilCircuitBreakerFails()
    {
        var client = new ScriptedChatClient((messages, call) => EmptyZeroAiContent(ChatFinishReason.Length));

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository()
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(CrucibleAgentHarness.MaxConsecutiveTruncationNudges + 1, client.Calls);
        Assert.Contains("finish_reason: length", result.Error ?? result.Summary ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NonStreamingFallback_ObservesFinishReasonLength_WhenMessagesEmpty_AndResetsStreamingPerPass()
    {
        var (streamer, activityEvents) = CreateCapturingStreamer();

        var client = new ScriptedChatClient(
            handler: (messages, call) =>
            {
                if (call == 1)
                {
                    throw new NotImplementedException("Streaming disabled on first pass");
                }

                return Text("Recovered cleanly via streaming on pass 2.");
            },
            nonStreamingHandler: (messages, call) => Task.FromResult(new ChatResponse(new List<ChatMessage>())
            {
                FinishReason = ChatFinishReason.Length,
                Usage = new UsageDetails { InputTokenCount = 200, OutputTokenCount = 8192 }
            }));

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository(),
            ActivityStreamer = streamer
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(3, client.Calls);
        Assert.Equal(2, client.StreamingCalls);
        Assert.Equal(1, client.NonStreamingCalls);
        Assert.Contains(activityEvents, e => e.Kind == AgentActivityKind.Notice && e.Content.Contains("finish_reason: length", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(client.Requests[2], m => m.Role == ChatRole.User && string.Equals(m.Text?.Trim(), CrucibleAgentHarness.TruncationContinuationPrompt, StringComparison.Ordinal));
        Assert.DoesNotContain(client.Requests[2], m => m.Role == ChatRole.Assistant && !PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent(m.Contents));
        Assert.Contains("Recovered cleanly via streaming on pass 2", result.Summary);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("stop")]
    public async Task EmptyFinalCallAfterPriorToolCall_StillNudgesInsteadOfCompleting(string finalReasonValue)
    {
        var sampleFile = Path.Combine(_tempDir, "Target.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Target {}");

        var (streamer, activityEvents) = CreateCapturingStreamer();
        var finishReason = finalReasonValue == "length" ? ChatFinishReason.Length : ChatFinishReason.Stop;

        // Calls 1..3: 3 truncated passes (reaches MaxConsecutiveTruncationNudges = 3).
        // Call 4: executes 'read' tool (resets consecutiveTruncationNudges to 0).
        // Call 5 (same pass after tool result): emits 0 visible text & 0 tool calls -> MUST nudge, NOT complete!
        // Call 6: completes cleanly.
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("Step 1:\n   - \\"),
            2 => Text("Step 2:\n   - \\"),
            3 => Text("Step 3:\n   - \\"),
            4 => ToolCall("call-read-1", "read", new Dictionary<string, object?> { ["filePath"] = "Target.cs" }),
            5 => EmptyWithUsage(finishReason),
            _ => Text("Final verified summary.")
        });

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository(),
            ActivityStreamer = streamer
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(6, client.Calls);
        var expectedNoticeFragment = finalReasonValue == "length" ? "finish_reason: length" : "empty assistant pass";
        Assert.Contains(activityEvents, e => e.Kind == AgentActivityKind.Notice && e.Content.Contains(expectedNoticeFragment, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Final verified summary", result.Summary);
    }

    [Fact]
    public async Task StreamingCompleteTextWithFinishReasonLength_StillNudgesAndRecovers()
    {
        var (streamer, activityEvents) = CreateCapturingStreamer();

        var client = new ScriptedChatClient((messages, call) => call == 1
            ? TextWithFinishReason("Updated Target.cs.", ChatFinishReason.Length)
            : TextWithFinishReason("Verified and complete.", ChatFinishReason.Stop));

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository(),
            ActivityStreamer = streamer
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(2, client.Calls);
        Assert.Contains(activityEvents, e => e.Kind == AgentActivityKind.Notice && e.Content.Contains("finish_reason: length", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Verified and complete", result.Summary);
    }

    [Theory]
    [InlineData("length", "finish_reason: length")]
    [InlineData("empty", "empty assistant pass")]
    public async Task InterruptedPass_WhenTurnBudgetExhausted_FailsImmediatelyWithClearReason(string mode, string expectedReasonFragment)
    {
        var client = new ScriptedChatClient((messages, call) => mode == "length"
            ? EmptyWithUsage(ChatFinishReason.Length)
            : EmptyStream());

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository()
        }.Build();
        var ctx = NewContext();
        ctx.Profile.MaxTurns = 2;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(2, client.Calls);
        var message = result.Error ?? result.Summary ?? string.Empty;
        Assert.Contains("turn budget", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedReasonFragment, message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StrayReasoningAfterToolCallBeforeToolResult_DoesNotLeakIntoPostToolAssistantMessage()
    {
        var sampleFile = Path.Combine(_tempDir, "Target.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Target {}");

        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => ToolCallWithTrailingReasoning(
                "call-read-1",
                "read",
                new Dictionary<string, object?> { ["filePath"] = "Target.cs" },
                "stray reasoning after tool call"),
            2 => EmptyWithUsage(ChatFinishReason.Stop),
            _ => Text("Recovered cleanly.")
        });

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository()
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(3, client.Calls);
        Assert.Contains("Recovered cleanly", result.Summary);

        var postNudgeRequest = client.Requests[2];
        var continuationIndex = postNudgeRequest.FindIndex(m =>
            m.Role == ChatRole.User &&
            string.Equals(m.Text?.Trim(), CrucibleAgentHarness.TruncationContinuationPrompt, StringComparison.Ordinal));
        Assert.True(continuationIndex > 0);
        Assert.Equal(ChatRole.Tool, postNudgeRequest[continuationIndex - 1].Role);
        Assert.DoesNotContain(
            postNudgeRequest.Skip(continuationIndex - 1),
            m => m.Role == ChatRole.Assistant);
    }

    [Fact]
    public async Task ConsecutiveEmptyAndWhitespacePasses_DoNotStackContinuationPrompts_AndFailFast()
    {
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("   \n\t  "),
            2 => EmptyWithUsage(ChatFinishReason.Length),
            _ => EmptyStream()
        });

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = new InMemoryTaskRepository()
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(CrucibleAgentHarness.MaxConsecutiveTruncationNudges + 1, client.Calls);

        // Verify no outbound request has consecutive duplicate TruncationContinuationPrompt user messages
        // and no empty/whitespace/usage-only assistant message was persisted.
        foreach (var request in client.Requests)
        {
            Assert.DoesNotContain(
                request,
                m => m.Role == ChatRole.Assistant && !PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent(m.Contents));

            var continuationCount = request.Count(m =>
                m.Role == ChatRole.User &&
                string.Equals(m.Text?.Trim(), CrucibleAgentHarness.TruncationContinuationPrompt, StringComparison.Ordinal));
            Assert.True(continuationCount <= 1, $"Expected at most 1 continuation prompt in outbound history, found {continuationCount}.");
        }
    }

    [Fact]
    public async Task PerServiceCallPersistingClient_OmitsEmptyAndUsageOnlyMessages_AcrossBothSyncAndStreaming()
    {
        var persistedSnapshots = new List<IReadOnlyList<ChatMessage>>();
        var inner = new ScriptedChatClient(
            handler: (messages, call) => call switch
            {
                1 => EmptyWithUsage(ChatFinishReason.Length),
                2 => TextWithUsage("Valid streamed response."),
                _ => EmptyStream()
            },
            nonStreamingHandler: (messages, call) => call switch
            {
                3 => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new UsageContent(new UsageDetails { OutputTokenCount = 12 })]))),
                _ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new TextContent("Valid sync response."), new UsageContent(new UsageDetails { OutputTokenCount = 24 })])))
            });

        var persisting = new PerServiceCallChatHistoryPersistingChatClient(
            inner,
            history =>
            {
                persistedSnapshots.Add(history.ToList());
                return Task.CompletedTask;
            },
            NullLogger.Instance);

        var input = new[] { new ChatMessage(ChatRole.User, "Hello") };

        // 1. Streaming UsageContent-only -> omitted
        await foreach (var _ in persisting.GetStreamingResponseAsync(input)) { }
        Assert.Single(persistedSnapshots[0]); // only user prompt

        // 2. Streaming Text + Usage -> text kept, UsageContent stripped
        await foreach (var _ in persisting.GetStreamingResponseAsync(input)) { }
        Assert.Equal(2, persistedSnapshots[1].Count);
        Assert.Equal("Valid streamed response.", persistedSnapshots[1][1].Text);
        Assert.DoesNotContain(persistedSnapshots[1][1].Contents, c => c is UsageContent);

        // 3. Sync UsageContent-only -> omitted
        var syncEmptyResp = await persisting.GetResponseAsync(input);
        Assert.Single(persistedSnapshots[2]);
        Assert.Single(syncEmptyResp.Messages[0].Contents); // original response untouched

        // 4. Sync Text + Usage -> text kept, UsageContent stripped
        var syncValidResp = await persisting.GetResponseAsync(input);
        Assert.Equal(2, persistedSnapshots[3].Count);
        Assert.Equal("Valid sync response.", persistedSnapshots[3][1].Text);
        Assert.DoesNotContain(persistedSnapshots[3][1].Contents, c => c is UsageContent);
        Assert.Equal(2, syncValidResp.Messages[0].Contents.Count); // original response untouched
    }

    [Fact]
    public async Task HasMeaningfulAssistantContent_AndPersistence_HandlesNullWhitespaceAndEmptyContents()
    {
        Assert.False(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent(null));
        Assert.False(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([null!]));
        Assert.False(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new UsageContent(new UsageDetails { OutputTokenCount = 10 })]));
        Assert.False(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new TextContent("  \r\n\t ")]));
        Assert.False(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new TextReasoningContent("   ")]));

        Assert.True(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new FunctionCallContent("1", "read")]));
        Assert.True(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new TextContent("ok")]));
        Assert.True(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new TextReasoningContent("thought")]));
        Assert.True(PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent([new DataContent(new byte[] { 1 }, "application/octet-stream")]));

        var persistedSnapshots = new List<IReadOnlyList<ChatMessage>>();
        var inner = new ScriptedChatClient(
            handler: (messages, call) => call switch
            {
                1 => Text("  \r\n\t "),
                _ => EmptyStream()
            },
            nonStreamingHandler: (messages, call) => call switch
            {
                3 => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("   \t  ")]))),
                _ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new List<AIContent> { null! })))
            });

        var persisting = new PerServiceCallChatHistoryPersistingChatClient(
            inner,
            history =>
            {
                persistedSnapshots.Add(history.ToList());
                return Task.CompletedTask;
            },
            NullLogger.Instance);

        var input = new[] { new ChatMessage(ChatRole.User, "Hello") };

        // 1. Streaming whitespace-only TextContent -> omitted
        await foreach (var _ in persisting.GetStreamingResponseAsync(input)) { }
        Assert.Single(persistedSnapshots[0]);

        // 2. Streaming empty stream -> omitted
        await foreach (var _ in persisting.GetStreamingResponseAsync(input)) { }
        Assert.Single(persistedSnapshots[1]);

        // 3. Sync whitespace-only TextContent -> omitted
        await persisting.GetResponseAsync(input);
        Assert.Single(persistedSnapshots[2]);

        // 4. Sync null AIContent entry -> omitted without crashing
        await persisting.GetResponseAsync(input);
        Assert.Single(persistedSnapshots[3]);
    }

    [Fact]
    public void StripTrailingEmptyAssistantMessages_StripsEmptyWhitespaceAndUsageOnly_PreservesMeaningful()
    {
        var meaningful = new ChatMessage(ChatRole.Assistant, "Real response.");
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "Prompt"),
            meaningful,
            new(ChatRole.Assistant, new List<AIContent>()),
            new(ChatRole.Assistant, "  \n\t "),
            new(ChatRole.Assistant, [new UsageContent(new UsageDetails { OutputTokenCount = 42 })])
        };

        CrucibleAgentHarness.StripTrailingEmptyAssistantMessages(history);

        Assert.Equal(2, history.Count);
        Assert.Same(meaningful, history[1]);
    }

    [Fact]
    public void EvaluatePass_UnexecutedToolCall_TriggersInterruption_UnlessFinishReasonLength()
    {
        var toolCallMsg = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "edit")]);

        Assert.Equal(
            InterruptedPassReason.UnexecutedToolCall,
            InterruptedGenerationDetector.EvaluatePass(
                toolCallMsg,
                ChatFinishReason.Stop,
                finalCallHasSubstantiveOutput: true,
                finalCallHasUnexecutedToolCall: true));

        Assert.Equal(
            InterruptedPassReason.FinishReasonLength,
            InterruptedGenerationDetector.EvaluatePass(
                toolCallMsg,
                ChatFinishReason.Length,
                finalCallHasSubstantiveOutput: true,
                finalCallHasUnexecutedToolCall: true));

        Assert.True(InterruptedGenerationDetector.IsTruncated(
            toolCallMsg,
            ChatFinishReason.Stop,
            finalCallHasSubstantiveOutput: true,
            finalCallHasUnexecutedToolCall: true));
    }

    [Fact]
    public async Task UnexecutedToolCallAtMaxTurns_FailsFastInsteadOfCompleting_AndSanitizesOrphanToolTurn()
    {
        var sampleFile = Path.Combine(_tempDir, "Target.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Target {}");

        var repo = new InMemoryTaskRepository();
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => ToolCall("call-read-1", "read", new Dictionary<string, object?> { ["filePath"] = "Target.cs" }),
            2 => ToolCall("call-read-2", "read", new Dictionary<string, object?> { ["filePath"] = "Target.cs" }),
            _ => ToolCall("call-edit-3", "edit", new Dictionary<string, object?> { ["filePath"] = "Target.cs", ["oldString"] = "Target", ["newString"] = "Updated" })
        });

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = repo
        }.Build();
        var ctx = NewContext();
        ctx.Profile.MaxTurns = 2;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(3, client.Calls);
        var message = result.Error ?? result.Summary ?? string.Empty;
        Assert.Contains("turn budget", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unexecuted tool call", message, StringComparison.OrdinalIgnoreCase);

        Assert.False(string.IsNullOrWhiteSpace(result.UpdatedState));
        var restored = CrucibleAgentHarness.DeserializeSession(result.UpdatedState!);
        Assert.DoesNotContain(
            restored,
            m => m.Contents.OfType<FunctionCallContent>().Any(fc => fc.CallId == "call-edit-3"));

        var turns = repo.GetAllConversationTurns();
        Assert.DoesNotContain(
            turns,
            t => t.Role == StageTurnRole.Tool && t.MetadataJson?.Contains("call-edit-3", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task UnexecutedToolCallAfterToolExecutionAtMaxTurns_StillFailsFast_AndSanitizesOrphanToolTurn()
    {
        var sampleFile = Path.Combine(_tempDir, "Target.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Target {}");

        var repo = new InMemoryTaskRepository();
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("Step 1:\n   - \\"),
            2 => Text("Step 2:\n   - \\"),
            3 => Text("Step 3:\n   - \\"),
            4 => ToolCall("call-read-4", "read", new Dictionary<string, object?> { ["filePath"] = "Target.cs" }),
            _ => ToolCall("call-unexecuted-5", "edit", new Dictionary<string, object?> { ["filePath"] = "Target.cs", ["oldString"] = "Target", ["newString"] = "Updated" })
        });

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = repo
        }.Build();
        var ctx = NewContext();
        ctx.Profile.MaxTurns = 4;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(5, client.Calls);
        var message = result.Error ?? result.Summary ?? string.Empty;
        Assert.Contains("turn budget", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unexecuted tool call", message, StringComparison.OrdinalIgnoreCase);

        var restored = CrucibleAgentHarness.DeserializeSession(result.UpdatedState!);
        Assert.Contains(
            restored,
            m => m.Contents.OfType<FunctionCallContent>().Any(fc => fc.CallId == "call-read-4"));
        Assert.DoesNotContain(
            restored,
            m => m.Contents.OfType<FunctionCallContent>().Any(fc => fc.CallId == "call-unexecuted-5"));
        Assert.DoesNotContain(
            repo.GetAllConversationTurns(),
            t => t.Role == StageTurnRole.Tool && t.MetadataJson?.Contains("call-unexecuted-5", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task WhitespaceOnlyTurn_DoesNotPersistWhitespaceAssistantOrThinkingTurns_ToRepository()
    {
        var repo = new InMemoryTaskRepository();
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => WhitespaceTextAndReasoning("   \r\n\t  ", "   \t  "),
            _ => Text("Completed cleanly.")
        });

        var harness = new TestCrucibleHarnessBuilder
        {
            BaseChatClient = client,
            TaskRepository = repo
        }.Build();

        var result = await harness.RunStageAsync(NewContext(), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(2, client.Calls);

        var turns = repo.GetAllConversationTurns();
        Assert.DoesNotContain(turns, t => t.Role == StageTurnRole.Assistant && string.IsNullOrWhiteSpace(t.Content));
        Assert.DoesNotContain(turns, t => t.Role == StageTurnRole.Thinking && string.IsNullOrWhiteSpace(t.ThinkingTrace ?? t.Content));

        var conv = Assert.Single(repo.GetAllConversations());
        var loadedConv = await repo.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(loadedConv);
        var serializedFromTurns = NightCodeForge.Core.Workflow.ConversationHistorySerializer.Serialize(loadedConv!.Turns);
        var rehydratedFromTurns = CrucibleAgentHarness.DeserializeSession(serializedFromTurns);
        Assert.DoesNotContain(
            rehydratedFromTurns,
            m => m.Role == ChatRole.Assistant && !PerServiceCallChatHistoryPersistingChatClient.HasMeaningfulAssistantContent(m.Contents));
    }

    [Fact]
    public async Task OscillatingToolCallAndInterruptedPasses_TripSessionTotalNudgeCapBeforeMaxTurns()
    {
        var sampleFile = Path.Combine(_tempDir, "Oscillate.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Oscillate {}");

        // Each cycle executes a tool call (resetting consecutiveTruncationNudges) and then ends truncated.
        // Without a session-wide cap, this would burn all 30 turns. With MaxTotalTruncationNudges = 6,
        // the 7th interrupted pass fails fast!
        int toolSeq = 0;
        bool emitToolNext = true;
        var client = new ScriptedChatClient((messages, call) =>
        {
            if (emitToolNext)
            {
                emitToolNext = false;
                toolSeq++;
                return ToolCall($"call-read-{toolSeq}", "read", new Dictionary<string, object?> { ["filePath"] = "Oscillate.cs" });
            }

            emitToolNext = true;
            return Text("Next step:\n   - \\");
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();
        var ctx = NewContext(StandardStageIds.Implementation);
        ctx.Profile.MaxTurns = 30;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        var message = result.Error ?? result.Summary ?? string.Empty;
        Assert.Contains(CrucibleAgentHarness.MaxTotalTruncationNudges.ToString(), message, StringComparison.Ordinal);
        Assert.Contains("session limit", message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((CrucibleAgentHarness.MaxTotalTruncationNudges + 1) * 2, client.Calls);
        Assert.True(client.Calls < ctx.Profile.MaxTurns);
    }

    [Fact]
    public async Task TurnBudgetExhaustion_TakesPrecedenceOverConsecutiveTruncationCap()
    {
        var client = new ScriptedChatClient((messages, call) => Text("Next, I will"));

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();
        var ctx = NewContext(StandardStageIds.CodeReviewAndFix);
        ctx.Profile.MaxTurns = CrucibleAgentHarness.MaxConsecutiveTruncationNudges + 1;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Failed, result.Status);
        Assert.Equal(ctx.Profile.MaxTurns, client.Calls);
        var message = result.Error ?? result.Summary ?? string.Empty;
        Assert.Contains("turn budget", message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("repeatedly emitted", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FinalToolStrippedCallAtMaxTurns_CompletesCleanly_WithoutFailing()
    {
        var sampleFile = Path.Combine(_tempDir, "FinalAllowed.cs");
        await File.WriteAllTextAsync(sampleFile, "public class FinalAllowed {}");

        // MaxTurns = 2: FunctionInvokingChatClient permits 2 tool iterations + 1 final tool-stripped model call (call 3).
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => ToolCall("call-read-1", "read", new Dictionary<string, object?> { ["filePath"] = "FinalAllowed.cs" }),
            2 => ToolCall("call-read-2", "read", new Dictionary<string, object?> { ["filePath"] = "FinalAllowed.cs" }),
            _ => TextWithFinishReason("All edits applied and verified.", ChatFinishReason.Stop)
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();
        var ctx = NewContext(StandardStageIds.Implementation);
        ctx.Profile.MaxTurns = 2;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(3, client.Calls);
        Assert.Contains("All edits applied", result.Summary);
    }

    [Fact]
    public async Task CleanCompletionWithTrailingEmptyReasoningChunk_SucceedsWithoutDiscardingOutput()
    {
        static async IAsyncEnumerable<ChatResponseUpdate> TextThenEmptyReasoning()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("Approved and verified.")]
            };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextReasoningContent("   \t  ")],
                FinishReason = ChatFinishReason.Stop
            };
        }

        var client = new ScriptedChatClient((messages, call) => TextThenEmptyReasoning());
        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(StandardStageIds.CodeReviewAndFix), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(1, client.Calls);
        Assert.Contains("Approved and verified.", result.Summary);
    }

    [Theory]
    [InlineData(StandardStageIds.Implementation)]
    [InlineData(StandardStageIds.TaskReview)]
    [InlineData("stage-1")]
    [InlineData("stage-2")]
    public async Task NarrationOnlyTurn1Exit_OnToolDrivenStages_NudgesOnceAndRecoversWithToolCall(string stageId)
    {
        var sampleFile = Path.Combine(_tempDir, "Work.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Work {}");

        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("I have inspected everything mentally and will now begin."),
            2 => ToolCall("call-read-1", "read", new Dictionary<string, object?> { ["filePath"] = "Work.cs" }),
            _ => Text("Inspected Work.cs and completed the stage.")
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();
        var ctx = NewContext(stageId);

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(3, client.Calls);
        Assert.Contains(client.Requests[1], m => m.Role == ChatRole.User && string.Equals(m.Text?.Trim(), CrucibleAgentHarness.NarrationOnlyContinuationPrompt, StringComparison.Ordinal));
        Assert.Contains("Inspected Work.cs", result.Summary);
    }

    [Fact]
    public async Task NarrationOnlyGuard_InjectsAtMostOneNudge_WhenModelRepeatsNarrationOnTurn2()
    {
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("Narration turn 1."),
            _ => Text("Narration turn 2 without tool calls.")
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(StandardStageIds.Implementation), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(2, client.Calls);
        Assert.Contains("Narration turn 2", result.Summary);
    }

    [Fact]
    public async Task NarrationOnlyGuard_TriggersOnTurn2_AfterTurn1TruncationNudge()
    {
        var sampleFile = Path.Combine(_tempDir, "Turn2.cs");
        await File.WriteAllTextAsync(sampleFile, "public class Turn2 {}");

        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("Next I will"),
            2 => Text("I plan to inspect the file next."),
            3 => ToolCall("call-read-1", "read", new Dictionary<string, object?> { ["filePath"] = "Turn2.cs" }),
            _ => Text("Stage completed after reading Turn2.cs.")
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(StandardStageIds.Implementation), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(4, client.Calls);
        Assert.Contains(client.Requests[1], m => m.Role == ChatRole.User && string.Equals(m.Text?.Trim(), CrucibleAgentHarness.TruncationContinuationPrompt, StringComparison.Ordinal));
        Assert.Contains(client.Requests[2], m => m.Role == ChatRole.User && string.Equals(m.Text?.Trim(), CrucibleAgentHarness.NarrationOnlyContinuationPrompt, StringComparison.Ordinal));
    }

    [Fact]
    public async Task NarrationOnlyGuard_ExemptsCodeReviewApprove_ReadOnly_Triage_Resumed_ZeroTools_BudgetExhausted_AndXmlRejection()
    {
        // 1. CodeReviewAndFix Approve with zero tool calls
        var crClient = new ScriptedChatClient((_, _) => Text("<approved>Looks good from inline diff.</approved>"));
        var crHarness = new TestCrucibleHarnessBuilder { BaseChatClient = crClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var crResult = await crHarness.RunStageAsync(NewContext(StandardStageIds.CodeReviewAndFix), CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, crResult.Status);
        Assert.Equal(1, crClient.Calls);

        // 2. Read-only mode
        var roClient = new ScriptedChatClient((_, _) => Text("Read-only analysis complete."));
        var roHarness = new TestCrucibleHarnessBuilder { BaseChatClient = roClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var roCtx = NewContext(StandardStageIds.TaskReview);
        roCtx.Profile.Mode = AgentMode.ReadOnly;
        var roResult = await roHarness.RunStageAsync(roCtx, CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, roResult.Status);
        Assert.Equal(1, roClient.Calls);

        // 3. Triage session
        var triageClient = new ScriptedChatClient((_, _) => Text("Triage summary complete."));
        var triageHarness = new TestCrucibleHarnessBuilder { BaseChatClient = triageClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var triageCtx = NewContext(StandardStageIds.Triage);
        var triageResult = await triageHarness.RunStageAsync(triageCtx, CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, triageResult.Status);
        Assert.Equal(1, triageClient.Calls);

        // 4. Resumed conversation
        var resumedClient = new ScriptedChatClient((_, _) => Text("Resumed session completed."));
        var resumedHarness = new TestCrucibleHarnessBuilder { BaseChatClient = resumedClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var resumedCtx = NewContext(
            StandardStageIds.Implementation,
            serializedStateJson: CrucibleAgentHarness.SerializeSession([new ChatMessage(ChatRole.User, "Prior prompt")]));
        var resumedResult = await resumedHarness.RunStageAsync(resumedCtx, CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, resumedResult.Status);
        Assert.Equal(1, resumedClient.Calls);

        // 5. Budget exhausted (MaxTurns = 1)
        var budgetClient = new ScriptedChatClient((_, _) => Text("Done on single allowed turn."));
        var budgetHarness = new TestCrucibleHarnessBuilder { BaseChatClient = budgetClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var budgetCtx = NewContext(StandardStageIds.Implementation);
        budgetCtx.Profile.MaxTurns = 1;
        var budgetResult = await budgetHarness.RunStageAsync(budgetCtx, CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, budgetResult.Status);
        Assert.Equal(1, budgetClient.Calls);

        // 6. Zero resolved AI tools
        var noToolsClient = new ScriptedChatClient((_, _) => Text("Completed with zero tools configured."));
        var noToolsHarness = new TestCrucibleHarnessBuilder { BaseChatClient = noToolsClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var noToolsCtx = NewContext(StandardStageIds.Implementation);
        noToolsCtx.Profile.HarnessConfigurationJson = """{"AllowedTools":["nonexistent_tool"]}""";
        var noToolsResult = await noToolsHarness.RunStageAsync(noToolsCtx, CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, noToolsResult.Status);
        Assert.Equal(1, noToolsClient.Calls);

        // 7. <request_changes> XML verdict
        var rcClient = new ScriptedChatClient((_, _) => Text("<request_changes>Missing tests.</request_changes>"));
        var rcHarness = new TestCrucibleHarnessBuilder { BaseChatClient = rcClient, TaskRepository = new InMemoryTaskRepository() }.Build();
        var rcResult = await rcHarness.RunStageAsync(NewContext(StandardStageIds.TaskReview), CancellationToken.None);
        Assert.Equal(AgentRunStatus.Completed, rcResult.Status);
        Assert.Equal(1, rcClient.Calls);
        Assert.Equal(StandardStageIds.Implementation, rcResult.TargetRouting);
    }

    [Fact]
    public async Task NarrationOnlyGuard_ResetsConsecutiveTruncationCounter_WhilePreservingTotalCap()
    {
        var client = new ScriptedChatClient((messages, call) => call switch
        {
            1 => Text("Next I will"),
            2 => Text("I will inspect the repo."),
            3 => Text("Step 1:\n   - \\"),
            4 => Text("Step 2:\n   - \\"),
            5 => Text("Step 3:\n   - \\"),
            _ => Text("All work completed cleanly.")
        });

        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();

        var result = await harness.RunStageAsync(NewContext(StandardStageIds.Implementation), CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(6, client.Calls);
        Assert.Contains("All work completed cleanly.", result.Summary);
    }

    [Fact]
    public async Task NarrationOnlyGuard_ExemptsRequiredModeReadOnly_EvenWhenProfileModeIsFull()
    {
        var client = new ScriptedChatClient((_, _) => Text("Read-only stage summary complete."));
        var harness = new TestCrucibleHarnessBuilder { BaseChatClient = client, TaskRepository = new InMemoryTaskRepository() }.Build();
        var ctx = NewContext(StandardStageIds.TaskReview, requiredMode: AgentMode.ReadOnly);
        ctx.Profile.Mode = AgentMode.Full;

        var result = await harness.RunStageAsync(ctx, CancellationToken.None);

        Assert.Equal(AgentRunStatus.Completed, result.Status);
        Assert.Equal(1, client.Calls);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WhitespaceTextAndReasoning(string text, string reasoning)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents = [new TextReasoningContent(reasoning), new TextContent(text)]
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextWithUsage(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                new TextContent(text),
                new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 })
            ]
        };
    }
}
