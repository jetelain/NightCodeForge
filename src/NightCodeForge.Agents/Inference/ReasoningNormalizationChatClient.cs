using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ChatCompletion = OpenAI.Chat.ChatCompletion;
using StreamingChatCompletionUpdate = OpenAI.Chat.StreamingChatCompletionUpdate;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Normalizing <see cref="DelegatingChatClient"/> that extracts non-standard OpenAI-compatible
/// <c>delta.reasoning</c> / <c>message.reasoning</c> fields (deduplicated against
/// <c>Microsoft.Extensions.AI.OpenAI</c>'s <c>reasoning_content</c> mapping) and routes inline
/// <c>&lt;think&gt;...&lt;/think&gt;</c> blocks—including tags split across SSE chunk boundaries—into
/// <see cref="TextReasoningContent"/> updates.
/// </summary>
public sealed class ReasoningNormalizationChatClient : DelegatingChatClient
{
    private static ReadOnlySpan<byte> JsonPathDeltaReasoning => "$.choices[0].delta.reasoning"u8;
    private static ReadOnlySpan<byte> JsonPathDeltaReasoningContent => "$.choices[0].delta.reasoning_content"u8;
    private static ReadOnlySpan<byte> JsonPathMessageReasoning => "$.choices[0].message.reasoning"u8;
    private static ReadOnlySpan<byte> JsonPathMessageReasoningContent => "$.choices[0].message.reasoning_content"u8;

