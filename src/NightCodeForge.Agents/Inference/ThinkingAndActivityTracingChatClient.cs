using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Agents.Vision;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using ChatDoneResponseStream = OllamaSharp.Models.Chat.ChatDoneResponseStream;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Server-measured token usage from a completed LLM call.
/// </summary>
/// <param name="InputTokens">Server-measured prompt token count (<c>InputTokenCount</c> / <c>prompt_eval_count</c>).</param>
/// <param name="OutputTokens">Server-measured completion token count (<c>OutputTokenCount</c> / <c>eval_count</c>).</param>
/// <param name="SentMessageCount">Count of included conversation messages sent in the prompt of this call.</param>
/// <param name="ResponseMessageCount">Number of assistant response messages produced by this call.</param>
public readonly record struct MeasuredCallTokenUsage(
    int InputTokens,
    int OutputTokens,
    int SentMessageCount,
    int ResponseMessageCount = 1);

/// <summary>
/// IChatClient middleware (dual-seam transcript logger) modeled after ComicGen's LiveLogChatClient.
/// Placed on the inner IChatClient passed to MAF or agent harnesses.
/// Captures prompt injections, tool schemas, streaming reasoning traces (TextReasoningContent),
/// and tool execution calls to provide complete inspectability of what MAF and the model produce.
/// </summary>
public class ThinkingAndActivityTracingChatClient : DelegatingChatClient
{
    private const string UsagePropertyKey = "usage";
    private const string PromptTokensPropertyKey = "prompt_tokens";
    private const string CompletionTokensPropertyKey = "completion_tokens";
    private const string PromptTokensDetailsPropertyKey = "prompt_tokens_details";
    private const string CachedTokensPropertyKey = "cached_tokens";
    private const string CacheReadInputTokensPropertyKey = "cache_read_input_tokens";
    private const string PromptEvalDurationPropertyKey = "prompt_eval_duration";
    private const char TimeSpanSeparator = ':';
    private const double NanosecondsPerMillisecond = 1_000_000.0;

    private readonly List<TranscriptEntry> _capturedEntries = new();
    private readonly object _lock = new();
    private readonly Action<TranscriptEntry>? _onEntry;
    private readonly IAgentActivityStreamer? _activityStreamer;
    private readonly string? _sessionId;
    private readonly int _taskId;
    private readonly string _stageId;
    private Action<MeasuredCallTokenUsage>? _onMeasuredUsage;
    private MeasuredCallTokenUsage? _lastMeasuredUsage;
    private long _totalMeasuredInputTokens;
    private long _totalMeasuredOutputTokens;
    private long? _totalMeasuredCachedInputTokens;
    private long _totalInferenceDurationTicks;
    private TimeSpan _totalPrefillDuration;

    public string? LastCapturedSystemPrompt { get; private set; }
    public IReadOnlyList<string> LastCapturedTools { get; private set; } = Array.Empty<string>();
    public string? DetectedMafConfiguration { get; private set; }

    /// <summary>Cumulative server-measured prompt tokens across all completed LLM calls on this client.</summary>
    public long TotalMeasuredInputTokens
    {
        get
        {
            lock (_lock)
            {
                return _totalMeasuredInputTokens;
            }
        }
    }

    /// <summary>Cumulative server-measured completion tokens across all completed LLM calls on this client.</summary>
    public long TotalMeasuredOutputTokens
    {
        get
        {
            lock (_lock)
            {
                return _totalMeasuredOutputTokens;
            }
        }
    }

    /// <summary>Cumulative pure LLM inference duration in milliseconds across all model calls on this client, excluding tool execution.</summary>
    public long TotalInferenceDurationMs
    {
        get
        {
            lock (_lock)
            {
                return (long)Stopwatch.GetElapsedTime(0, _totalInferenceDurationTicks).TotalMilliseconds;
            }
        }
    }

    /// <summary>
    /// Cumulative provider-reported cached input tokens across completed LLM calls on this client,
    /// or <see langword="null"/> when no call reported cached token counts.
    /// </summary>
    public long? TotalMeasuredCachedInputTokens
    {
        get
        {
            lock (_lock)
            {
                return _totalMeasuredCachedInputTokens;
            }
        }
    }

