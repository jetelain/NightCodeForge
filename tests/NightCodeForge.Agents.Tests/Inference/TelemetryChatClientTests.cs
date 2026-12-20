using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using Xunit;
using ChatTokenUsage = OpenAI.Chat.ChatTokenUsage;
using ChatToolCallKind = OpenAI.Chat.ChatToolCallKind;
using OpenAIChatModelFactory = OpenAI.Chat.OpenAIChatModelFactory;

namespace NightCodeForge.Agents.Tests.Inference;

public class TelemetryChatClientTests
{
    private readonly Mock<IChatClient> _innerClient;
    private readonly Mock<IOperationsTelemetryService> _telemetryService;
    private readonly TelemetryChatClient _client;

    public TelemetryChatClientTests()
    {
        _innerClient = new Mock<IChatClient>();
        _telemetryService = new Mock<IOperationsTelemetryService>();
        _client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings("qwen2.5-coder:32b", "Remote", null, null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task GetResponseAsync_OnSuccess_NotifiesStartAndCompletion()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Implement a function") };
        var expectedResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Here is the implementation"))
        {
            Usage = new UsageDetails
            {
                InputTokenCount = 20,
                OutputTokenCount = 35
            }
        };

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResponse);

        LlmCallRecord? startedRecord = null;
        LlmCallRecord? completedRecord = null;

        _telemetryService
            .Setup(t => t.RecordLlmCallStarted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => startedRecord = r);

        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        var result = await _client.GetResponseAsync(messages);

        Assert.Same(expectedResponse, result);
        Assert.NotNull(startedRecord);
        Assert.Equal("qwen2.5-coder:32b", startedRecord.Model);
        Assert.Equal("Remote", startedRecord.TargetBackend);
        Assert.Equal(LlmCallStatus.Running, startedRecord.Status);
        Assert.Contains("Implement a function", startedRecord.PromptPreview);

        Assert.NotNull(completedRecord);
        Assert.Equal(startedRecord.CallId, completedRecord.CallId);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);
        Assert.Contains("Here is the implementation", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetResponseAsync_OnFailure_RecordsFailedStatus_AndRethrows()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Test failure") };

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Model timeout"));

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _client.GetResponseAsync(messages));
        Assert.Equal("Model timeout", ex.Message);

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Failed, completedRecord.Status);
        Assert.Equal("Model timeout", completedRecord.ErrorMessage);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_UpdatesProgressAndCompletes()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Streaming test") };

        async IAsyncEnumerable<ChatResponseUpdate> FakeStream()
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Part 1 ");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Part 2");
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(FakeStream());

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _client.GetStreamingResponseAsync(messages))
        {
            updates.Add(update);
        }

        Assert.Equal(2, updates.Count);
        _telemetryService.Verify(t => t.RecordLlmCallStarted(It.IsAny<LlmCallRecord>()), Times.Once);
        _telemetryService.Verify(t => t.UpdateLlmCallProgress(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<int>()), Times.AtLeastOnce);
        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);
        Assert.Contains("Part 1 Part 2", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WithTextReasoningContent_IncrementsTokensAndIncludesReasoningInSpeed()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Solve problem") };

        async IAsyncEnumerable<ChatResponseUpdate> FakeReasoningStream()
        {
            // Chunk 1: Thinking trace 1
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextReasoningContent("Deconstructing requirements into parts. ")]
            };
            await Task.Yield();

            // Chunk 2: Thinking trace 2
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextReasoningContent("Selecting optimal algorithm. ")]
            };
            await Task.Yield();

            // Chunk 3: Final answer text
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextContent("Result: 42")]
            };
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(FakeReasoningStream());

        LlmCallRecord? completedRecord = null;
        var progressUpdates = new List<(int Tokens, double Duration, double Tps, int Reasoning)>();

        _telemetryService
            .Setup(t => t.UpdateLlmCallProgress(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<int>()))
            .Callback<string, int, double, double, int>((id, tokens, dur, tps, reasoning) =>
            {
                progressUpdates.Add((tokens, dur, tps, reasoning));
            });

        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in _client.GetStreamingResponseAsync(messages))
        {
            updates.Add(update);
        }

        Assert.Equal(3, updates.Count);
        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);

        // Reasoning tokens must be positive and counted
        Assert.True(completedRecord.ReasoningTokens > 0, "ReasoningTokens should be > 0");
        // Total completion tokens must include reasoning tokens + text tokens
        Assert.True(completedRecord.CompletionTokens >= completedRecord.ReasoningTokens, "CompletionTokens must encompass reasoning tokens");
        // Speed must be calculated over total tokens including reasoning
        Assert.True(completedRecord.TokensPerSecond >= 0, "TokensPerSecond should be non-negative");

        // Inspect preview formatting
        Assert.Contains("[Reasoning]", completedRecord.CompletionPreview);
        Assert.Contains("Deconstructing requirements", completedRecord.CompletionPreview);
        Assert.Contains("[Response]", completedRecord.CompletionPreview);
        Assert.Contains("Result: 42", completedRecord.CompletionPreview);

        // Progress updates during streaming must track reasoning
        Assert.Contains(progressUpdates, u => u.Reasoning > 0);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WithLiteralThinkTagsInText_TreatsAsVisibleTextNotReasoning()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Literal think tag prompt") };

        async IAsyncEnumerable<ChatResponseUpdate> FakeThinkTagStream()
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "<think>Carefully checking edge cases.");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, " Done thinking.</think>Here is the clean code.");
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(FakeThinkTagStream());

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await foreach (var _ in _client.GetStreamingResponseAsync(messages)) { }

        Assert.NotNull(completedRecord);
        Assert.Equal(0, completedRecord.ReasoningTokens);
        Assert.True(completedRecord.CompletionTokens > 0);
        Assert.DoesNotContain("[Reasoning]", completedRecord.CompletionPreview);
        Assert.Contains("<think>Carefully checking edge cases. Done thinking.</think>Here is the clean code.", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetResponseAsync_WithLiteralThinkTagsInText_TreatsAsVisibleTextNotReasoning()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Literal think tag non-streaming prompt") };
        var assistantMsg = new ChatMessage(ChatRole.Assistant, [new TextContent("<think>Literal example</think>Final answer.")]);

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(assistantMsg));

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await _client.GetResponseAsync(messages);

        Assert.NotNull(completedRecord);
        Assert.Equal(0, completedRecord.ReasoningTokens);
        Assert.True(completedRecord.CompletionTokens > 0);
        Assert.DoesNotContain("[Reasoning]", completedRecord.CompletionPreview);
        Assert.Contains("<think>Literal example</think>Final answer.", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetResponseAsync_WithTextReasoningContent_IncludesReasoningInCompletionTokensAndSpeed()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Design architecture") };
        var assistantMsg = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new TextReasoningContent("Evaluating architectural patterns and blast radius."),
            new TextContent("Architecture diagram approved.")
        });

        var expectedResponse = new ChatResponse(assistantMsg);

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResponse);

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        var response = await _client.GetResponseAsync(messages);

        Assert.Same(expectedResponse, response);
        Assert.NotNull(completedRecord);
        Assert.True(completedRecord.ReasoningTokens > 0, "ReasoningTokens should be detected in non-streaming response");
        Assert.True(completedRecord.CompletionTokens >= completedRecord.ReasoningTokens, "CompletionTokens must include reasoning tokens");
        Assert.Contains("[Reasoning]", completedRecord.CompletionPreview);
        Assert.Contains("[Response]", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenConsumerBreaksEarly_StillRecordsCompletion()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Break early test") };

        async IAsyncEnumerable<ChatResponseUpdate> InfiniteOrMultiChunkStream()
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Chunk 1 ");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Chunk 2 ");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Chunk 3 ");
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(InfiniteOrMultiChunkStream());

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        // Consumer reads only 1 chunk and breaks early
        await foreach (var update in _client.GetStreamingResponseAsync(messages))
        {
            break;
        }

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);
        Assert.Contains("Chunk 1", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenCancelled_RecordsCancelledStatus()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Cancellation test") };
        using var cts = new CancellationTokenSource();

        async IAsyncEnumerable<ChatResponseUpdate> SlowStream()
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Starting ");
            await Task.Yield();
            cts.Cancel();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Ending");
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(SlowStream());

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        try
        {
            await foreach (var _ in _client.GetStreamingResponseAsync(messages, cancellationToken: cts.Token))
            {
                if (cts.IsCancellationRequested) break;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation fires during MoveNextAsync.
        }

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Cancelled, completedRecord.Status);
    }

    [Fact]
    public void EstimateTotalContextTokens_CalculatesTokensAcrossAllMessageRolesAndToolPayloads()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a software engineer assistant."),
            new(ChatRole.User, "Please inspect file.cs and run tests."),
            new(ChatRole.Assistant, new List<AIContent>
            {
                new FunctionCallContent("call_1", "run_command", new Dictionary<string, object?> { ["command"] = "dotnet test" })
            }),
            new(ChatRole.Tool, new List<AIContent>
            {
                new FunctionResultContent("call_1", "Passed 50 tests successfully.")
            }),
            new(ChatRole.Assistant, "All tests passed cleanly.")
        };

        var estimated = TelemetryChatClient.EstimateTotalContextTokens(messages);

        // Framing overhead: 5 messages * 4 = 20
        // Plus content tokens of each text, function name, arguments, results
        Assert.True(estimated > 40, $"Estimated tokens ({estimated}) should account for all 5 turns and tool calls/results");
    }

    [Fact]
    public void EstimateTotalContextTokens_DoesNotDoubleCountTextContentAndMessageText()
    {
        // "12345678" has 8 chars => Pmad.AI HeuristicTokenEstimator.Default estimates ceil(8 / 3.8) = 3 tokens.
        // Framing overhead for 1 message is 4 tokens.
        // Total should be exactly 4 + 3 = 7 tokens, not 4 + 3 + 3 = 10 tokens.
        var message = new ChatMessage(ChatRole.User, "12345678");
        var estimated = TelemetryChatClient.EstimateTotalContextTokens([message]);

        Assert.Equal(7, estimated);
    }

    [Fact]
    public async Task GetResponseAsync_SetsInitialPromptTokensFromFullContext_AndPrefersAuthoritativeUsage()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "Long system prompt instruction repeated. " + new string('X', 400)),
            new(ChatRole.User, "User prompt turn 1. " + new string('Y', 400)),
            new(ChatRole.Assistant, "Assistant turn 1. " + new string('Z', 400)),
            new(ChatRole.User, "Final query")
        };

        var expectedResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Final answer"))
        {
            Usage = new UsageDetails
            {
                InputTokenCount = 385,
                OutputTokenCount = 15
            }
        };

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedResponse);

        LlmCallRecord? startedRecord = null;
        LlmCallRecord? completedRecord = null;

        _telemetryService
            .Setup(t => t.RecordLlmCallStarted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => startedRecord = r);

        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await _client.GetResponseAsync(messages);

        Assert.NotNull(startedRecord);
        // Initial PromptTokens in startedRecord should be calculated from ALL 4 messages (well above 500 chars / 125 tokens)
        Assert.True(startedRecord.PromptTokens > 250, $"Started PromptTokens should be > 250, got {startedRecord.PromptTokens}");

        Assert.NotNull(completedRecord);
        // Completed PromptTokens must prefer the authoritative response.Usage.InputTokenCount
        Assert.Equal(385, completedRecord.PromptTokens);
    }

    [Fact]
    public async Task GetResponseAsync_PopulatesEndpointAndThinkingEffort()
    {
        var client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings("custom-model", "Auto", "http://my-ollama:11434", null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5)));
        var messages = new List<ChatMessage> { new(ChatRole.User, "test") };
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = "high"
            }
        };

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "result")));

        LlmCallRecord? started = null;
        LlmCallRecord? completed = null;

        _telemetryService.Setup(t => t.RecordLlmCallStarted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => started = r);
        _telemetryService.Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completed = r);

        await client.GetResponseAsync(messages, options);

        Assert.NotNull(started);
        Assert.Equal("http://my-ollama:11434", started.Endpoint);
        Assert.Equal("high", started.ThinkingEffort);

        Assert.NotNull(completed);
        Assert.Equal("http://my-ollama:11434", completed.Endpoint);
        Assert.Equal("high", completed.ThinkingEffort);
    }

    [Theory]
    [InlineData(null, "unknown")]
    public void ResolveThinkingEffort_WhenOptionsNull_ReturnsUnknown(ChatOptions? options, string expected)
    {
        Assert.Equal(expected, TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Fact]
    public void ResolveThinkingEffort_WhenAdditionalPropertiesNull_ReturnsUnknown()
    {
        var options = new ChatOptions { AdditionalProperties = null };
        Assert.Equal("unknown", TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Fact]
    public void ResolveThinkingEffort_WhenThinkIsFalse_ReturnsNone()
    {
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = false
            }
        };
        Assert.Equal("none", TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveThinkingEffort_WhenThinkIsTrue_AndReasoningEffortMissingOrEmpty_ReturnsDefault(string? reasoningEffort)
    {
        var props = new AdditionalPropertiesDictionary { ["think"] = true };
        if (reasoningEffort != null)
        {
            props["reasoning_effort"] = reasoningEffort;
        }

        var options = new ChatOptions { AdditionalProperties = props };
        Assert.Equal("default", TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Fact]
    public void ResolveThinkingEffort_WhenThinkMissingFromAdditionalProperties_ReturnsUnknown()
    {
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["other_key"] = "some_value"
            }
        };
        Assert.Equal("unknown", TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    public void ResolveThinkingEffort_WhenThinkIsTrue_WithReasoningEffort_ReturnsEffort(string effort)
    {
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["think"] = effort
            }
        };
        Assert.Equal(effort, TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Fact]
    public async Task GetResponseAsync_WhenHttpClientTimeout_RecordsStatusAsFailedNotCancelled()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "test") };
        var timeoutEx = new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 900 seconds elapsing.",
            new TimeoutException("The operation was canceled."));

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(timeoutEx);

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await Assert.ThrowsAsync<TaskCanceledException>(() => _client.GetResponseAsync(messages, cancellationToken: CancellationToken.None));

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Failed, completedRecord.Status);
        Assert.Contains("LLM inference request timed out after 900 seconds", completedRecord.ErrorMessage);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenHttpClientTimeout_RecordsStatusAsFailedNotCancelled()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "test") };
        var timeoutEx = new TaskCanceledException(
            "The request was canceled due to the configured HttpClient.Timeout of 900 seconds elapsing.",
            new TimeoutException("The operation was canceled."));

        async IAsyncEnumerable<ChatResponseUpdate> ThrowingStream()
        {
            await Task.Yield();
            if (bool.TryParse("false", out _))
            {
                yield return new ChatResponseUpdate();
            }
            throw timeoutEx;
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(ThrowingStream());

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await Assert.ThrowsAsync<TaskCanceledException>(async () =>
        {
            await foreach (var _ in _client.GetStreamingResponseAsync(messages, cancellationToken: CancellationToken.None)) { }
        });

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Failed, completedRecord.Status);
        Assert.Contains("LLM inference request timed out after 900 seconds", completedRecord.ErrorMessage);
    }

    [Fact]
    public async Task GetResponseAsync_WhenCallerCancellationRequested_RecordsStatusAsCancelled()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "test") };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _client.GetResponseAsync(messages, cancellationToken: cts.Token));

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Cancelled, completedRecord.Status);
    }

    [Theory]
    [InlineData(false, null, "none")]
    [InlineData(true, null, "default")]
    [InlineData(true, "medium", "medium")]
    public async Task GetResponseAsync_PopulatesExpectedThinkingEffort(bool? think, string? effort, string expectedEffort)
    {
        var client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings("model", "Auto", null, null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5)));
        var props = new AdditionalPropertiesDictionary();

        if (think == true)
        {
            props["think"] = (object?)effort ?? think;
        }
        else if (think == false)
        {
            props["think"] = false;
        }

        if (!think.HasValue && effort == null) props["other"] = 123;

        var options = new ChatOptions { AdditionalProperties = props };

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        LlmCallRecord? started = null;
        _telemetryService.Setup(t => t.RecordLlmCallStarted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => started = r);

        await client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hi") }, options);

        Assert.NotNull(started);
        Assert.Equal(expectedEffort, started.ThinkingEffort);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    public void ResolveThinkingEffort_WhenReasoningEffortPresentWithoutThinkFlag_ReturnsReasoningEffort(string effort)
    {
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["reasoning_effort"] = effort
            }
        };

        Assert.Equal(effort, TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Theory]
    [InlineData(ReasoningEffort.None, "none")]
    [InlineData(ReasoningEffort.Low, "low")]
    [InlineData(ReasoningEffort.Medium, "medium")]
    [InlineData(ReasoningEffort.High, "high")]
    [InlineData(ReasoningEffort.ExtraHigh, "xhigh")]
    public void ResolveThinkingEffort_WhenChatOptionsReasoningSetAndAdditionalPropertiesNull_ResolvesEffort(
        ReasoningEffort effort,
        string expected)
    {
        var options = new ChatOptions
        {
            AdditionalProperties = null,
            Reasoning = new ReasoningOptions { Effort = effort }
        };

        Assert.Equal(expected, TelemetryChatClient.ResolveThinkingEffort(options));
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WithFunctionCallContent_IncrementsTokensAndPopulatesPreview()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Write file") };

        async IAsyncEnumerable<ChatResponseUpdate> FakeToolStream()
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextReasoningContent("Planning file update. ")]
            };
            await Task.Yield();

            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new FunctionCallContent(
                        "call_1",
                        "write_file",
                        new Dictionary<string, object?>
                        {
                            ["path"] = "src/Service.cs",
                            ["content"] = "public class Service { public void Execute() { } }"
                        })
                ]
            };
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(FakeToolStream());

        LlmCallRecord? completedRecord = null;
        var progressUpdates = new List<(int Tokens, double Duration, double Tps, int Reasoning)>();

        _telemetryService
            .Setup(t => t.UpdateLlmCallProgress(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<int>()))
            .Callback<string, int, double, double, int>((id, tokens, dur, tps, reasoning) =>
            {
                progressUpdates.Add((tokens, dur, tps, reasoning));
            });

        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await foreach (var _ in _client.GetStreamingResponseAsync(messages)) { }

        Assert.Equal(2, progressUpdates.Count);
        Assert.True(progressUpdates[1].Tokens > progressUpdates[0].Tokens, "Tool call chunk must increment live token count beyond reasoning tokens");
        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);
        Assert.True(completedRecord.CompletionTokens > completedRecord.ReasoningTokens);
        Assert.Contains("[Tool Call: write_file]", completedRecord.CompletionPreview);
        Assert.Contains("path=src/Service.cs", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetResponseAsync_WithFunctionCallContent_IncludesToolTokensAndPreview()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Run tests") };
        var assistantMsg = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new TextReasoningContent("Running unit test suite."),
            new FunctionCallContent(
                "call_1",
                "run_command",
                new Dictionary<string, object?>
                {
                    ["command"] = "dotnet test --no-build"
                })
        });

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(assistantMsg));

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await _client.GetResponseAsync(messages);

        Assert.NotNull(completedRecord);
        Assert.True(completedRecord.ReasoningTokens > 0);
        Assert.True(completedRecord.CompletionTokens > completedRecord.ReasoningTokens, "CompletionTokens must include FunctionCallContent tokens");
        Assert.Contains("[Reasoning]", completedRecord.CompletionPreview);
        Assert.Contains("[Tool Call: run_command]", completedRecord.CompletionPreview);
        Assert.Contains("command=dotnet test --no-build", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetResponseAsync_WithComplexFunctionCallArguments_FormatsJsonElementsAndCollectionsCleanly()
    {
        using var jsonDoc = System.Text.Json.JsonDocument.Parse("""{"target":"src/App.cs","flags":["--fast","--strict"]}""");
        var targetElem = jsonDoc.RootElement.GetProperty("target");
        var flagsElem = jsonDoc.RootElement.GetProperty("flags");

        var assistantCallMsg = new ChatMessage(ChatRole.Assistant, new List<AIContent>
        {
            new FunctionCallContent(
                "call_complex",
                "analyze_code",
                new Dictionary<string, object?>
                {
                    ["target"] = targetElem,
                    ["flags"] = flagsElem,
                    ["tags"] = new[] { "lint", "security" },
                    ["line"] = 42
                })
        });

        var promptMessages = new List<ChatMessage>
        {
            new(ChatRole.User, "Analyze App.cs"),
            assistantCallMsg
        };

        // 1. Verify ExtractPromptPreview formats complex tool call arguments cleanly without Type names
        var promptPreview = TelemetryChatClient.ExtractPromptPreview(promptMessages);
        Assert.Contains("[Tool Call: analyze_code]", promptPreview);
        Assert.Contains("target=src/App.cs", promptPreview);
        Assert.Contains("""flags=["--fast","--strict"]""", promptPreview);
        Assert.Contains("""tags=["lint","security"]""", promptPreview);
        Assert.Contains("line=42", promptPreview);
        Assert.DoesNotContain("System.String[]", promptPreview);

        // 2. Verify CompletionPreview in GetResponseAsync formats complex tool call arguments cleanly
        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(assistantCallMsg));

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await _client.GetResponseAsync([new(ChatRole.User, "Analyze App.cs")]);

        Assert.NotNull(completedRecord);
        Assert.NotNull(completedRecord.CompletionPreview);
        Assert.Contains("[Tool Call: analyze_code]", completedRecord.CompletionPreview);
        Assert.Contains("target=src/App.cs", completedRecord.CompletionPreview);
        Assert.Contains("""flags=["--fast","--strict"]""", completedRecord.CompletionPreview);
        Assert.Contains("""tags=["lint","security"]""", completedRecord.CompletionPreview);
        Assert.Contains("line=42", completedRecord.CompletionPreview);
        Assert.DoesNotContain("System.String[]", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WithOpenAiStreamingToolCallUpdates_IncrementsTokensLiveWithoutDoubleCountingFinalFunctionCallContent()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Write Service.cs") };

#pragma warning disable OPENAI001
        var rawChunk1 = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-1",
            toolCallUpdates:
            [
                OpenAIChatModelFactory.StreamingChatToolCallUpdate(
                    index: 0,
                    toolCallId: "call_1",
                    kind: ChatToolCallKind.Function,
                    functionName: "write_file",
                    functionArgumentsUpdate: BinaryData.FromString("""{"path":"src/Service.cs","""))
            ]);

        var rawChunk2 = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-1",
            toolCallUpdates:
            [
                OpenAIChatModelFactory.StreamingChatToolCallUpdate(
                    index: 0,
                    kind: ChatToolCallKind.Function,
                    functionArgumentsUpdate: BinaryData.FromString("\"content\":\"public class Service { public void Execute() { } }\"}"))
            ]);
