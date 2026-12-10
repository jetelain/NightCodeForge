using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace NightCodeForge.Agents.Inference;

/// <summary>
/// Centralizes extraction of cached prompt token counts and provider-reported USD call costs
/// from <see cref="UsageDetails"/>, OpenAI SDK <see cref="ChatTokenUsage.Patch"/>, and raw JSON metadata.
/// </summary>
internal static class OpenAiUsageMetadataExtractor
{
    internal const string UsagePropertyKey = "usage";
    internal const string PromptTokensPropertyKey = "prompt_tokens";
    internal const string CompletionTokensPropertyKey = "completion_tokens";
    internal const string PromptTokensDetailsPropertyKey = "prompt_tokens_details";
    internal const string CachedTokensPropertyKey = "cached_tokens";
    internal const string CacheReadInputTokensPropertyKey = "cache_read_input_tokens";
    internal const string CostPropertyKey = "cost";
    private const double MaxSafeDecimalDouble = 7.9e28;
    private static ReadOnlySpan<byte> JsonPathCost => "$.cost"u8;

    public static long? ExtractCachedInputTokens(
        UsageDetails? details,
        AdditionalPropertiesDictionary? additionalProperties = null,
        object? rawRepresentation = null)
    {
        if (details != null)
        {
            if (details.CachedInputTokenCount is >= 0)
            {
                return details.CachedInputTokenCount.Value;
            }

            if (details.AdditionalCounts is { Count: > 0 })
            {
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

                if (cacheReadInputTokens.HasValue)
                {
                    return cacheReadInputTokens.Value;
                }
            }
        }

        var tokenUsage = UnwrapChatTokenUsage(rawRepresentation);
        if (tokenUsage?.InputTokenDetails is { CachedTokenCount: >= 0 } inputDetails)
        {
            return inputDetails.CachedTokenCount;
        }

        return ExtractCachedInputTokensFromRawUsage(additionalProperties);
    }

    public static long? ExtractCachedInputTokens(ChatResponse? response)
    {
        if (response == null)
        {
            return null;
        }

        var fromResponse = ExtractCachedInputTokens(
            response.Usage,
            response.AdditionalProperties,
            response.RawRepresentation);
        if (fromResponse.HasValue)
        {
            return fromResponse.Value;
        }

        if (response.Messages != null)
        {
            foreach (var message in response.Messages)
            {
                if (message.Contents == null)
                {
                    continue;
                }

                foreach (var content in message.Contents)
                {
                    if (content is UsageContent uc)
                    {
                        var fromUsageContent = ExtractCachedInputTokens(
                            uc.Details,
                            uc.AdditionalProperties,
                            uc.RawRepresentation);
                        if (fromUsageContent.HasValue)
                        {
                            return fromUsageContent.Value;
                        }
                    }
                }
            }
        }

        return null;
    }

    public static long? ClampCachedInputTokens(long? cachedInputTokens, long? promptTokens)
    {
        if (cachedInputTokens is not >= 0)
        {
            return null;
        }

        if (promptTokens is >= 0)
        {
            return Math.Min(cachedInputTokens.Value, promptTokens.Value);
        }

        return cachedInputTokens.Value;
    }

    public static (long? InputTokens, long? OutputTokens) ExtractTokenCounts(
        AdditionalPropertiesDictionary? additionalProperties,
        object? rawRepresentation)
    {
        long? inputTokens = null;
        long? outputTokens = null;

        var tokenUsage = UnwrapChatTokenUsage(rawRepresentation);
        if (tokenUsage != null)
        {
            if (tokenUsage.InputTokenCount >= 0)
            {
                inputTokens = tokenUsage.InputTokenCount;
            }

            if (tokenUsage.OutputTokenCount >= 0)
            {
                outputTokens = tokenUsage.OutputTokenCount;
            }
        }

        if ((!inputTokens.HasValue || !outputTokens.HasValue)
            && additionalProperties != null
            && additionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
            && rawUsage is JsonElement je
            && je.ValueKind == JsonValueKind.Object)
        {
            if (!inputTokens.HasValue
                && je.TryGetProperty(PromptTokensPropertyKey, out var pt)
                && pt.TryGetInt64(out var ptVal)
                && ptVal >= 0)
            {
                inputTokens = ptVal;
            }

            if (!outputTokens.HasValue
                && je.TryGetProperty(CompletionTokensPropertyKey, out var ct)
                && ct.TryGetInt64(out var ctVal)
                && ctVal >= 0)
            {
                outputTokens = ctVal;
            }
        }

        return (inputTokens, outputTokens);
    }

    public static decimal? ExtractProviderReportedCostUsd(ChatResponse? response)
    {
        if (response == null)
        {
            return null;
        }

        var fromResponse = ExtractProviderReportedCostUsd(response.RawRepresentation, response.AdditionalProperties);
        if (fromResponse.HasValue)
        {
            return fromResponse.Value;
        }

        if (response.Messages != null)
        {
            foreach (var message in response.Messages)
            {
                if (message.Contents == null)
                {
                    continue;
                }

                foreach (var content in message.Contents)
                {
                    if (content is UsageContent uc)
                    {
                        var fromUsageContent = ExtractProviderReportedCostUsd(uc.RawRepresentation, uc.AdditionalProperties);
                        if (fromUsageContent.HasValue)
                        {
                            return fromUsageContent.Value;
                        }
                    }
                }
            }
        }

        return null;
    }