    /// <summary>Cumulative prompt prefill duration in milliseconds across all model calls on this client.</summary>
    public long TotalPrefillDurationMs
    {
        get
        {
            lock (_lock)
            {
                return (long)_totalPrefillDuration.TotalMilliseconds;
            }
        }
    }

    /// <summary>Latest server-measured token usage reported by a completed call through this client.</summary>
    public MeasuredCallTokenUsage? LastMeasuredUsage
    {
        get
        {
            lock (_lock)
            {
                return _lastMeasuredUsage;
            }
        }
    }

    /// <summary>
    /// Registers a listener invoked whenever a completed LLM call reports measured token usage.
    /// </summary>
    public void SetMeasuredUsageCallback(Action<MeasuredCallTokenUsage>? callback)
    {
        lock (_lock)
        {
            _onMeasuredUsage = callback;
        }
    }

    /// <summary>Separator placed between <c>ChatOptions.Instructions</c> and System messages found in the history.</summary>
    public const string SystemMessageSeparator = "\n\n--- [System message in chat history] ---\n\n";

    /// <summary>Maximum number of model-call snapshots kept in memory (first <see cref="RetainedLeadingModelCalls"/> plus the most recent ones).</summary>
    public const int MaxRetainedModelCalls = 300;
    public const int RetainedLeadingModelCalls = 100;

    private readonly List<ModelCallSnapshot> _modelCalls = new();
    private readonly HashSet<string> _recordedInjectedVisualKeys = new(StringComparer.Ordinal);
    private List<ModelCallMessage> _previousMessages = new();
    private string? _previousInstructions;
    private string? _previousToolsSignature;
    private int _callCount;

    /// <summary>Total number of requests sent to the model so far (not capped by <see cref="MaxRetainedModelCalls"/>).</summary>
    public int TotalModelCalls
    {
        get
        {
            lock (_lock)
            {
                return _callCount;
            }
        }
    }

    /// <summary>
    /// Every request sent to the model, as seen at this seam (after MAF providers, compaction and any other
    /// middleware placed above this client). Each entry is diffed against the previous request.
    /// </summary>
    public IReadOnlyList<ModelCallSnapshot> ModelCalls
    {
        get
        {
            lock (_lock)
            {
                return _modelCalls.ToList();
            }
        }
    }

    public IReadOnlyList<TranscriptEntry> CapturedEntries
    {
        get
        {
            lock (_lock)
            {
                return _capturedEntries.ToList();
            }
        }
    }

    public ThinkingAndActivityTracingChatClient(IChatClient innerClient)
        : this(innerClient, null, null, null, 0, "execution")
    {
    }