#pragma warning restore OPENAI001

        async IAsyncEnumerable<ChatResponseUpdate> FakeOpenAiToolStream()
        {
            // 1. Reasoning chunk
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new TextReasoningContent("Planning file update. ")]
            };
            await Task.Yield();

            // 2. OpenAI streaming tool call delta chunk 1 (Contents is empty, RawRepresentation has ToolCallUpdates)
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = rawChunk1,
                Contents = []
            };
            await Task.Yield();

            // 3. OpenAI streaming tool call delta chunk 2 (Contents is empty, RawRepresentation has ToolCallUpdates)
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = rawChunk2,
                Contents = []
            };
            await Task.Yield();

            // 4. Final synthesized FunctionCallContent emitted by OpenAIChatClient after the SSE stream finishes
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new FunctionCallContent(
                        "call_1",
                        "write_file",
                        new Dictionary<string, object?>
                        {
                            ["path"] = "src/Service.cs",
                            ["content"] = "public class Service { public void Execute() { } }"
                        })
                ]
            };
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(FakeOpenAiToolStream());

        LlmCallRecord? completedRecord = null;
        var progressUpdates = new List<(int Tokens, double Duration, double Tps, int Reasoning)>();

        _telemetryService
            .Setup(t => t.UpdateLlmCallProgress(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<int>()))
            .Callback<string, int, double, double, int>((id, tokens, dur, tps, reasoning) =>
            {
                progressUpdates.Add((tokens, dur, tps, reasoning));
            });

        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await foreach (var _ in _client.GetStreamingResponseAsync(messages)) { }

        Assert.Equal(4, progressUpdates.Count);
        // Live token count must increase on each OpenAI tool call delta chunk while Contents is empty
        Assert.True(progressUpdates[1].Tokens > progressUpdates[0].Tokens, "First OpenAI tool call delta must increment live token count");
        Assert.True(progressUpdates[2].Tokens > progressUpdates[1].Tokens, "Second OpenAI tool call delta must increment live token count");
        // Final synthesized FunctionCallContent update must NOT double-count the already-streamed tool tokens
        Assert.Equal(progressUpdates[2].Tokens, progressUpdates[3].Tokens);

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);
        Assert.Equal(progressUpdates[2].Tokens, completedRecord.CompletionTokens);
        Assert.NotNull(completedRecord.CompletionPreview);
        Assert.Contains("[Tool Call: write_file] path=src/Service.cs, content=public class Service { public void Execute() { } }", completedRecord.CompletionPreview);
        Assert.DoesNotContain("""{"path":"src/Service.cs",""", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenChunkContainsBothTextContentAndOpenAiToolCallUpdates_PreservesTextPrefixWhenRewindingToolCallPreview()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Update App.cs") };

#pragma warning disable OPENAI001
        var rawChunk = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-mixed",
            toolCallUpdates:
            [
                OpenAIChatModelFactory.StreamingChatToolCallUpdate(
                    index: 0,
                    toolCallId: "call_mixed",
                    kind: ChatToolCallKind.Function,
                    functionName: "write_file",
                    functionArgumentsUpdate: BinaryData.FromString("""{"path":"src/App.cs"}"""))
            ]);