    public static decimal? ExtractProviderReportedCostUsd(ChatResponseUpdate? update)
    {
        if (update == null)
        {
            return null;
        }

        if (update.Contents != null)
        {
            foreach (var content in update.Contents)
            {
                if (content is UsageContent uc)
                {
                    var fromUsageContent = ExtractProviderReportedCostUsd(uc.RawRepresentation, uc.AdditionalProperties);
                    if (fromUsageContent.HasValue)
                    {
                        return fromUsageContent.Value;
                    }
                }
            }
        }

        return ExtractProviderReportedCostUsd(update.RawRepresentation, update.AdditionalProperties);
    }

    public static decimal? ExtractProviderReportedCostUsd(
        object? rawRepresentation,
        AdditionalPropertiesDictionary? additionalProperties = null)
    {
        var tokenUsage = UnwrapChatTokenUsage(rawRepresentation);
        if (tokenUsage != null)
        {
            var patchCost = ExtractCostFromChatTokenUsagePatch(tokenUsage);
            if (patchCost.HasValue)
            {
                return patchCost.Value;
            }
        }

        return ExtractCostFromAdditionalProperties(additionalProperties);
    }

    private static ChatTokenUsage? UnwrapChatTokenUsage(object? rawRepresentation) =>
        rawRepresentation switch
        {
            ChatTokenUsage usage => usage,
            ChatCompletion completion => completion.Usage,
            StreamingChatCompletionUpdate streamUpdate => streamUpdate.Usage,
            UsageContent usageContent => UnwrapChatTokenUsage(usageContent.RawRepresentation),
            ChatResponse chatResponse => UnwrapChatTokenUsage(chatResponse.RawRepresentation),
            ChatResponseUpdate chatUpdate => UnwrapChatTokenUsage(chatUpdate.RawRepresentation),
            _ => null
        };

    private static decimal? ExtractCostFromChatTokenUsagePatch(ChatTokenUsage tokenUsage)
    {
#pragma warning disable SCME0001
        ref var patch = ref tokenUsage.Patch;
        if (patch.TryGetValue(JsonPathCost, out decimal decCost))
        {
            return decCost >= 0m ? decCost : null;
        }

        if (patch.TryGetValue(JsonPathCost, out double dblCost))
        {
            return double.IsFinite(dblCost) && dblCost >= 0d && dblCost <= MaxSafeDecimalDouble
                ? (decimal)dblCost
                : null;
        }

        if (patch.TryGetValue(JsonPathCost, out string? strCost))
        {
            return TryParseNonNegativeDecimal(strCost, out var parsedCost) ? parsedCost : null;
        }

        if (patch.TryGetJson(JsonPathCost, out var jsonBytes) && !jsonBytes.IsEmpty)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBytes);
                return TryExtractNonNegativeDecimal(doc.RootElement, out var jsonCost) ? jsonCost : null;
            }
            catch (JsonException)
            {
                // Justification: Ignore malformed non-numeric provider cost metadata and fall back to configured rate calculation.
                return null;
            }
        }
#pragma warning restore SCME0001

        return null;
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

    private static decimal? ExtractCostFromAdditionalProperties(AdditionalPropertiesDictionary? additionalProperties)
    {
        if (additionalProperties == null
            || !additionalProperties.TryGetValue(UsagePropertyKey, out var rawUsage)
            || rawUsage is not JsonElement je
            || je.ValueKind != JsonValueKind.Object
            || !je.TryGetProperty(CostPropertyKey, out var costProp))
        {
            return null;
        }

        return TryExtractNonNegativeDecimal(costProp, out var cost) ? cost : null;
    }

    private static bool TryExtractNonNegativeDecimal(JsonElement element, out decimal value)
    {
        value = 0m;
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetDecimal(out var decVal))
            {
                if (decVal >= 0m)
                {
                    value = decVal;
                    return true;
                }

                return false;
            }

            if (element.TryGetDouble(out var dblVal) && double.IsFinite(dblVal) && dblVal >= 0d && dblVal <= MaxSafeDecimalDouble)
            {
                value = (decimal)dblVal;
                return true;
            }

            return false;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return TryParseNonNegativeDecimal(element.GetString(), out value);
        }

        return false;
    }

    private static bool TryParseNonNegativeDecimal(string? raw, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var decVal))
        {
            if (decVal >= 0m)
            {
                value = decVal;
                return true;
            }

            return false;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal)
            && double.IsFinite(dblVal)
            && dblVal >= 0d
            && dblVal <= MaxSafeDecimalDouble)
        {
            value = (decimal)dblVal;
            return true;
        }

        return false;
    }
}