    public ThinkingAndActivityTracingChatClient(
        IChatClient innerClient,
        Action<TranscriptEntry>? onEntry,
        IAgentActivityStreamer? activityStreamer,
        string? sessionId,
        int taskId,
        string stageId)
        : base(innerClient)
    {
        _onEntry = onEntry;
        _activityStreamer = activityStreamer;
        _sessionId = sessionId;
        _taskId = taskId;
        _stageId = stageId;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messages = chatMessages.ToList();
        InspectIncomingRequest(messages, options);

        ChatResponse response;
        long inferenceStartTicks = Stopwatch.GetTimestamp();
        try
        {
            response = await base.GetResponseAsync(messages, options, cancellationToken);
        }
        finally
        {
            AddInferenceDurationTicks(Stopwatch.GetTimestamp() - inferenceStartTicks);
        }

        ProcessResponseMessages(response.Messages);

        var usageDetails = response.Usage
            ?? response.Messages?
                .SelectMany(m => m.Contents ?? Array.Empty<AIContent>())
                .OfType<UsageContent>()
                .Select(uc => uc.Details)
                .FirstOrDefault(d => d != null);

        if (usageDetails != null)
        {
            var (inputTokens, outputTokens) = ExtractUsageTokens(usageDetails);
            int responseMsgCount = response.Messages is { Count: > 0 } ? response.Messages.Count : 1;
            int sentIncludedCount = Math.Max(0, messages.Count - CountNewlyInjectedMiddlewareMessages(messages));
            RecordMeasuredUsage(inputTokens, outputTokens, sentIncludedCount, responseMsgCount);
        }

        long? cachedInputTokens = usageDetails != null
            ? ExtractCachedInputTokens(usageDetails)
            : null;
        cachedInputTokens ??= ExtractCachedInputTokensFromRawUsage(response.AdditionalProperties);
        RecordMeasuredCachedInputTokens(cachedInputTokens);

        if (TryExtractProviderPrefillDuration(response.AdditionalProperties, response.RawRepresentation, out var providerPrefill))
        {
            AddPrefillDuration(providerPrefill);
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var messages = chatMessages.ToList();
        InspectIncomingRequest(messages, options);

        var reasoningBuilder = new StringBuilder();
        var textBuilder = new StringBuilder();
        var functionCalls = new List<FunctionCallContent>();
        int? measuredInputTokens = null;
        int? measuredOutputTokens = null;
        long? measuredCachedInputTokens = null;
        bool sawUsageContent = false;
        bool sawUsageContentCachedTokens = false;
        long callInferenceTicksBeforeFirstContent = 0;
        bool sawFirstNonEmptyContent = false;
        TimeSpan? providerPrefillDuration = null;

        IAsyncEnumerator<ChatResponseUpdate> enumerator;
        long openStartTicks = Stopwatch.GetTimestamp();
        try
        {
            enumerator = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        finally
        {
            long openElapsedTicks = Stopwatch.GetTimestamp() - openStartTicks;
            AddInferenceDurationTicks(openElapsedTicks);
            if (openElapsedTicks > 0)
            {
                callInferenceTicksBeforeFirstContent += openElapsedTicks;
            }
        }

        await using (enumerator)
        {
            try
            {
                while (true)
                {
                    ChatResponseUpdate? update = null;
                    bool hasMore = false;
                    try
                    {
                        long chunkStartTicks = Stopwatch.GetTimestamp();
                        try
                        {
                            hasMore = await enumerator.MoveNextAsync();
                            if (hasMore)
                            {
                                update = enumerator.Current;
                            }
                        }
                        finally
                        {
                            long chunkElapsedTicks = Stopwatch.GetTimestamp() - chunkStartTicks;
                            AddInferenceDurationTicks(chunkElapsedTicks);
                            if (!sawFirstNonEmptyContent && chunkElapsedTicks > 0)
                            {
                                callInferenceTicksBeforeFirstContent += chunkElapsedTicks;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        FlushStream(reasoningBuilder, textBuilder, functionCalls);
                        throw;
                    }

                    if (!hasMore || update == null)
                    {
                        break;
                    }

                    if (TryExtractProviderPrefillDuration(update.AdditionalProperties, update.RawRepresentation, out var chunkProviderPrefill))
                    {
                        providerPrefillDuration = chunkProviderPrefill;
                    }

                    if (!sawFirstNonEmptyContent && TelemetryChatClient.HasNonEmptyStreamContent(update))
                    {
                        sawFirstNonEmptyContent = true;
                    }

                    if (update.Contents != null)
                    {
                        foreach (var content in update.Contents)
                        {
                            if (content is FunctionCallContent fc)
                            {
                                functionCalls.Add(fc);
                            }
                            else if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                            {
                                reasoningBuilder.Append(reasoning.Text);
                                BroadcastStreamDelta(AgentActivityKind.ThinkingDelta, reasoning.Text, cancellationToken);
                            }
                            else if (content is UsageContent uc && uc.Details != null)
                            {
                                sawUsageContent = true;
                                var (ucInput, ucOutput) = ExtractUsageTokens(uc.Details);
                                if (ucInput > 0)
                                {
                                    measuredInputTokens = ucInput;
                                }
                                if (ucOutput >= 0 && (uc.Details.OutputTokenCount.HasValue || ucOutput > 0))
                                {
                                    measuredOutputTokens = ucOutput;
                                }
                                var ucCached = ExtractCachedInputTokens(uc.Details);
                                if (ucCached.HasValue)
                                {
                                    sawUsageContentCachedTokens = true;
                                    measuredCachedInputTokens = ucCached.Value;
                                }
                            }
                        }
                    }

                    if (update.AdditionalProperties != null
                        && update.AdditionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
                        && rawUsage is JsonElement je && je.ValueKind == JsonValueKind.Object)
                    {
                        if (!sawUsageContent)
                        {
                            if (je.TryGetProperty(PromptTokensPropertyKey, out var pt) && pt.TryGetInt32(out var ptVal) && ptVal > 0)
                            {
                                measuredInputTokens = ptVal;
                            }
                            if (je.TryGetProperty(CompletionTokensPropertyKey, out var ct) && ct.TryGetInt32(out var ctVal) && ctVal >= 0)
                            {
                                measuredOutputTokens = ctVal;
                            }
                        }

                        if (!sawUsageContentCachedTokens)
                        {
                            var rawCached = ExtractCachedInputTokensFromRawUsage(update.AdditionalProperties);
                            if (rawCached.HasValue)
                            {
                                measuredCachedInputTokens = rawCached.Value;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        textBuilder.Append(update.Text);
                        BroadcastStreamDelta(AgentActivityKind.MessageDelta, update.Text, cancellationToken);
                    }

                    yield return update;
                }
            }
            finally
            {
                if (providerPrefillDuration.HasValue)
                {
                    AddPrefillDuration(providerPrefillDuration.Value);
                }
                else if (sawFirstNonEmptyContent && callInferenceTicksBeforeFirstContent > 0)
                {
                    AddPrefillDuration(Stopwatch.GetElapsedTime(0, callInferenceTicksBeforeFirstContent));
                }
            }
        }

        FlushStream(reasoningBuilder, textBuilder, functionCalls);
        RecordMeasuredCachedInputTokens(measuredCachedInputTokens);
        if (measuredInputTokens.HasValue || measuredOutputTokens.HasValue)
        {
            int sentIncludedCount = Math.Max(0, messages.Count - CountNewlyInjectedMiddlewareMessages(messages));
            RecordMeasuredUsage(measuredInputTokens ?? 0, measuredOutputTokens ?? 0, sentIncludedCount, 1);
        }
    }

    private static (int InputTokens, int OutputTokens) ExtractUsageTokens(UsageDetails details)
    {
        int inputTokens = details.InputTokenCount.HasValue ? (int)details.InputTokenCount.Value : 0;
        int outputTokens = details.OutputTokenCount.HasValue ? (int)details.OutputTokenCount.Value : 0;
        int reasoningTokens = 0;

        if (details.AdditionalCounts != null)
        {
            foreach (var (k, v) in details.AdditionalCounts)
            {
                if (k.Contains("reason", StringComparison.OrdinalIgnoreCase) && v > reasoningTokens)
                {
                    reasoningTokens = (int)v;
                }
            }
        }

        if (outputTokens < reasoningTokens)
        {
            outputTokens = reasoningTokens;
        }

        return (inputTokens, outputTokens);
    }

    private void RecordMeasuredUsage(int inputTokens, int outputTokens, int sentMessageCount, int responseMessageCount)
    {
        if (inputTokens <= 0 && outputTokens <= 0)
        {
            return;
        }

        var usage = new MeasuredCallTokenUsage(
            Math.Max(0, inputTokens),
            Math.Max(0, outputTokens),
            Math.Max(0, sentMessageCount),
            Math.Max(1, responseMessageCount));

        Action<MeasuredCallTokenUsage>? callback;
        lock (_lock)
        {
            _lastMeasuredUsage = usage;
            _totalMeasuredInputTokens += usage.InputTokens;
            _totalMeasuredOutputTokens += usage.OutputTokens;
            callback = _onMeasuredUsage;
        }

        callback?.Invoke(usage);
    }

    private void AddInferenceDurationTicks(long elapsedTicks)
    {
        if (elapsedTicks <= 0)
        {
            return;
        }

        lock (_lock)
        {
            _totalInferenceDurationTicks += elapsedTicks;
        }
    }

    private void RecordMeasuredCachedInputTokens(long? cachedInputTokens)
    {
        if (cachedInputTokens is not >= 0)
        {
            return;
        }

        lock (_lock)
        {
            _totalMeasuredCachedInputTokens = (_totalMeasuredCachedInputTokens ?? 0L) + cachedInputTokens.Value;
        }
    }

    private void AddPrefillDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return;
        }

        lock (_lock)
        {
            _totalPrefillDuration += duration;
        }
    }

    private static long? ExtractCachedInputTokens(UsageDetails details)
    {
        if (details.CachedInputTokenCount is >= 0)
        {
            return details.CachedInputTokenCount.Value;
        }

        if (details.AdditionalCounts == null || details.AdditionalCounts.Count == 0)
        {
            return null;
        }

        long? cacheReadInputTokens = null;
        foreach (var (key, value) in details.AdditionalCounts)
        {
            if (value < 0)
            {
                continue;
            }

            if (string.Equals(key, CachedTokensPropertyKey, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            if (string.Equals(key, CacheReadInputTokensPropertyKey, StringComparison.OrdinalIgnoreCase))
            {
                cacheReadInputTokens = value;
            }
        }

        return cacheReadInputTokens;
    }

    private static long? ExtractCachedInputTokensFromRawUsage(AdditionalPropertiesDictionary? additionalProperties)
    {
        if (additionalProperties == null
            || !additionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
            || rawUsage is not JsonElement je
            || je.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (je.TryGetProperty(PromptTokensDetailsPropertyKey, out var details)
            && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty(CachedTokensPropertyKey, out var nestedCached)
            && nestedCached.TryGetInt64(out var nestedVal)
            && nestedVal >= 0)
        {
            return nestedVal;
        }

        if (je.TryGetProperty(CachedTokensPropertyKey, out var directCached)
            && directCached.TryGetInt64(out var directVal)
            && directVal >= 0)
        {
            return directVal;
        }

        if (je.TryGetProperty(CacheReadInputTokensPropertyKey, out var cacheRead)
            && cacheRead.TryGetInt64(out var cacheReadVal)
            && cacheReadVal >= 0)
        {
            return cacheReadVal;
        }

        return null;
    }

    private static bool TryExtractProviderPrefillDuration(
        AdditionalPropertiesDictionary? additionalProperties,
        object? rawRepresentation,
        out TimeSpan duration)
    {
        if (additionalProperties != null
            && additionalProperties.TryGetValue(PromptEvalDurationPropertyKey, out var rawValue)
            && rawValue != null)
        {
            switch (rawValue)
            {
                case TimeSpan ts when ts > TimeSpan.Zero:
                    duration = ts;
                    return true;
                case long ns when TryNanosecondsToTimeSpan(ns, out duration):
                    return true;
                case int nsInt when TryNanosecondsToTimeSpan(nsInt, out duration):
                    return true;
                case double nsDouble when TryNanosecondsToTimeSpan(nsDouble, out duration):
                    return true;
                case JsonElement je:
                    if (je.ValueKind == JsonValueKind.Number
                        && ((je.TryGetInt64(out var jeNs) && TryNanosecondsToTimeSpan(jeNs, out duration))
                            || (je.TryGetDouble(out var jeDouble) && TryNanosecondsToTimeSpan(jeDouble, out duration))))
                    {
                        return true;
                    }
                    if (je.ValueKind == JsonValueKind.String
                        && TryParseTimeSpanString(je.GetString(), out duration))
                    {
                        return true;
                    }
                    break;
                case string s when TryParseTimeSpanString(s, out duration):
                    return true;
            }
        }

        if (rawRepresentation is ChatDoneResponseStream { PromptEvalDuration: > 0 } doneStream
            && TryNanosecondsToTimeSpan(doneStream.PromptEvalDuration, out duration))
        {
            return true;
        }

        duration = TimeSpan.Zero;
        return false;
    }

    private static bool TryNanosecondsToTimeSpan(double nanoseconds, out TimeSpan duration)
    {
        if (nanoseconds > 0 && double.IsFinite(nanoseconds))
        {
            double ms = nanoseconds / NanosecondsPerMillisecond;
            if (ms < TimeSpan.MaxValue.TotalMilliseconds)
            {
                var ts = TimeSpan.FromMilliseconds(ms);
                if (ts > TimeSpan.Zero)
                {
                    duration = ts;
                    return true;
                }
            }
        }

        duration = TimeSpan.Zero;
        return false;
    }

    private static bool TryParseTimeSpanString(string? text, out TimeSpan duration)
    {
        if (!string.IsNullOrWhiteSpace(text)
            && text.Contains(TimeSpanSeparator)
            && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var parsed)
            && parsed > TimeSpan.Zero)
        {
            duration = parsed;
            return true;
        }

        duration = TimeSpan.Zero;
        return false;
    }

    private void InspectIncomingRequest(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        // 1. Inspect Tools Catalog
        if (options?.Tools != null && options.Tools.Count > 0)
        {
            var tools = options.Tools.Select(t => t.Name).ToList();
            LastCapturedTools = tools;
        }

        // 2. Inspect the effective system prompt: ChatOptions.Instructions plus any System message present in the history.
        var instructions = options?.Instructions;
        var systemMessageTexts = messages
            .Where(m => m.Role == ChatRole.System && !string.IsNullOrEmpty(m.Text))
            .Select(m => m.Text)
            .ToList();

        string? systemText = null;
        if (!string.IsNullOrEmpty(instructions) && systemMessageTexts.Count > 0)
        {
            systemText = instructions + SystemMessageSeparator + string.Join(SystemMessageSeparator, systemMessageTexts);
        }
        else if (!string.IsNullOrEmpty(instructions))
        {
            systemText = instructions;
        }
        else if (systemMessageTexts.Count > 0)
        {
            systemText = string.Join(SystemMessageSeparator, systemMessageTexts);
        }

        if (!string.IsNullOrEmpty(systemText))
        {
            LastCapturedSystemPrompt = systemText;

            // Detect MAF provider signatures
            var mafFeatures = new List<string>();
            if (systemText.Contains("Current Tasks:") || systemText.Contains("todo_")) mafFeatures.Add("TodoProvider: active");
            if (systemText.Contains("agent_mode") || systemText.Contains("mode_")) mafFeatures.Add("AgentModeProvider: active");
            if (systemText.Contains("file_memory")) mafFeatures.Add("FileMemory: active");
            if (systemText.Contains("available_skills")) mafFeatures.Add("AgentSkillsProvider: active");

            if (mafFeatures.Count > 0)
            {
                DetectedMafConfiguration = string.Join("; ", mafFeatures);
            }
        }

        // 3. Record any newly injected visual user turns for SQLite crash-recovery parity.
        RecordNewlyInjectedVisualTurns(messages);

        // 4. Record the full request (as sent to the model), diffed against the previous one.
        RecordModelCall(messages, options);
    }

    private static bool HasTrueProperty(ChatMessage msg, string key) =>
        msg.AdditionalProperties != null &&
        msg.AdditionalProperties.TryGetValue(key, out var flag) &&
        (flag is true || (flag is JsonElement je && je.ValueKind == JsonValueKind.True));

    private static int CountNewlyInjectedMiddlewareMessages(IReadOnlyList<ChatMessage> messages)
    {
        int count = 0;
        foreach (var msg in messages)
        {
            if (HasTrueProperty(msg, MultimodalToolInjectionChatClient.PropNewlyInjectedInMiddleware))
            {
                count++;
            }
        }
        return count;
    }

    private void RecordNewlyInjectedVisualTurns(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var msg in messages)
        {
            if (msg.Role != ChatRole.User || msg.AdditionalProperties == null)
            {
                continue;
            }

            if (!HasTrueProperty(msg, VisionConstants.PropIsInjectedVisual) ||
                !HasTrueProperty(msg, MultimodalToolInjectionChatClient.PropNewlyInjectedInMiddleware))
            {
                continue;
            }

            if (msg.Contents == null || msg.Contents.Count == 0)
            {
                continue;
            }

            var imageRefs = new List<ConversationHistorySerializer.SerializedImageRef>();
            var textLines = new List<string>();
            var keyParts = new List<string>();

            foreach (var content in msg.Contents)
            {
                if (content is TextContent tc && !string.IsNullOrWhiteSpace(tc.Text))
                {
                    textLines.Add(tc.Text);
                }
                else if (content is DataContent dc && dc.HasTopLevelMediaType(VisionConstants.TopLevelImageMediaType))
                {
                    var sourcePath = MultimodalToolInjectionChatClient.ResolveDataContentSourcePath(dc);
                    var width = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionConstants.PropWidthPx);
                    var height = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionConstants.PropHeightPx);
                    var sha = MultimodalToolInjectionChatClient.ResolveDataContentStringProperty(dc, VisionConstants.PropSha256);
                    var cid = MultimodalToolInjectionChatClient.ResolveDataContentStringProperty(dc, VisionConstants.PropCallId);

                    imageRefs.Add(new ConversationHistorySerializer.SerializedImageRef(
                        SourcePath: sourcePath,
                        MediaType: dc.MediaType,
                        Sha256: sha,
                        WidthPx: width,
                        HeightPx: height,
                        CallId: cid));
                    keyParts.Add($"{cid}|{sourcePath}|{sha}");
                }
            }

            if (imageRefs.Count == 0)
            {
                continue;
            }

            var dedupKey = string.Join(";", keyParts);
            bool shouldRecord;
            lock (_lock)
            {
                shouldRecord = _recordedInjectedVisualKeys.Add(dedupKey);
            }

            if (shouldRecord)
            {
                var summaryText = textLines.Count > 0 ? string.Join("\n", textLines) : string.Empty;
                var metaJson = ConversationHistorySerializer.BuildVisualTurnMetadataJson(imageRefs, isInjectedVisual: true);
                AddEntry(new TranscriptEntry(DateTime.UtcNow, "USER", summaryText, MetadataJson: metaJson));
            }
        }
    }

    private void RecordModelCall(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var rendered = messages.Select(m => new ModelCallMessage(RoleName(m.Role), DescribeMessage(m))).ToList();

        int prefix = 0;
        while (prefix < rendered.Count && prefix < _previousMessages.Count && rendered[prefix] == _previousMessages[prefix])
        {
            prefix++;
        }
        bool rewritten = _previousMessages.Count > prefix;

        var instructions = options?.Instructions;
        bool instructionsChanged = _callCount == 0 || !string.Equals(instructions, _previousInstructions, StringComparison.Ordinal);

        var toolSnapshots = (options?.Tools ?? new List<AITool>()).Select(DescribeTool).ToList();
        var toolsSignature = string.Join("\n", toolSnapshots.Select(t => $"{t.Name}\u0001{t.Description}\u0001{t.JsonSchema}"));
        bool toolsChanged = _callCount == 0 || !string.Equals(toolsSignature, _previousToolsSignature, StringComparison.Ordinal);

        var optionsSummary = DescribeOptions(options);

        _callCount++;
        var snapshot = new ModelCallSnapshot(
            Index: _callCount,
            Timestamp: DateTime.UtcNow,
            TotalMessages: rendered.Count,
            UnchangedPrefixCount: prefix,
            HistoryRewritten: rewritten,
            Messages: rendered.Skip(prefix).ToList(),
            InstructionsChanged: instructionsChanged,
            Instructions: instructionsChanged ? instructions : null,
            ToolsChanged: toolsChanged,
            ToolCount: toolSnapshots.Count,
            Tools: toolsChanged ? toolSnapshots : null,
            OptionsSummary: optionsSummary);

        _previousMessages = rendered;
        _previousInstructions = instructions;
        _previousToolsSignature = toolsSignature;

        lock (_lock)
        {
            _modelCalls.Add(snapshot);
            // Keep the first calls and the most recent ones; the renderer reports the gap.
            if (_modelCalls.Count > MaxRetainedModelCalls)
            {
                _modelCalls.RemoveAt(RetainedLeadingModelCalls);
            }
        }
    }

    private static string RoleName(ChatRole role) => role.Value;

    /// <summary>Renders every content item of a message (text, reasoning, tool calls and results...).</summary>
    public static string DescribeMessage(ChatMessage message)
    {
        var parts = new List<string>();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoning:
                    parts.Add($"[reasoning] {reasoning.Text}");
                    break;
                case TextContent text:
                    parts.Add(text.Text);
                    break;
                case FunctionCallContent call:
                    var args = call.Arguments != null ? SafeSerialize(call.Arguments) : "{}";
                    parts.Add($"[tool call] {call.Name}({args})");
                    break;
                case FunctionResultContent result:
                    var value = result.Result is string s ? s : SafeSerialize(result.Result);
                    parts.Add($"[tool result {result.CallId}] {value}");
                    break;
                case DataContent dc when dc.HasTopLevelMediaType(VisionConstants.TopLevelImageMediaType):
                    var width = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionConstants.PropWidthPx);
                    var height = MultimodalToolInjectionChatClient.ResolveDataContentIntProperty(dc, VisionConstants.PropHeightPx);
                    var sha = MultimodalToolInjectionChatClient.ResolveDataContentStringProperty(dc, VisionConstants.PropSha256);
                    parts.Add(VisionConstants.FormatTranscriptImageSummary(dc.MediaType, width, height, dc.Data.Length, sha));
                    break;
                default:
                    parts.Add($"[{content.GetType().Name}]");
                    break;
            }
        }

        if (parts.Count == 0 && !string.IsNullOrEmpty(message.Text))
        {
            parts.Add(message.Text);
        }

        return string.Join("\n", parts);
    }