#pragma warning restore OPENAI001

        async IAsyncEnumerable<ChatResponseUpdate> FakeMixedStream()
        {
            // Single chunk containing both TextContent and OpenAI ToolCallUpdates
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = rawChunk,
                Contents = [new TextContent("I will write the file now.")]
            };
            await Task.Yield();

            // Final synthesized FunctionCallContent chunk
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents =
                [
                    new FunctionCallContent(
                        "call_mixed",
                        "write_file",
                        new Dictionary<string, object?>
                        {
                            ["path"] = "src/App.cs"
                        })
                ]
            };
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(FakeMixedStream());

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        await foreach (var _ in _client.GetStreamingResponseAsync(messages)) { }

        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Completed, completedRecord.Status);
        Assert.NotNull(completedRecord.CompletionPreview);
        Assert.Contains("I will write the file now.", completedRecord.CompletionPreview);
        Assert.Contains("[Tool Call: write_file] path=src/App.cs", completedRecord.CompletionPreview);
        Assert.DoesNotContain("""{"path":"src/App.cs"}""", completedRecord.CompletionPreview);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenStreamAbortsDuringOpenAiToolCallUpdates_PreservesPartialToolCallPreviewAndTokenCount()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Generate Broken.cs") };

#pragma warning disable OPENAI001
        var rawChunk = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-abort",
            toolCallUpdates:
            [
                OpenAIChatModelFactory.StreamingChatToolCallUpdate(
                    index: 0,
                    toolCallId: "call_abort",
                    kind: ChatToolCallKind.Function,
                    functionName: "write_file",
                    functionArgumentsUpdate: BinaryData.FromString("""{"path":"src/Broken.cs","content":"public class Broken {"""))
            ]);
