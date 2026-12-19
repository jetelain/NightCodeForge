using Pmad.AI.Reasoning;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Presentation formatting helpers for <see cref="ModelThinkingCapability"/> metadata.
/// Keeps UI badge formatting out of domain types and Razor <c>@code</c> blocks.
/// </summary>
public static class ModelThinkingCapabilityPresentationHelper
{
    /// <summary>
    /// Formats a human-readable capability badge (e.g. <c>🧠 Reasoning: low, medium, xhigh</c>
    /// or <c>🧠 Reasoning: boolean (on/off)</c>), or an empty string when thinking is unsupported.
    /// </summary>
    public static string FormatBadge(ModelThinkingCapability? capability)
    {
        if (capability is not { SupportsThinking: true })
        {
            return string.Empty;
        }

        return capability.StringLevels is { Count: > 0 }
            ? $"🧠 Reasoning: {string.Join(", ", capability.StringLevels)}"
            : "🧠 Reasoning: boolean (on/off)";
    }
}
