using System.Text.Json;
using System.Text.RegularExpressions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Inference;

/// <summary>
/// Parses the <c>POST /api/show</c> payload shared by Ollama and (proxied) OllamaRouter:
/// effective context window and declared capabilities. Never throws on absent fields.
/// </summary>
internal static partial class OllamaShowParser
{
    public const string ThinkingCapability = "thinking";
    public const string VisionCapability = "vision";

    private const string ParametersProperty = "parameters";
    private const string ModelInfoProperty = "model_info";
    private const string DetailsProperty = "details";
    private const string CapabilitiesProperty = "capabilities";
    private const string ProjectorInfoProperty = "projector_info";
    private const string ValuesProperty = "values";
    private const string DefaultProperty = "default";
    private const string ContextLengthSuffix = ".context_length";

    [GeneratedRegex(@"(?:^|\n)\s*num_ctx\s+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex NumCtxRegex();

    internal readonly record struct OllamaShowContextWindow(int? ExplicitNumCtx, int? ArchitecturalContextLength)
    {
        public int? EffectiveContextWindow => ExplicitNumCtx ?? ArchitecturalContextLength;
    }

    /// <summary>
    /// Modelfile <c>num_ctx</c> when set, otherwise the architecture <c>*.context_length</c>.
    /// </summary>
    public static int? ParseContextWindow(JsonElement root) =>
        ParseContextWindowDetails(root).EffectiveContextWindow;

    /// <summary>
    /// Parses both explicit Modelfile <c>num_ctx</c> and architectural <c>model_info["*.context_length"]</c>
    /// separately so standalone Ollama can cap architectural limits without overriding explicit Modelfile settings.
    /// </summary>
    public static OllamaShowContextWindow ParseContextWindowDetails(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        int? explicitNumCtx = null;
        if (root.TryGetProperty(ParametersProperty, out var parameters) && parameters.ValueKind == JsonValueKind.String)
        {
            var match = NumCtxRegex().Match(parameters.GetString() ?? string.Empty);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var numCtx) && numCtx > 0)
            {
                explicitNumCtx = numCtx;
            }
        }

        int? architecturalContextLength = null;
        if (root.TryGetProperty(ModelInfoProperty, out var modelInfo) && modelInfo.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in modelInfo.EnumerateObject())
            {
                if (property.Name.EndsWith(ContextLengthSuffix, StringComparison.OrdinalIgnoreCase)
                    && property.Value.TryGetInt32(out var contextLength)
                    && contextLength > 0)
                {
                    architecturalContextLength = contextLength;
                    break;
                }
            }
        }

        return new OllamaShowContextWindow(explicitNumCtx, architecturalContextLength);
    }

    /// <summary>
    /// Parses the <c>thinking</c> capability metadata from <c>POST /api/show</c> JSON response.
    /// Handles <c>thinking.values</c>, <c>thinking.default</c>, and legacy <c>capabilities: ["thinking"]</c>.
    /// </summary>
    public static ModelThinkingCapability ParseThinkingCapability(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return ModelThinkingCapability.None;
        }

        if (TryGetThinkingElement(root, out var thinking))
        {
            if (thinking.TryGetProperty(ValuesProperty, out var values) && values.ValueKind == JsonValueKind.Array)
            {
                var stringLevels = new List<string>();
                var hasBooleanTrue = false;
                var hasBooleanFalse = false;

                foreach (var val in values.EnumerateArray())
                {
                    if (val.ValueKind == JsonValueKind.String)
                    {
                        var s = val.GetString()?.Trim().ToLowerInvariant();
                        if (string.IsNullOrEmpty(s))
                        {
                            continue;
                        }

                        if (s == "false")
                        {
                            hasBooleanFalse = true;
                            continue;
                        }

                        if (s == "true")
                        {
                            hasBooleanTrue = true;
                            continue;
                        }

                        if (!stringLevels.Contains(s))
                        {
                            stringLevels.Add(s);
                        }
                    }
                    else if (val.ValueKind == JsonValueKind.True)
                    {
                        hasBooleanTrue = true;
                    }
                    else if (val.ValueKind == JsonValueKind.False)
                    {
                        hasBooleanFalse = true;
                    }
                }

                if (stringLevels.Count > 0)
                {
                    string? defaultLevel = null;
                    if (thinking.TryGetProperty(DefaultProperty, out var defaultProp) && defaultProp.ValueKind == JsonValueKind.String)
                    {
                        var def = defaultProp.GetString()?.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(def) && def != "false" && def != "true")
                        {
                            defaultLevel = def;
                        }
                    }

                    return new ModelThinkingCapability(
                        SupportsThinking: true,
                        StringLevels: stringLevels,
                        SupportsBooleanOnly: false,
                        DefaultLevel: defaultLevel,
                        AllowsBooleanFalse: hasBooleanFalse);
                }

                if (hasBooleanTrue)
                {
                    return new ModelThinkingCapability(
                        SupportsThinking: true,
                        StringLevels: Array.Empty<string>(),
                        SupportsBooleanOnly: true,
                        DefaultLevel: null,
                        AllowsBooleanFalse: hasBooleanFalse);
                }

                return ModelThinkingCapability.None;
            }
        }

        // Legacy capabilities: ["thinking"] fallback
        if (HasLegacyThinkingCapability(root))
        {
            return new ModelThinkingCapability(
                SupportsThinking: true,
                StringLevels: Array.Empty<string>(),
                SupportsBooleanOnly: true,
                DefaultLevel: null);
        }

        return ModelThinkingCapability.None;
    }

    /// <summary>True when the model declares reasoning/thinking support.</summary>
    public static bool SupportsThinking(JsonElement root) => ParseThinkingCapability(root).SupportsThinking;

    /// <summary>
    /// True when the model declares multimodal vision support via <c>capabilities: ["vision"]</c>
    /// or non-empty <c>projector_info</c> in <c>POST /api/show</c>.
    /// </summary>
    public static bool SupportsVision(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (HasCapability(root, VisionCapability))
        {
            return true;
        }

        if (root.TryGetProperty(ProjectorInfoProperty, out var projectorInfo) &&
            projectorInfo.ValueKind == JsonValueKind.Object &&
            projectorInfo.EnumerateObject().MoveNext())
        {
            return true;
        }

        return false;
    }

    private static bool TryGetThinkingElement(JsonElement root, out JsonElement thinkingElement)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty(ThinkingCapability, out thinkingElement) && thinkingElement.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            if (root.TryGetProperty(ModelInfoProperty, out var modelInfo) && modelInfo.ValueKind == JsonValueKind.Object &&
                modelInfo.TryGetProperty(ThinkingCapability, out thinkingElement) && thinkingElement.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            if (root.TryGetProperty(DetailsProperty, out var details) && details.ValueKind == JsonValueKind.Object &&
                details.TryGetProperty(ThinkingCapability, out thinkingElement) && thinkingElement.ValueKind == JsonValueKind.Object)
            {
                return true;
            }
        }

        thinkingElement = default;
        return false;
    }

    private static bool HasLegacyThinkingCapability(JsonElement root) =>
        HasCapability(root, ThinkingCapability);

    private static bool HasCapability(JsonElement root, string capabilityName)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (root.TryGetProperty(CapabilitiesProperty, out var capabilities) && capabilities.ValueKind == JsonValueKind.Array)
        {
            foreach (var capability in capabilities.EnumerateArray())
            {
                if (capability.ValueKind == JsonValueKind.String
                    && string.Equals(capability.GetString()?.Trim(), capabilityName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