#pragma warning restore OPENAI001

        async IAsyncEnumerable<ChatResponseUpdate> AbortingToolStream()
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                RawRepresentation = rawChunk,
                Contents = []
            };
            await Task.Yield();
            throw new IOException("Connection reset by peer during tool argument streaming");
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(AbortingToolStream());

        LlmCallRecord? failedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => failedRecord = r);

        var ex = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var _ in _client.GetStreamingResponseAsync(messages)) { }
        });

        Assert.NotNull(failedRecord);
        Assert.Equal(LlmCallStatus.Failed, failedRecord.Status);
        Assert.True(failedRecord.CompletionTokens > 0);
        Assert.NotNull(failedRecord.CompletionPreview);
        Assert.Contains("[Tool Call: write_file]", failedRecord.CompletionPreview);
        Assert.Contains("""{"path":"src/Broken.cs",""", failedRecord.CompletionPreview);

        var diag = Assert.IsType<NightCodeForge.Core.Resilience.StreamTimeoutDiagnostics>(
            ex.Data[NightCodeForge.Core.Resilience.StreamTimeoutDiagnostics.DataKey]);
        Assert.Equal(NightCodeForge.Core.Resilience.StreamTimeoutPhase.MidStreamConnectionClosed, diag.Phase);
        Assert.Equal(failedRecord.CompletionTokens, diag.GeneratedTokens);
    }

    [Fact]
    public async Task GetStreamingResponseAsync_WhenCallerCancelsDuringInFlightMoveNext_CancelsInnerStreamAndDrainsBeforeDispose()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Stream with slow chunk") };
        using var callerCts = new CancellationTokenSource();
        var secondMoveNextEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool moveNextDrained = false;

        async IAsyncEnumerable<ChatResponseUpdate> SlowStream([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "First chunk");
            secondMoveNextEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                moveNextDrained = true;
            }
        }

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions? _, CancellationToken ct) => SlowStream(ct));

        LlmCallRecord? completedRecord = null;
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecord = r);

        var enumerator = _client.GetStreamingResponseAsync(messages, cancellationToken: callerCts.Token)
            .GetAsyncEnumerator(callerCts.Token);

        await using (enumerator)
        {
            Assert.True(await enumerator.MoveNextAsync());
            var pendingMoveNext = enumerator.MoveNextAsync().AsTask();
            await secondMoveNextEntered.Task;

            callerCts.Cancel();

            // Must throw OperationCanceledException cleanly without NotSupportedException from disposing an active async state machine
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingMoveNext);
        }

        Assert.True(moveNextDrained);
        Assert.NotNull(completedRecord);
        Assert.Equal(LlmCallStatus.Cancelled, completedRecord.Status);
    }

    [Fact]
    public async Task OpenAiCompatible_TelemetryChatClient_PopulatesCallCostAndCachedInputTokens_WhileOllamaLeavesCostNull()
    {
        var costCalculator = new Mock<IOpenAiCallCostCalculator>();
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 1000, 400, 150, 0.0055m))
            .Returns(0.0055m);
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 500, 200, 50, null))
            .Returns(0.0018m);

        var tokenUsageWithPatch = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":1000,"completion_tokens":150,"total_tokens":1150,"prompt_tokens_details":{"cached_tokens":400},"cost":0.0055}"""));