    private static ToolSchemaSnapshot DescribeTool(AITool tool)
    {
        string? schema = null;
        if (tool is AIFunctionDeclaration declaration)
        {
            try { schema = declaration.JsonSchema.GetRawText(); }
            catch (Exception) { /* JsonSchema may be uninitialized or unsupported */ schema = null; }
        }

        return new ToolSchemaSnapshot(tool.Name, tool.Description, schema);
    }

    private static string DescribeOptions(ChatOptions? options)
    {
        if (options == null) return "(no options)";

        var sb = new StringBuilder();
        sb.AppendLine($"model: {options.ModelId ?? "(default)"}");
        if (options.Temperature.HasValue) sb.AppendLine($"temperature: {options.Temperature.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (options.MaxOutputTokens.HasValue) sb.AppendLine($"max_output_tokens: {options.MaxOutputTokens.Value}");
        if (options.ToolMode != null) sb.AppendLine($"tool_mode: {options.ToolMode}");
        if (options.AdditionalProperties is { Count: > 0 })
        {
            sb.AppendLine($"additional_properties: {SafeSerialize(options.AdditionalProperties)}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string SafeSerialize(object? value)
    {
        if (value == null) return "null";
        try { return JsonSerializer.Serialize(value); }
        catch (Exception) { /* Fallback for types that fail System.Text.Json serialization */ return value.ToString() ?? string.Empty; }
    }

    private void ProcessResponseMessages(IEnumerable<ChatMessage>? responseMessages)
    {
        if (responseMessages == null) return;

        foreach (var msg in responseMessages)
        {
            if (msg.Contents != null)
            {
                foreach (var content in msg.Contents)
                {
                    if (content is TextReasoningContent reasoning && !string.IsNullOrWhiteSpace(reasoning.Text))
                    {
                        AddEntry(new TranscriptEntry(DateTime.UtcNow, "THINKING", reasoning.Text));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(msg.Text))
            {
                AddEntry(new TranscriptEntry(DateTime.UtcNow, "ASSISTANT", msg.Text));
            }

            if (msg.Contents != null)
            {
                foreach (var content in msg.Contents)
                {
                    if (content is FunctionCallContent fc)
                    {
                        var args = fc.Arguments != null ? JsonSerializer.Serialize(fc.Arguments) : "{}";
                        AddEntry(new TranscriptEntry(DateTime.UtcNow, "TOOL", string.Empty, fc.Name, args, CallId: fc.CallId));
                    }
                }
            }
        }
    }

    private void FlushStream(StringBuilder reasoningBuilder, StringBuilder textBuilder, List<FunctionCallContent> functionCalls)
    {
        var reasoningText = reasoningBuilder.ToString();
        if (!string.IsNullOrWhiteSpace(reasoningText))
        {
            AddEntry(new TranscriptEntry(DateTime.UtcNow, "THINKING", reasoningText));
        }

        var assistantText = textBuilder.ToString();
        if (!string.IsNullOrWhiteSpace(assistantText))
        {
            AddEntry(new TranscriptEntry(DateTime.UtcNow, "ASSISTANT", assistantText));
        }

        if (functionCalls.Count > 0)
        {
            foreach (var fc in functionCalls)
            {
                var args = fc.Arguments != null ? JsonSerializer.Serialize(fc.Arguments) : "{}";
                AddEntry(new TranscriptEntry(DateTime.UtcNow, "TOOL", string.Empty, fc.Name, args, CallId: fc.CallId));
            }
        }
    }

    private void AddEntry(TranscriptEntry entry)
    {
        lock (_lock)
        {
            _capturedEntries.Add(entry);
        }
        _onEntry?.Invoke(entry);
    }

    private void BroadcastStreamDelta(AgentActivityKind kind, string content, CancellationToken ct)
    {
        if (_activityStreamer != null && !string.IsNullOrEmpty(_sessionId))
        {
            var evt = new AgentActivityEvent(_sessionId, _taskId, _stageId, kind, content, DateTime.UtcNow);
            try
            {
                var broadcast = _activityStreamer.BroadcastAsync(evt, ct);
                // Observe faults: a failing live feed must not surface as an unobserved task exception.
                _ = broadcast.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception)
            {
                // A failing live feed must never break the model stream.
            }
        }
    }
}
