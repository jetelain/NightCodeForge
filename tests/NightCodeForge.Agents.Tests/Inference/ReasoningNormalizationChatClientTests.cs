using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Agents.Streaming;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Workflow;
using Pmad.AI;
using Xunit;
using ChatCompletion = OpenAI.Chat.ChatCompletion;
using StreamingChatCompletionUpdate = OpenAI.Chat.StreamingChatCompletionUpdate;

namespace NightCodeForge.Agents.Tests.Inference;

public class ReasoningNormalizationChatClientTests
{
    [Fact]
    public async Task Streaming_ExtractsNonStandardDeltaReasoning_WithoutDuplicatingMeaiReasoningContent()
    {
        const string reasoningOnlyJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"role":"assistant","reasoning":"Step 1: analyze"},"finish_reason":null}]}
            """;
        const string alreadyPopulatedReasoningContentJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"reasoning_content":"Step 2: deduce"},"finish_reason":null}]}
            """;
        const string unmappedReasoningContentJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"reasoning_content":"Step 3: verify"},"finish_reason":null}]}
            """;
        const string answerJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"content":"Final answer."},"finish_reason":"stop"}]}
            """;

        var raw1 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(reasoningOnlyJson))!;
        var raw2 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(alreadyPopulatedReasoningContentJson))!;
        var raw3 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(unmappedReasoningContentJson))!;
        var raw4 = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(answerJson))!;

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw1 },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = raw2,
                Contents = [new TextReasoningContent("Step 2: deduce")]
            },
            new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw3 },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = raw4,
                FinishReason = ChatFinishReason.Stop,
                Contents = [new TextContent("Final answer.")]
            });

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(4, updates.Count);

        var r1 = Assert.Single(updates[0].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Step 1: analyze", r1.Text);

        // Already populated by Microsoft.Extensions.AI.OpenAI -> must NOT duplicate
        var r2 = Assert.Single(updates[1].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Step 2: deduce", r2.Text);

        var r3 = Assert.Single(updates[2].Contents.OfType<TextReasoningContent>());
        Assert.Equal("Step 3: verify", r3.Text);

        Assert.Equal("Final answer.", Assert.Single(updates[3].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_ExtractsMessageReasoning_WithoutDuplicatingExistingReasoningContent()
    {
        const string completionWithReasoning = """
            {"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"deepseek-r1","choices":[{"index":0,"message":{"role":"assistant","reasoning":"Internal plan","content":"<think>Inline trace</think>Visible reply"},"finish_reason":"stop"}]}
            """;
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionWithReasoning))!;
        var inner = new StubResponseChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("<think>Inline trace</think>Visible reply")]))
            {
                RawRepresentation = raw
            });

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var contents = response.Messages.Single().Contents;
        var reasonings = contents.OfType<TextReasoningContent>().Select(r => r.Text).ToList();
        Assert.Equal(["Internal plan"], reasonings);
        Assert.Equal("<think>Inline trace</think>Visible reply", Assert.Single(contents.OfType<TextContent>()).Text);

        // When TextReasoningContent is already present, Patch reasoning_content must not be duplicated
        const string completionWithReasoningContent = """
            {"id":"cmpl-2","object":"chat.completion","created":1700000000,"model":"deepseek-r1","choices":[{"index":0,"message":{"role":"assistant","reasoning_content":"Already extracted","content":"Done"},"finish_reason":"stop"}]}
            """;
        var rawDup = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionWithReasoningContent))!;
        var innerDup = new StubResponseChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("Already extracted"), new TextContent("Done")]))
            {
                RawRepresentation = rawDup
            });
        using var clientDup = new ChatClientBuilder(innerDup).UseOpenAiReasoningNormalization().Build();
        var responseDup = await clientDup.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Single(responseDup.Messages.Single().Contents.OfType<TextReasoningContent>());
    }

    [Fact]
    public async Task Streaming_PreservesLiteralThinkTagsAcrossChunks_AndRoutesAllAsAssistantTextToTracingAndProjector()
    {
        var inner = new StubStreamChatClient(
            new ChatResponseUpdate(ChatRole.Assistant, "Before <th"),
            new ChatResponseUpdate(ChatRole.Assistant, "ink>hidden "),
            new ChatResponseUpdate(ChatRole.Assistant, "thought</th"),
            new ChatResponseUpdate(ChatRole.Assistant, "ink> After <thi"));

        using var normalizing = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var tracing = new ThinkingAndActivityTracingChatClient(normalizing);
        var projector = new AgentStreamProjector();

        var projected = new List<IdeationStreamUpdate>();
        await foreach (var update in tracing.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            var agentUpdate = new AgentResponseUpdate { Role = update.Role, Contents = update.Contents };
            projected.AddRange(projector.ProjectUpdate(agentUpdate));
        }

        var thinkingText = string.Concat(projected.Where(p => p.Kind == IdeationStreamUpdateKind.ThinkingDelta).Select(p => p.TextDelta));
        var messageText = string.Concat(projected.Where(p => p.Kind == IdeationStreamUpdateKind.MessageDelta).Select(p => p.TextDelta));

        Assert.Equal(string.Empty, thinkingText);
        Assert.Equal("Before <think>hidden thought</think> After <thi", messageText);
        Assert.DoesNotContain(tracing.CapturedEntries, e => e.Role == "THINKING");
        Assert.Contains(tracing.CapturedEntries, e => e.Role == "ASSISTANT" && e.Content == "Before <think>hidden thought</think> After <thi");
    }

    [Fact]
    public async Task Streaming_DeltaReasoningResetsFirstTokenPrefillWatchdog_AndCountsReasoningTokens()
    {
        const string deltaReasoningJson = """
            {"id":"c1","object":"chat.completion.chunk","created":1700000000,"model":"qwen3-thinking","choices":[{"index":0,"delta":{"reasoning":"Deep chain of thought..."},"finish_reason":null}]}
            """;
        var raw = ModelReaderWriter.Read<StreamingChatCompletionUpdate>(BinaryData.FromString(deltaReasoningJson))!;

        var fakeTime = new ControllableTimeProvider();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        LlmCallRecord? completed = null;
        telemetryMock.Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completed = r);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<ChatResponseUpdate> DelayedStream([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = raw };
            await gate.Task.WaitAsync(ct);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Answer");
        }

        var innerMock = new Mock<IChatClient>();
        innerMock.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions? _, CancellationToken ct) => DelayedStream(ct));

        using var normalizing = new ChatClientBuilder(innerMock.Object).UseOpenAiReasoningNormalization().Build();
        using var telemetry = new TelemetryChatClient(
            normalizing,
            telemetryMock.Object,
            NullLogger<TelemetryChatClient>.Instance,
            fakeTime,
            new TelemetryChatClientSettings(
                DefaultModel: "qwen3-thinking",
                DefaultTarget: "OpenAI Compatible",
                Endpoint: "https://openrouter.ai/api/v1",
                SessionId: "ncf-task1-execution",
                FirstTokenTimeout: TimeSpan.FromSeconds(5),
                StreamIdleTimeout: TimeSpan.FromSeconds(30),
                ProviderType: LlmProviderType.OpenAiCompatible));

        await using var enumerator = telemetry.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("Deep chain of thought...", Assert.Single(enumerator.Current.Contents.OfType<TextReasoningContent>()).Text);

        // Advance past FirstTokenTimeout (5s) while staying under StreamIdleTimeout (30s):
        // because delta.reasoning normalized to TextReasoningContent, isFirstChunk became false and watchdog uses StreamIdleTimeout.
        fakeTime.Advance(TimeSpan.FromSeconds(10));
        gate.SetResult(true);

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("Answer", enumerator.Current.Text);
        Assert.False(await enumerator.MoveNextAsync());

        Assert.NotNull(completed);
        Assert.Equal(LlmCallStatus.Completed, completed.Status);
        Assert.True(completed.ReasoningTokens > 0);
        Assert.True(completed.CompletionTokens >= completed.ReasoningTokens);
    }

    [Fact]
    public async Task TelemetryChatClient_Standalone_PreservesCrossChunkThinkTagsAsVisibleText()
    {
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        LlmCallRecord? completed = null;
        telemetryMock.Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completed = r);

        var inner = new StubStreamChatClient(
            new ChatResponseUpdate(ChatRole.Assistant, "<th"),
            new ChatResponseUpdate(ChatRole.Assistant, "ink>Reasoning words here</th"),
            new ChatResponseUpdate(ChatRole.Assistant, "ink>Final"));

        using var telemetry = new TelemetryChatClient(
            inner,
            telemetryMock.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                DefaultModel: "m1",
                DefaultTarget: "Auto",
                Endpoint: "http://localhost:11434",
                SessionId: null,
                FirstTokenTimeout: TimeSpan.FromMinutes(1),
                StreamIdleTimeout: TimeSpan.FromMinutes(1)));

        await foreach (var _ in telemetry.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
        }

        Assert.NotNull(completed);
        Assert.Equal(0, completed.ReasoningTokens);
        Assert.DoesNotContain("[Reasoning]", completed.CompletionPreview);
        Assert.Contains("<think>Reasoning words here</think>Final", completed.CompletionPreview);
    }

    [Fact]
    public async Task Streaming_DoesNotBufferPartialThinkPrefixBeforeFunctionCallContent()
    {
        var toolCall = new FunctionCallContent("call_1", "get_weather");
        var inner = new StubStreamChatClient(
            new ChatResponseUpdate(ChatRole.Assistant, "Check if x <"),
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                FinishReason = ChatFinishReason.ToolCalls,
                Contents = [toolCall]
            });

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(2, updates.Count);
        Assert.Equal("Check if x <", Assert.Single(updates[0].Contents.OfType<TextContent>()).Text);

        Assert.Equal(ChatFinishReason.ToolCalls, updates[1].FinishReason);
        var emittedCall = Assert.IsType<FunctionCallContent>(Assert.Single(updates[1].Contents));
        Assert.Same(toolCall, emittedCall);
    }

    [Fact]
    public async Task NonStreaming_PreservesLiteralThinkTagsVerbatim_WhenNoStructuredReasoning()
    {
        const string text = "Spec mentions `<think>...</think>` tags.";
        var inner = new StubResponseChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent(text)])));

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var contents = response.Messages.Single().Contents;
        Assert.Empty(contents.OfType<TextReasoningContent>());
        Assert.Equal(text, Assert.Single(contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task Streaming_FullNightCodeForgePipeline_PreservesLiteralThinkTagsWithoutStructuredReasoning()
    {
        var inner = new StubStreamChatClient(
            new ChatResponseUpdate(ChatRole.Assistant, "Docs say `<think>...</think>` "),
            new ChatResponseUpdate(ChatRole.Assistant, "and <think>inner</think> literally."));

        using var normalizing = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var telemetryMock = new Mock<IOperationsTelemetryService>();
        LlmCallRecord? completed = null;
        telemetryMock.Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completed = r);

        using var telemetry = new TelemetryChatClient(
            normalizing,
            telemetryMock.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                DefaultModel: "qwen3-thinking",
                DefaultTarget: "OpenAI Compatible",
                Endpoint: "https://openrouter.ai/api/v1",
                SessionId: "ncf-task32-task-review",
                FirstTokenTimeout: TimeSpan.FromMinutes(1),
                StreamIdleTimeout: TimeSpan.FromMinutes(1),
                ProviderType: LlmProviderType.OpenAiCompatible));

        var tracing = new ThinkingAndActivityTracingChatClient(telemetry);

        var receivedUpdates = new List<ChatResponseUpdate>();
        await foreach (var u in tracing.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            receivedUpdates.Add(u);
        }

        Assert.Empty(receivedUpdates.SelectMany(u => u.Contents).OfType<TextReasoningContent>());
        Assert.NotNull(completed);
        Assert.Equal(0, completed.ReasoningTokens);
        Assert.DoesNotContain("[Reasoning]", completed.CompletionPreview);
        Assert.Contains("Docs say `<think>...</think>` and <think>inner</think> literally.", completed.CompletionPreview);
        Assert.DoesNotContain(tracing.CapturedEntries, e => e.Role == "THINKING");
        Assert.Contains(tracing.CapturedEntries, e => e.Role == "ASSISTANT" && e.Content == "Docs say `<think>...</think>` and <think>inner</think> literally.");
    }

    [Fact]
    public async Task Streaming_PreservesPartialThinkPrefixWithinFinishReasonUpdate()
    {
        var inner = new StubStreamChatClient(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                FinishReason = ChatFinishReason.Stop,
                Contents = [new TextContent("Answer <thi")]
            });

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        var single = Assert.Single(updates);
        Assert.Equal(ChatFinishReason.Stop, single.FinishReason);
        var combinedText = string.Concat(single.Contents.OfType<TextContent>().Select(t => t.Text));
        Assert.Equal("Answer <thi", combinedText);
    }

    [Fact]
    public async Task Streaming_PreservesMetadataOnlyUpdateWithoutText()
    {
        var rawMetadata = new object();
        var inner = new StubStreamChatClient(
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = rawMetadata
            },
            new ChatResponseUpdate(ChatRole.Assistant, "Done"));

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(2, updates.Count);
        Assert.Same(rawMetadata, updates[0].RawRepresentation);
        Assert.Empty(updates[0].Contents);
        Assert.Equal("Done", Assert.Single(updates[1].Contents.OfType<TextContent>()).Text);
    }

    [Fact]
    public async Task NonStreaming_ExtractsMessageReasoningFromMessageRawRepresentation()
    {
        const string completionWithReasoning = """
            {"id":"cmpl-msg","object":"chat.completion","created":1700000000,"model":"deepseek-r1","choices":[{"index":0,"message":{"role":"assistant","reasoning":"Message-level plan","content":"Reply"},"finish_reason":"stop"}]}
            """;
        var raw = ModelReaderWriter.Read<ChatCompletion>(BinaryData.FromString(completionWithReasoning))!;
        var message = new ChatMessage(ChatRole.Assistant, [new TextContent("Reply")])
        {
            RawRepresentation = raw
        };
        var inner = new StubResponseChatClient(new ChatResponse(message));

        using var client = new ChatClientBuilder(inner).UseOpenAiReasoningNormalization().Build();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var contents = response.Messages.Single().Contents;
        var reasoning = Assert.Single(contents.OfType<TextReasoningContent>());
        Assert.Equal("Message-level plan", reasoning.Text);
        Assert.Equal("Reply", Assert.Single(contents.OfType<TextContent>()).Text);
    }

    private sealed class ControllableTimeProvider : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ControllableTimer> _timers = [];
        private long _ticks = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero).UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_sync) return _ticks; }
        public override DateTimeOffset GetUtcNow() { lock (_sync) return new DateTimeOffset(_ticks, TimeSpan.Zero); }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ControllableTimer(this, callback, state, dueTime);
            lock (_sync) { _timers.Add(timer); }
            if (dueTime == TimeSpan.Zero) timer.Fire();
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<ControllableTimer> due;
            lock (_sync)
            {
                _ticks += delta.Ticks;
                due = _timers.Where(t => !t.IsDisposed && t.DueTicks <= _ticks).ToList();
            }
            foreach (var t in due) t.Fire();
        }

        private sealed class ControllableTimer(ControllableTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            public long DueTicks { get; private set; } = dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan
                ? owner.GetTimestamp() + dueTime.Ticks
                : long.MaxValue;
            public bool IsDisposed { get; private set; }
            public void Fire() { if (!IsDisposed) callback(state); }
            public bool Change(TimeSpan due, TimeSpan period)
            {
                lock (owner._sync)
                {
                    DueTicks = due > TimeSpan.Zero && due != Timeout.InfiniteTimeSpan
                        ? owner._ticks + due.Ticks
                        : (due == TimeSpan.Zero ? owner._ticks : long.MaxValue);
                }
                if (due == TimeSpan.Zero && !IsDisposed) Fire();
                return true;
            }
            public void Dispose() { lock (owner._sync) { IsDisposed = true; owner._timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class StubStreamChatClient(params ChatResponseUpdate[] updates) : IChatClient
    {
        public ChatClientMetadata Metadata => new("Stub");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var u in updates)
            {
                await Task.Yield();
                yield return u;
            }
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubResponseChatClient(ChatResponse response) : IChatClient
    {
        public ChatClientMetadata Metadata => new("Stub");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(response);
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