#pragma warning disable OPENAI001
        var completionWithPatch = OpenAIChatModelFactory.ChatCompletion(
            id: "chatcmpl-cost",
            model: "openai/gpt-4o",
            usage: tokenUsageWithPatch);
#pragma warning restore OPENAI001

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "priced"))
            {
                RawRepresentation = completionWithPatch,
                Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 150, CachedInputTokenCount = 400 }
            });

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new ChatResponseUpdate(ChatRole.Assistant, "chunk"),
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new UsageContent(new UsageDetails { InputTokenCount = 500, OutputTokenCount = 50, CachedInputTokenCount = 200 })]
                }
            }.ToAsyncEnumerable());

        var completedRecords = new List<LlmCallRecord>();
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecords.Add(r));

        var openAiClient = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "openai/gpt-4o",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                null,
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                costCalculator.Object));

        await openAiClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        await foreach (var _ in openAiClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }

        Assert.Equal(2, completedRecords.Count);
        Assert.Equal(0.0055, completedRecords[0].Cost);
        Assert.Equal(400, completedRecords[0].CachedInputTokens);
        Assert.Equal(0.0018, completedRecords[1].Cost);
        Assert.Equal(200, completedRecords[1].CachedInputTokens);

        // Non-OpenAI provider (Ollama) never computes OpenAI call cost
        var ollamaClient = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "openai/gpt-4o",
                "Auto",
                "http://localhost:11434",
                null,
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.Ollama,
                costCalculator.Object));

        await ollamaClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal(3, completedRecords.Count);
        Assert.Null(completedRecords[2].Cost);
        Assert.Equal(400, completedRecords[2].CachedInputTokens);
    }

    [Fact]
    public async Task TelemetryChatClient_ExtractsMessageUsageContent_AndHandlesStreamingChunkFallbacksWithoutOverwritingUsageContentCost()
    {
        var costCalculator = new Mock<IOpenAiCallCostCalculator>();
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 600, 250, 80, null))
            .Returns(0.0021m);
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 500, 400, 60, 0.0055m))
            .Returns(0.0055m);

        // Non-streaming response carrying UsageContent inside response.Messages instead of response.Usage
        var msgUsage = new UsageContent(new UsageDetails
        {
            InputTokenCount = 600,
            OutputTokenCount = 80,
            CachedInputTokenCount = 250
        });
        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("ok"), msgUsage])));

        // Streaming response:
        // - Chunk 1 emits UsageContent with CachedInputTokenCount = 0
        // - Chunk 2 has UsageContent (with Details = null, carrying cost = 0.0055 in RawRepresentation)
        //   AND update.AdditionalProperties["usage"] carrying cached_tokens = 400 and bogus cost = 0.999.
        //   UsageContent cost (0.0055) must NOT be overwritten by update.AdditionalProperties, while cached_tokens (400)
        //   must be extracted since Chunk 2's UsageContent did not provide cached tokens.
        var tokenUsageWithCost = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":500,"completion_tokens":60,"cost":0.0055}"""));
        using var fallbackUsageDoc = System.Text.Json.JsonDocument.Parse(
            """{"prompt_tokens":500,"completion_tokens":60,"prompt_tokens_details":{"cached_tokens":400},"cost":0.999}""");

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new UsageContent(new UsageDetails { InputTokenCount = 500, OutputTokenCount = 30, CachedInputTokenCount = 0 })]
                },
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = fallbackUsageDoc.RootElement.Clone() },
                    Contents =
                    [
                        new UsageContent(new UsageDetails { InputTokenCount = 500, OutputTokenCount = 60 })
                        {
                            RawRepresentation = tokenUsageWithCost
                        }
                    ]
                }
            }.ToAsyncEnumerable());

        var completedRecords = new List<LlmCallRecord>();
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecords.Add(r));

        var client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "openai/gpt-4o",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                null,
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                costCalculator.Object));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")])) { }

        Assert.Equal(2, completedRecords.Count);
        Assert.Equal(250, completedRecords[0].CachedInputTokens);
        Assert.Equal(0.0021, completedRecords[0].Cost);
        Assert.Equal(400, completedRecords[1].CachedInputTokens);
        Assert.Equal(0.0055, completedRecords[1].Cost);
    }

    [Fact]
    public async Task TelemetryChatClient_RecordsSessionUsageIntoStore_OnlyForOpenAiCompatibleWithSessionId_AndSkipsEmptyCancelledStreams()
    {
        var allowlistCache = new Mock<IOpenAiModelAllowlistCache>();
        var primaryModel = new AvailableModelInfo(
            ModelId: "primary/model",
            DisplayName: "Primary",
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 2.00m,
            CompletionCostPerMillion: 10.00m,
            CachedInputCostPerMillion: 0.50m);
        var summarizerModel = new AvailableModelInfo(
            ModelId: "summarizer/model",
            DisplayName: "Summarizer",
            ProviderType: LlmProviderType.OpenAiCompatible,
            PromptCostPerMillion: 1.00m,
            CompletionCostPerMillion: 2.00m,
            CachedInputCostPerMillion: 0.20m);
        allowlistCache.Setup(c => c.TryGetModel("primary/model", out primaryModel)).Returns(true);
        allowlistCache.Setup(c => c.TryGetModel("summarizer/model", out summarizerModel)).Returns(true);

        var optionsMonitor = new Mock<Microsoft.Extensions.Options.IOptionsMonitor<LlmProviderOptions>>();
        optionsMonitor.SetupGet(m => m.CurrentValue).Returns(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible });

        var calculator = new OpenAiCallCostCalculator(optionsMonitor.Object, allowlistCache.Object);
        var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);

        // Call 1 (non-streaming, primary/model): 600 uncached ($0.0012) + 400 cached ($0.0002) + 100 output ($0.0010) = $0.0024
        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100, CachedInputTokenCount = 400 }
            });

        // Call 2 (streaming, summarizer/model via options.ModelId): 500 uncached ($0.0005) + 500 cached ($0.0001) + 500 output ($0.0010) = $0.0016
        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(new[]
            {
                new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents = [new UsageContent(new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 500, CachedInputTokenCount = 500 })]
                }
            }.ToAsyncEnumerable());

        var completedRecords = new List<LlmCallRecord>();
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecords.Add(r));

        var openAiClient = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "primary/model",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                "task-77-stage-implementation",
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                calculator,
                sessionStore));

        await openAiClient.GetResponseAsync([new ChatMessage(ChatRole.User, "1")]);
        await foreach (var _ in openAiClient.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "2")],
            new ChatOptions { ModelId = "summarizer/model" })) { }

        var usage = await sessionStore.GetSessionUsageAsync("task-77-stage-implementation");
        Assert.NotNull(usage);
        Assert.Equal(2, usage!.Requests);
        Assert.Equal(2_000, usage.InputTokens);
        Assert.Equal(900, usage.CachedInputTokens);
        Assert.Equal(600, usage.OutputTokens);
        Assert.Equal(0.0040, usage.Cost);
        Assert.Equal("$", usage.Currency);

        // Cancelled stream before any server output/usage must NOT record synthetic cost or store entry
        var emptyCancelInner = new Mock<IChatClient>();
        emptyCancelInner
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(EmptyCancelledStream());

        var cancelClient = new TelemetryChatClient(
            emptyCancelInner.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "primary/model",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                "task-88-cancelled",
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                calculator,
                sessionStore));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in cancelClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "abort")], cancellationToken: cts.Token)) { }
        });

        Assert.Null(await sessionStore.GetSessionUsageAsync("task-88-cancelled"));
        Assert.Null(completedRecords.Last().Cost);

        // Ollama provider never records into OpenAI session store
        var ollamaClient = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "primary/model",
                "Auto",
                "http://localhost:11434",
                "task-99-ollama",
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.Ollama,
                calculator,
                sessionStore));

        await ollamaClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Null(await sessionStore.GetSessionUsageAsync("task-99-ollama"));

        static async IAsyncEnumerable<ChatResponseUpdate> EmptyCancelledStream()
        {
            await Task.Yield();
            throw new OperationCanceledException();
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    [Fact]
    public async Task TelemetryChatClient_OpenAiBilling_UsesServerAuthoritativeOutputTokenCount_OverHigherHeuristicEstimate()
    {
        var costCalculator = new Mock<IOpenAiCallCostCalculator>();
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 1_000, 0, 10, null))
            .Returns(0.0020m);
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 500, 0, 10, null))
            .Returns(0.0010m);

        var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);
        var longText = new string('x', 400); // heuristic ~100 tokens > authoritative OutputTokenCount (10)

        _innerClient
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, longText))
            {
                Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 10 }
            });

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(LongTextWithLowerUsageStream(longText));

        var completedRecords = new List<LlmCallRecord>();
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecords.Add(r));

        var client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "openai/gpt-4o",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                "sess-auth-output",
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                costCalculator.Object,
                sessionStore));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")])) { }

        Assert.Equal(2, completedRecords.Count);
        Assert.Equal(0.0020, completedRecords[0].Cost);
        Assert.Equal(0.0010, completedRecords[1].Cost);

        var sessionUsage = await sessionStore.GetSessionUsageAsync("sess-auth-output");
        Assert.NotNull(sessionUsage);
        Assert.Equal(20, sessionUsage!.OutputTokens);
        Assert.Equal(0.0030, sessionUsage.Cost);

        costCalculator.Verify(c => c.ComputeCostUsd("openai/gpt-4o", 1_000, 0, 10, null), Times.Once);
        costCalculator.Verify(c => c.ComputeCostUsd("openai/gpt-4o", 500, 0, 10, null), Times.Once);
        costCalculator.VerifyNoOtherCalls();

        static async IAsyncEnumerable<ChatResponseUpdate> LongTextWithLowerUsageStream(string text)
        {
            await Task.Yield();
            for (int i = 0; i < 4; i++)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i * 100, 100));
            }

            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails { InputTokenCount = 500, OutputTokenCount = 10 })]
            };
        }
    }

    [Fact]
    public async Task TelemetryChatClient_StreamingRawUsageWithoutUsageContent_ExtractsTokensCachedAndCost()
    {
        var costCalculator = new Mock<IOpenAiCallCostCalculator>();
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 600, 150, 45, 0.0021m))
            .Returns(0.0021m);
        costCalculator
            .Setup(c => c.ComputeCostUsd("openai/gpt-4o", 400, 100, 25, 0.0011m))
            .Returns(0.0011m);

        var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);
        var streamTokenUsage = ModelReaderWriter.Read<ChatTokenUsage>(BinaryData.FromString(
            """{"prompt_tokens":600,"completion_tokens":45,"total_tokens":645,"prompt_tokens_details":{"cached_tokens":150},"cost":0.0021}"""));
        Assert.NotNull(streamTokenUsage);

