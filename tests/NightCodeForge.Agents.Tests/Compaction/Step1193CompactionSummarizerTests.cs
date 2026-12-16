using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Core.Domain;
using OllamaSharp.Models;
using Xunit;

namespace NightCodeForge.Agents.Tests.Compaction;

public class Step1193CompactionSummarizerTests
{
    private sealed class CapturingSummarizerClient : IChatClient
    {
        public ChatOptions? CapturedOptions { get; private set; }
        public List<ChatMessage>? CapturedMessages { get; private set; }

        public ChatClientMetadata Metadata => new("Capturing");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CapturedMessages = chatMessages.ToList();
            CapturedOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "## Goal\nDone\n## Constraints & Preferences\n- (none)\n## Progress\n### Done\n- [x] Work\n### In Progress\n- [ ] Next\n### Blocked\n- (none)\n## Key Decisions\n- **Test**: Ok\n## Next Steps\n1. Finish\n## Critical Context\n- (none)")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public void ResolveEffectiveMaxSummarizerInputTokens_ClampsDefault96kToSmallerModelWindow()
    {
        var small32k = new CrucibleCompactionOptions
        {
            ContextWindowTokens = 32768,
            ReserveTokens = 8192,
            MaxSummarizerInputTokens = CrucibleCompactionOptions.DefaultMaxSummarizerInputTokens
        };

        var effective32k = PiStyleCrucibleCompactionStrategy.ResolveEffectiveMaxSummarizerInputTokens(small32k);
        Assert.Equal(24576, effective32k);

        var large128k = new CrucibleCompactionOptions
        {
            ContextWindowTokens = 131072,
            ReserveTokens = 8192,
            MaxSummarizerInputTokens = CrucibleCompactionOptions.DefaultMaxSummarizerInputTokens
        };

        var effective128k = PiStyleCrucibleCompactionStrategy.ResolveEffectiveMaxSummarizerInputTokens(large128k);
        Assert.Equal(CrucibleCompactionOptions.DefaultMaxSummarizerInputTokens, effective128k);
    }

    [Fact]
    public async Task GenerateLlmSummary_ClampsTranscriptPromptToSmallWindow_AndConfiguresOpenAiReasoningProperly()
    {
        var summarizer = new CapturingSummarizerClient();
        var options = new CrucibleCompactionOptions
        {
            ContextWindowTokens = 16384,
            ReserveTokens = 4096,
            KeepRecentTokens = 2048,
            MaxSummarizerInputTokens = 96000,
            ProviderType = LlmProviderType.OpenAiCompatible,
            SupportsReasoning = true,
            SupportsThinking = false,
            SummarizerModelId = "openai/o3-mini"
        };

        var strategy = new PiStyleCrucibleCompactionStrategy(options, summarizer, NullLogger.Instance);
        var messages = BuildLargeConversation(turnCount: 30, charsPerMessage: 3000);
        Assert.True(await strategy.CompactEmergencyAsync(messages));

        Assert.NotNull(summarizer.CapturedOptions);
        Assert.Equal(ReasoningEffort.Low, summarizer.CapturedOptions.Reasoning?.Effort);
        if (summarizer.CapturedOptions.AdditionalProperties != null)
        {
            Assert.False(summarizer.CapturedOptions.AdditionalProperties.ContainsKey("reasoning_effort"));
            Assert.False(summarizer.CapturedOptions.AdditionalProperties.ContainsKey("think"));
        }

        // Summarizer prompt must fit comfortably within clamped 16k - 4k = 12k budget
        var estimator = strategy.ResolveTokenEstimator();
        var promptTokens = ModelCalibratedTokenEstimator.EstimateMessagesTokens(summarizer.CapturedMessages!, estimator);
        Assert.True(promptTokens <= 12288, $"Prompt tokens {promptTokens} exceeded clamped 12,288 ceiling");
    }

