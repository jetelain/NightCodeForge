namespace NightCodeForge.Core.Domain;

/// <summary>
/// Shared constants for Git submodule flags, config keys, file names, and status prefixes.
/// </summary>
public static class GitSubmoduleConstants
{
    public const string GitModulesFileName = ".gitmodules";
    public const string GitDirectoryName = ".git";
    public const string ModulesDirectoryName = "modules";
    public const string HeadFileName = "HEAD";
    public const string ObjectsDirectoryName = "objects";
    public const string CoreWorktreeConfigKey = "core.worktree";
    public const string OriginRemoteName = "origin";
    public const string HostOriginRemoteName = "host-origin";

    public const string ConfigFlag = "-c";
    public const string NoFsMonitorConfigArg = "core.fsmonitor=false";
    public const string ProtocolFileAllowAlwaysConfigArg = "protocol.file.allow=always";
    public const string IgnoreSubmodulesDirtyArg = "--ignore-submodules=dirty";
    public const string ReferenceFlag = "--reference";
    public const string RecursiveFlag = "--recursive";
    public const string InitFlag = "--init";

    public const string SubmoduleCommand = "submodule";
    public const string SubmoduleStatusCommand = "status";
    public const string SubmoduleSyncCommand = "sync";
    public const string SubmoduleUpdateCommand = "update";

    public const char UninitializedPrefix = '-';
    public const char ModifiedPrefix = '+';
    public const char ConflictPrefix = 'U';
    public const char CleanPrefix = ' ';

    public const string FileUrlSchemePrefix = "file://";
    public const string SubmoduleUpdateRemediationCommand = "git submodule update --init --recursive";
}