#pragma warning disable OPENAI001
        var streamUpdateWithRawUsage = OpenAIChatModelFactory.StreamingChatCompletionUpdate(
            completionId: "chatcmpl-raw",
            model: "openai/gpt-4o",
            usage: streamTokenUsage);
#pragma warning restore OPENAI001

        using var rawUsageJson = System.Text.Json.JsonDocument.Parse(
            """{"prompt_tokens":400,"completion_tokens":25,"prompt_tokens_details":{"cached_tokens":100},"cost":0.0011}""");

        int callCount = 0;
        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                return callCount == 1
                    ? new[]
                    {
                        new ChatResponseUpdate(ChatRole.Assistant, "hi"),
                        new ChatResponseUpdate { Role = ChatRole.Assistant, RawRepresentation = streamUpdateWithRawUsage }
                    }.ToAsyncEnumerable()
                    : new[]
                    {
                        new ChatResponseUpdate(ChatRole.Assistant, "ok"),
                        new ChatResponseUpdate
                        {
                            Role = ChatRole.Assistant,
                            AdditionalProperties = new AdditionalPropertiesDictionary { ["usage"] = rawUsageJson.RootElement.Clone() }
                        }
                    }.ToAsyncEnumerable();
            });

        var completedRecords = new List<LlmCallRecord>();
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecords.Add(r));

        var client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "openai/gpt-4o",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                "sess-raw-stream",
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                costCalculator.Object,
                sessionStore));

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "1")])) { }
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "2")])) { }

        Assert.Equal(2, completedRecords.Count);
        Assert.Equal(600, completedRecords[0].PromptTokens);
        Assert.Equal(45, completedRecords[0].CompletionTokens);
        Assert.Equal(150, completedRecords[0].CachedInputTokens);
        Assert.Equal(0.0021, completedRecords[0].Cost);

        Assert.Equal(400, completedRecords[1].PromptTokens);
        Assert.Equal(25, completedRecords[1].CompletionTokens);
        Assert.Equal(100, completedRecords[1].CachedInputTokens);
        Assert.Equal(0.0011, completedRecords[1].Cost);

        var sessionUsage = await sessionStore.GetSessionUsageAsync("sess-raw-stream");
        Assert.NotNull(sessionUsage);
        Assert.Equal(1_000, sessionUsage!.InputTokens);
        Assert.Equal(250, sessionUsage.CachedInputTokens);
        Assert.Equal(70, sessionUsage.OutputTokens);
        Assert.Equal(0.0032, sessionUsage.Cost);
    }

    [Fact]
    public async Task TelemetryChatClient_EarlyCancelledMetadataOnlyStream_SuppressesSyntheticCostAndStoreEntry()
    {
        var costCalculator = new Mock<IOpenAiCallCostCalculator>();
        var sessionStore = new OpenAiSessionUsageStore(TimeProvider.System);

        _innerClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(MetadataOnlyThenWaitStream());

        var completedRecords = new List<LlmCallRecord>();
        _telemetryService
            .Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completedRecords.Add(r));

        var client = new TelemetryChatClient(
            _innerClient.Object,
            _telemetryService.Object,
            NullLogger<TelemetryChatClient>.Instance,
            TimeProvider.System,
            new TelemetryChatClientSettings(
                "openai/gpt-4o",
                "OpenAI Compatible",
                "https://openrouter.ai/api/v1",
                "sess-early-break",
                TimeSpan.FromMinutes(10),
                TimeSpan.FromMinutes(5),
                LlmProviderType.OpenAiCompatible,
                costCalculator.Object,
                sessionStore));

        using var cts = new CancellationTokenSource();
        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "abort")], cancellationToken: cts.Token))
        {
            cts.Cancel();
            break;
        }

        var record = Assert.Single(completedRecords);
        Assert.Equal(LlmCallStatus.Cancelled, record.Status);
        Assert.Null(record.Cost);
        Assert.Null(await sessionStore.GetSessionUsageAsync("sess-early-break"));
        costCalculator.VerifyNoOtherCalls();

        static async IAsyncEnumerable<ChatResponseUpdate> MetadataOnlyThenWaitStream()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant };
        }
    }
}
