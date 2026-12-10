using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Machine-local inference routing override applied at dispatch/preload time without mutating
/// persisted <see cref="AgentProfile.RoutingTarget"/> values in SQLite.
/// </summary>
public enum MachineRoutingTargetOverride
{
    /// <summary>Preserve each profile's persisted routing target.</summary>
    None = 0,

    /// <summary>Remap <see cref="OllamaRoutingTarget.Local"/> profiles to <see cref="OllamaRoutingTarget.Remote"/>.</summary>
    RemapLocalToRemote = 1,

    /// <summary>Force all Ollama/OllamaRouter requests to <see cref="OllamaRoutingTarget.Remote"/>.</summary>
    ForceRemote = 2,

    /// <summary>Force all Ollama/OllamaRouter requests to <see cref="OllamaRoutingTarget.Auto"/>.</summary>
    ForceAuto = 3
}

/// <summary>
/// Pure helper resolving effective <see cref="OllamaRoutingTarget"/> values under a machine-local override policy.
/// </summary>
public static class MachineRoutingOverrideResolver
{
    public static OllamaRoutingTarget Apply(OllamaRoutingTarget profileTarget, MachineRoutingTargetOverride overridePolicy) =>
        overridePolicy switch
        {
            MachineRoutingTargetOverride.None => profileTarget,
            MachineRoutingTargetOverride.RemapLocalToRemote =>
                profileTarget == OllamaRoutingTarget.Local ? OllamaRoutingTarget.Remote : profileTarget,
            MachineRoutingTargetOverride.ForceRemote => OllamaRoutingTarget.Remote,
            MachineRoutingTargetOverride.ForceAuto => OllamaRoutingTarget.Auto,
            _ => throw new ArgumentOutOfRangeException(nameof(overridePolicy), overridePolicy, $"Unsupported routing override '{overridePolicy}'.")
        };

    /// <summary>
    /// Applies <paramref name="overridePolicy"/> to a preload target string (where <c>null</c> or empty represents <see cref="OllamaRoutingTarget.Auto"/>).
    /// Non-enum explicit target identifiers (e.g., node names) are preserved unless forced globally.
    /// </summary>
    public static string? TryApplyToTargetString(string? target, MachineRoutingTargetOverride overridePolicy)
    {
        if (!Enum.IsDefined(overridePolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(overridePolicy), overridePolicy, $"Unsupported routing override '{overridePolicy}'.");
        }

        if (overridePolicy == MachineRoutingTargetOverride.None)
        {
            return string.IsNullOrWhiteSpace(target) ? null : target.Trim();
        }

        if (overridePolicy == MachineRoutingTargetOverride.ForceRemote)
        {
            return OllamaRoutingTarget.Remote.ToString();
        }

        if (overridePolicy == MachineRoutingTargetOverride.ForceAuto)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var trimmed = target.Trim();
        if (Enum.TryParse<OllamaRoutingTarget>(trimmed, ignoreCase: true, out var parsed))
        {
            var resolved = Apply(parsed, overridePolicy);
            return resolved == OllamaRoutingTarget.Auto ? null : resolved.ToString();
        }

        return trimmed;
    }
}
