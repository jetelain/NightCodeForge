using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Root <c>manifest.json</c> contract stored inside every <c>.ncf-handoff</c> archive.
/// </summary>
public sealed record HandoffManifest
{
    [JsonPropertyName("formatVersion")]
    public int FormatVersion { get; init; } = HandoffConstants.CurrentFormatVersion;

    [JsonPropertyName("bundleId")]
    public Guid BundleId { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public DateTimeOffset CreatedAtUtc { get; init; }

    [JsonPropertyName("sourceMachineName")]
    public string SourceMachineName { get; init; } = string.Empty;

    [JsonPropertyName("sourceOsDescription")]
    public string SourceOsDescription { get; init; } = string.Empty;

    [JsonPropertyName("applicationVersion")]
    public string ApplicationVersion { get; init; } = string.Empty;

    [JsonPropertyName("latestEfMigrationId")]
    public string LatestEfMigrationId { get; init; } = string.Empty;

    [JsonPropertyName("isBackupOnly")]
    public bool IsBackupOnly { get; init; }

    [JsonPropertyName("sourcePaused")]
    public bool SourcePaused { get; init; }

    [JsonPropertyName("hasLocalRoutingProfiles")]
    public bool HasLocalRoutingProfiles { get; init; }

    [JsonPropertyName("workspaces")]
    public IReadOnlyList<HandoffWorkspaceManifest> Workspaces { get; init; } = [];

    [JsonPropertyName("entries")]
    public IReadOnlyList<HandoffManifestEntry> Entries { get; init; } = [];
}

public sealed record HandoffWorkspaceManifest
{
    [JsonPropertyName("uid")]
    public Guid Uid { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("sourceRepoFolderName")]
    public string SourceRepoFolderName { get; init; } = string.Empty;

    [JsonPropertyName("defaultBaseBranch")]
    public string DefaultBaseBranch { get; init; } = string.Empty;

    [JsonPropertyName("executionMode")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ExecutionMode ExecutionMode { get; init; } = ExecutionMode.ContainerSandbox;

    [JsonPropertyName("hasHostGitBundle")]
    public bool HasHostGitBundle { get; init; }

    [JsonPropertyName("hostRootCommits")]
    public IReadOnlyList<string> HostRootCommits { get; init; } = [];

    [JsonPropertyName("hostHeadRef")]
    public string? HostHeadRef { get; init; }

    [JsonPropertyName("hostHeadCommit")]
    public string? HostHeadCommit { get; init; }

    [JsonPropertyName("hostBranches")]
    public IReadOnlyList<HandoffGitRef> HostBranches { get; init; } = [];

    [JsonPropertyName("dirtyTreeIncluded")]
    public bool DirtyTreeIncluded { get; init; }

    [JsonPropertyName("hasDirtyPatch")]
    public bool HasDirtyPatch { get; init; }

    [JsonPropertyName("untrackedFileCount")]
    public int UntrackedFileCount { get; init; }

    [JsonPropertyName("docsArtifactCount")]
    public int DocsArtifactCount { get; init; }

    [JsonPropertyName("hasCloneGitBundle")]
    public bool HasCloneGitBundle { get; init; }

    [JsonPropertyName("cloneRefs")]
    public IReadOnlyList<HandoffGitRef> CloneRefs { get; init; } = [];

    [JsonPropertyName("attachmentDigests")]
    public IReadOnlyList<HandoffAttachmentDigest> AttachmentDigests { get; init; } = [];

    [JsonPropertyName("memoryFileCount")]
    public int MemoryFileCount { get; init; }
}

public sealed record HandoffGitRef(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("sha")] string Sha);

public sealed record HandoffAttachmentDigest(
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes);

public sealed record HandoffManifestEntry(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record HandoffRemoteDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url);