    public ReasoningNormalizationChatClient(IChatClient innerClient)
        : base(innerClient ?? throw new ArgumentNullException(nameof(innerClient)))
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false);
        NormalizeResponse(response);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var state = new StreamNormalizationState();
        string? lastModelId = null;
        string? lastResponseId = null;

        await foreach (var update in base.GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            if (update == null)
            {
                continue;
            }

            lastModelId = update.ModelId ?? lastModelId;
            lastResponseId = update.ResponseId ?? lastResponseId;

            var normalized = NormalizeUpdate(update, state);
            if (normalized != null)
            {
                yield return normalized;
            }
        }

        if (!state.HasStructuredReasoning && state.Parser.Flush() is { } flushed && !string.IsNullOrEmpty(flushed.Text))
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                ModelId = lastModelId,
                ResponseId = lastResponseId,
                Contents =
                [
                    flushed.IsReasoning
                        ? new TextReasoningContent(flushed.Text)
                        : new TextContent(flushed.Text)
                ]
            };
        }
    }

    private static void NormalizeResponse(ChatResponse? response)
    {
        if (response == null)
        {
            return;
        }

        bool hasExistingReasoning = response.Messages != null && response.Messages.Any(HasNonEmptyReasoningContent);
        var completion = response.RawRepresentation as ChatCompletion
            ?? response.Messages?.Select(m => m.RawRepresentation).OfType<ChatCompletion>().FirstOrDefault();
        if (!hasExistingReasoning && completion != null)
        {
            var patchReasoning = TryExtractReasoningFromCompletion(completion);
            if (!string.IsNullOrEmpty(patchReasoning))
            {
                var targetMessage = response.Messages?.FirstOrDefault(m => m.Role == ChatRole.Assistant)
                    ?? response.Messages?.FirstOrDefault();

                if (targetMessage == null)
                {
                    targetMessage = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(patchReasoning)]);
                    response.Messages?.Add(targetMessage);
                }
                else
                {
                    targetMessage.Contents.Insert(0, new TextReasoningContent(patchReasoning));
                }
            }
        }

        if (response.Messages == null || response.Messages.Any(HasNonEmptyReasoningContent))
        {
            return;
        }

        foreach (var message in response.Messages)
        {
            if (message?.Contents == null || message.Contents.Count == 0)
            {
                continue;
            }

            if (!message.Contents.Any(c => c is TextContent tc && !string.IsNullOrEmpty(tc.Text)))
            {
                continue;
            }

            var parser = new ThinkTagStreamParser();
            var normalizedContents = new List<AIContent>(message.Contents.Count);
            foreach (var content in message.Contents)
            {
                if (content is TextContent tc && !string.IsNullOrEmpty(tc.Text))
                {
                    AppendSegments(normalizedContents, parser.ProcessChunk(tc.Text));
                }
                else
                {
                    FlushInto(normalizedContents, parser);
                    normalizedContents.Add(content);
                }
            }

            FlushInto(normalizedContents, parser);

            message.Contents.Clear();
            foreach (var item in normalizedContents)
            {
                message.Contents.Add(item);
            }
        }
    }

    private sealed class StreamNormalizationState
    {
        public ThinkTagStreamParser Parser { get; } = new();
        public bool HasStructuredReasoning { get; private set; }

        public void MarkStructuredReasoningActive(List<AIContent> destination)
        {
            if (HasStructuredReasoning)
            {
                return;
            }

            HasStructuredReasoning = true;
            FlushInto(destination, Parser);
        }
    }

    private static ChatResponseUpdate? NormalizeUpdate(ChatResponseUpdate update, StreamNormalizationState state)
    {
        var normalizedContents = new List<AIContent>();
        bool hadTextInput = false;

        bool updateHasStructuredReasoning = HasNonEmptyReasoningContent(update.Contents);
        string? patchReasoning = null;
        if (!updateHasStructuredReasoning
            && update.RawRepresentation is StreamingChatCompletionUpdate streamUpdate)
        {
            patchReasoning = TryExtractReasoningFromStreamUpdate(streamUpdate);
            if (!string.IsNullOrEmpty(patchReasoning))
            {
                updateHasStructuredReasoning = true;
            }
        }

        if (updateHasStructuredReasoning)
        {
            state.MarkStructuredReasoningActive(normalizedContents);
        }

        if (!string.IsNullOrEmpty(patchReasoning))
        {
            normalizedContents.Add(new TextReasoningContent(patchReasoning));
        }

        if (update.Contents != null && update.Contents.Count > 0)
        {
            foreach (var content in update.Contents)
            {
                if (content is TextContent tc)
                {
                    hadTextInput = true;
                    if (!string.IsNullOrEmpty(tc.Text))
                    {
                        if (state.HasStructuredReasoning)
                        {
                            normalizedContents.Add(new TextContent(tc.Text));
                        }
                        else
                        {
                            AppendSegments(normalizedContents, state.Parser.ProcessChunk(tc.Text));
                        }
                    }
                }
                else if (content is FunctionCallContent)
                {
                    FlushInto(normalizedContents, state.Parser);
                    normalizedContents.Add(content);
                }
                else
                {
                    normalizedContents.Add(content);
                }
            }
        }
        else if (!string.IsNullOrEmpty(update.Text))
        {
            hadTextInput = true;
            if (state.HasStructuredReasoning)
            {
                normalizedContents.Add(new TextContent(update.Text));
            }
            else
            {
                AppendSegments(normalizedContents, state.Parser.ProcessChunk(update.Text));
            }
        }

        if (update.FinishReason != null)
        {
            FlushInto(normalizedContents, state.Parser);
        }

        if (!ShouldEmitNormalizedUpdate(update, normalizedContents, hadTextInput))
        {
            return null;
        }

        return new ChatResponseUpdate
        {
            AuthorName = update.AuthorName,
            Role = update.Role,
            RawRepresentation = update.RawRepresentation,
            AdditionalProperties = update.AdditionalProperties,
            ResponseId = update.ResponseId,
            MessageId = update.MessageId,
            ConversationId = update.ConversationId,
            CreatedAt = update.CreatedAt,
            FinishReason = update.FinishReason,
            ModelId = update.ModelId,
            ContinuationToken = update.ContinuationToken,
            Contents = normalizedContents
        };
    }

    private static bool ShouldEmitNormalizedUpdate(ChatResponseUpdate originalUpdate, List<AIContent> normalizedContents, bool hadTextInput)
    {
        if (normalizedContents.Count > 0 ||
            !hadTextInput ||
            originalUpdate.FinishReason != null ||
            originalUpdate.AdditionalProperties is { Count: > 0 })
        {
            return true;
        }

        if (originalUpdate.RawRepresentation is StreamingChatCompletionUpdate scUpdate &&
            (scUpdate.ToolCallUpdates is { Count: > 0 } || scUpdate.Usage != null || scUpdate.FinishReason != null))
        {
            return true;
        }

        return false;
    }

    private static void AppendSegments(List<AIContent> destination, List<(string Text, bool IsReasoning)> segments)
    {
        foreach (var (text, isReasoning) in segments)
        {
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            destination.Add(isReasoning ? new TextReasoningContent(text) : new TextContent(text));
        }
    }

    private static void FlushInto(List<AIContent> destination, ThinkTagStreamParser parser)
    {
        if (parser.Flush() is { } flushed && !string.IsNullOrEmpty(flushed.Text))
        {
            destination.Add(flushed.IsReasoning
                ? new TextReasoningContent(flushed.Text)
                : new TextContent(flushed.Text));
        }
    }

    private static bool HasNonEmptyReasoningContent(ChatMessage? message) =>
        HasNonEmptyReasoningContent(message?.Contents);

    private static bool HasNonEmptyReasoningContent(IList<AIContent>? contents)
    {
        if (contents == null || contents.Count == 0)
        {
            return false;
        }

        foreach (var content in contents)
        {
            if (content is TextReasoningContent trc && !string.IsNullOrEmpty(trc.Text))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryExtractReasoningFromStreamUpdate(StreamingChatCompletionUpdate streamUpdate)
    {
#pragma warning disable SCME0001
        ref var patch = ref streamUpdate.Patch;
        return TryReadStringFromPatch(ref patch, JsonPathDeltaReasoning)
            ?? TryReadStringFromPatch(ref patch, JsonPathDeltaReasoningContent);
#pragma warning restore SCME0001
    }

    private static string? TryExtractReasoningFromCompletion(ChatCompletion completion)
    {
#pragma warning disable SCME0001
        ref var patch = ref completion.Patch;
        return TryReadStringFromPatch(ref patch, JsonPathMessageReasoning)
            ?? TryReadStringFromPatch(ref patch, JsonPathMessageReasoningContent);
#pragma warning restore SCME0001
    }

#pragma warning disable SCME0001
    private static string? TryReadStringFromPatch(ref JsonPatch patch, ReadOnlySpan<byte> jsonPath)
    {
        if (patch.TryGetValue(jsonPath, out string? value) && !string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (patch.TryGetJson(jsonPath, out var jsonBytes) && !jsonBytes.IsEmpty)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBytes);
                if (doc.RootElement.ValueKind == JsonValueKind.String)
                {
                    var str = doc.RootElement.GetString();
                    return string.IsNullOrEmpty(str) ? null : str;
                }
            }
            catch (JsonException)
            {
                // Justification: Ignore malformed non-string reasoning metadata in provider patch.
            }
        }

        return null;
    }
#pragma warning restore SCME0001
}