    [Fact]
    public async Task GenerateLlmSummary_OpenAiNonReasoningModel_OmitsReasoningOptions()
    {
        var summarizer = new CapturingSummarizerClient();
        var options = new CrucibleCompactionOptions
        {
            ContextWindowTokens = 32768,
            ReserveTokens = 8192,
            KeepRecentTokens = 2048,
            ProviderType = LlmProviderType.OpenAiCompatible,
            SupportsReasoning = false,
            SupportsThinking = false,
            SummarizerModelId = "gpt-4o"
        };

        var strategy = new PiStyleCrucibleCompactionStrategy(options, summarizer, NullLogger.Instance);
        var messages = BuildLargeConversation(turnCount: 10, charsPerMessage: 500);
        Assert.True(await strategy.CompactEmergencyAsync(messages));

        Assert.NotNull(summarizer.CapturedOptions);
        Assert.Null(summarizer.CapturedOptions.Reasoning);
        Assert.Null(summarizer.CapturedOptions.AdditionalProperties);
    }

    [Fact]
    public async Task GenerateLlmSummary_Ollama_GatesThinkFalseOnSupportsThinking_AndInjectsNumCtx()
    {
        var nonThinkingSummarizer = new CapturingSummarizerClient();
        var nonThinkingStrategy = new PiStyleCrucibleCompactionStrategy(
            new CrucibleCompactionOptions
            {
                ContextWindowTokens = 65536,
                ReserveTokens = 8192,
                KeepRecentTokens = 2048,
                ProviderType = LlmProviderType.Ollama,
                SupportsThinking = false,
                NumCtx = 65536,
                SummarizerModelId = "llama3.3:70b"
            },
            nonThinkingSummarizer,
            NullLogger.Instance);

        Assert.True(await nonThinkingStrategy.CompactEmergencyAsync(BuildLargeConversation(turnCount: 10, charsPerMessage: 500)));
        Assert.NotNull(nonThinkingSummarizer.CapturedOptions?.AdditionalProperties);
        Assert.False(nonThinkingSummarizer.CapturedOptions.AdditionalProperties.ContainsKey("think"));
        Assert.Equal(65536, nonThinkingSummarizer.CapturedOptions.AdditionalProperties[OllamaOption.NumCtx.Name]);

        var thinkingSummarizer = new CapturingSummarizerClient();
        var thinkingStrategy = new PiStyleCrucibleCompactionStrategy(
            new CrucibleCompactionOptions
            {
                ContextWindowTokens = 65536,
                ReserveTokens = 8192,
                KeepRecentTokens = 2048,
                ProviderType = LlmProviderType.Ollama,
                SupportsThinking = true,
                NumCtx = 65536,
                SummarizerModelId = "qwen3:32b"
            },
            thinkingSummarizer,
            NullLogger.Instance);

        Assert.True(await thinkingStrategy.CompactEmergencyAsync(BuildLargeConversation(turnCount: 10, charsPerMessage: 500)));
        Assert.NotNull(thinkingSummarizer.CapturedOptions?.AdditionalProperties);
        Assert.Equal(false, thinkingSummarizer.CapturedOptions.AdditionalProperties["think"]);
        Assert.Equal(65536, thinkingSummarizer.CapturedOptions.AdditionalProperties[OllamaOption.NumCtx.Name]);
    }

    private static List<ChatMessage> BuildLargeConversation(int turnCount, int charsPerMessage)
    {
        var list = new List<ChatMessage>
        {
            new(ChatRole.System, "System anchor"),
            new(ChatRole.User, "Initial task anchor")
        };

        var payload = new string('a', charsPerMessage);
        for (int i = 0; i < turnCount; i++)
        {
            list.Add(new ChatMessage(ChatRole.Assistant, $"Turn {i}: {payload}"));
            list.Add(new ChatMessage(ChatRole.User, $"Followup {i}: {payload}"));
        }

        return list;
    }
}
