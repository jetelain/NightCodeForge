namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Canonical constants for Handoff Mode file names, archive layout, Git refs, and schema versions.
/// </summary>
public static class HandoffConstants
{
    public const int CurrentFormatVersion = 1;
    public const int MachineBindingsSchemaVersion = 1;

    public const string ConfigDirectoryName = "config";
    public const string MachineBindingsFileName = "machine-bindings.json";
    public const string HandoffStateFileName = "handoff-state.json";
    public const string ConfigJsonFileName = "config.json";
    public const string DefaultKeyFileName = "default-key.dat";
    public const string UserKeysFileName = "user-keys.dat";
    public const string LegacyApiKeysFileName = "api-keys.json";

    public const string BundleFileExtension = ".ncf-handoff";
    public const string ManifestEntryName = "manifest.json";
    public const string DatabaseDirectoryEntry = "db";
    public const string DatabaseEntryPath = "db/nightcodeforge.db";
    public const string WorkspacesDirectoryEntry = "workspaces";

    public const string HostBundleFileName = "host.bundle";
    public const string CloneBundleFileName = "clone.bundle";
    public const string RemotesFileName = "remotes.json";
    public const string DirtyDirectoryName = "dirty";
    public const string StagedPatchFileName = "staged.patch";
    public const string UnstagedPatchFileName = "unstaged.patch";
    public const string UntrackedDirectoryName = "untracked";
    public const string DocsDirectoryName = "docs";
    public const string TasksDirectoryName = "tasks";
    public const string TranscriptsDirectoryName = "transcripts";
    public const string DotNightCodeForgeEntryName = "dot-nightcodeforge";
    public const string DotNightCodeForgeDiskName = ".nightcodeforge";
    public const string AttachmentsDirectoryName = "attachments";
    public const string MemoryDirectoryName = "memory";

    public const string PreHandoffRefPrefix = "refs/ncf-pre-handoff";
    public const string PreHandoffBackupTimestampFormat = "yyyyMMddHHmmssfff";
    public const string PreHandoffBackupSuffixFormat = ".pre-handoff-{0}.bak";
    public const string OperationsIsPausedSettingKey = "Operations.IsPaused";

    public const string HostOriginRemoteName = "host-origin";
    public const string OriginRemoteName = "origin";

    public const int ExitCodeRestartRequested = NightCodeForge.Core.Lifecycle.HostExitCodes.ExitCodeRestartRequested;
    public const string SupervisedByLauncherEnvironmentVariable = "NCF_SUPERVISED_BY_LAUNCHER";
    public const string SupervisedByLauncherValue = "1";

    public const string StagingDirectoryName = ".handoff-staging";
    public const string PendingApplyMarkerFileName = "handoff-pending-apply.json";
    public const string PostImportBannerFileName = "handoff-post-import.json";
    public const string TaildropIncomingDirectoryName = "taildrop-incoming";
    public const string UploadsDirectoryName = "uploads";
    public const string ExportsDirectoryName = "exports";

    public const int GitBundleOperationTimeoutSeconds = 600;
    public const string WslTempDirectory = "/tmp";
    public const string WslStagingFilePrefix = "ncf-handoff-";
    public const int FileCopyBufferSizeBytes = 131_072;
}
