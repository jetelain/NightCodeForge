namespace NightCodeForge.Infrastructure.Git;

/// <summary>
/// Configuration options for <see cref="GitMirrorSyncService"/> timeouts.
/// Bound from the <c>GitMirror</c> configuration section.
/// </summary>
public sealed class GitMirrorOptions
{
    public const string SectionName = "GitMirror";
    public const int DefaultCloneTimeoutSeconds = 600;
    public const int DefaultFetchTimeoutSeconds = 600;
    public const int DefaultPushTimeoutSeconds = 120;

    /// <summary>
    /// Timeout in seconds for <c>git clone</c> when initializing an Ext4 mirror (especially over WSL2 9p).
    /// </summary>
    public int CloneTimeoutSeconds { get; set; } = DefaultCloneTimeoutSeconds;

    /// <summary>
    /// Timeout in seconds for <c>git fetch</c> when synchronizing base branch commits from host-origin.
    /// </summary>
    public int FetchTimeoutSeconds { get; set; } = DefaultFetchTimeoutSeconds;

    /// <summary>
    /// Timeout in seconds for <c>git push</c> back to host-origin.
    /// </summary>
    public int PushTimeoutSeconds { get; set; } = DefaultPushTimeoutSeconds;
}
