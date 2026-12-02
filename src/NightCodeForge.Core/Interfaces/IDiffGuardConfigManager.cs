using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Generates and cleans up runtime <c>.diffguard.json</c> configuration files in a host-accessible
/// temporary scratch directory outside the Git worktree.
/// </summary>
public interface IDiffGuardConfigManager
{
    /// <summary>
    /// Serializes <paramref name="options"/> into the <c>diffguard</c> JSON configuration schema.
    /// </summary>
    string SerializeConfig(SecurityGuardrailOptions options);

    /// <summary>
    /// Writes a temporary <c>.diffguard.json</c> scratch file outside the repository worktree and returns its host path.
    /// </summary>
    Task<string> WriteScratchConfigAsync(
        SecurityGuardrailOptions options,
        int taskId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Best-effort deletion of a temporary scratch configuration file created by <see cref="WriteScratchConfigAsync"/>.
    /// </summary>
    void DeleteScratchConfig(string? scratchConfigPath);
}
