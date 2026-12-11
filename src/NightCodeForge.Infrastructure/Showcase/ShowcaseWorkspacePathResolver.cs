using System.Globalization;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Host-only <see cref="IWorkspacePathResolver"/> for showcase mode.
/// Resolves bundled attachments directly under <c>&lt;showcaseDir&gt;/attachments/wks/{workspaceId}</c>
/// without invoking WSL2 or <c>wsl.exe</c>.
/// </summary>
public sealed class ShowcaseWorkspacePathResolver : IWorkspacePathResolver
{
    private readonly string _showcaseRoot;

    public ShowcaseWorkspacePathResolver(IShowcaseOverlayProvider overlayProvider)
    {
        ArgumentNullException.ThrowIfNull(overlayProvider);
        _showcaseRoot = !string.IsNullOrWhiteSpace(overlayProvider.ShowcaseDirectory)
            ? Path.GetFullPath(overlayProvider.ShowcaseDirectory)
            : Path.Combine(Path.GetTempPath(), ShowcaseOptions.DefaultTempFolderName);
    }

    public string GetAgentWorkspaceRootPath(int workspaceId) =>
        Path.Combine(_showcaseRoot, ShowcaseOptions.DefaultAttachmentsDirectoryName, ShowcaseOptions.WorkspaceAttachmentsSegment, workspaceId.ToString(CultureInfo.InvariantCulture));

    public string GetAgentWorkingClonePath(int workspaceId) =>
        Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "clone");

    public string GetAgentWorktreePath(int workspaceId, int taskId) =>
        Path.Combine(GetAgentWorkspaceRootPath(workspaceId), $"task-{taskId}");

    public string GetAttachmentsPath(int workspaceId) =>
        Path.Combine(
            _showcaseRoot,
            ShowcaseOptions.DefaultAttachmentsDirectoryName,
            ShowcaseOptions.WorkspaceAttachmentsSegment,
            workspaceId.ToString(CultureInfo.InvariantCulture));

    public string GetWorkspaceMemoryPath(int workspaceId) =>
        Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "memory");

    public string GetHostRemoteUrl(string repositoryPath) =>
        repositoryPath ?? string.Empty;

    public string ResolveCruciblePath(int workspaceId, string relativeOrContainerPath) =>
        ResolveCruciblePath(workspaceId, relativeOrContainerPath, null);

    public string ResolveCruciblePath(int workspaceId, string relativeOrContainerPath, int? taskId)
    {
        var raw = (relativeOrContainerPath ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return GetAgentWorkspaceRootPath(workspaceId);
        }

        if (Path.IsPathRooted(raw))
        {
            return raw;
        }

        var cleanRel = raw.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        return Path.Combine(GetAgentWorkspaceRootPath(workspaceId), cleanRel);
    }

    public string ResolveCruciblePath(string workspaceRoot, string relativeOrContainerPath, int? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return ResolveCruciblePath(0, relativeOrContainerPath, taskId);
        }

        var cleanRel = (relativeOrContainerPath ?? string.Empty).Trim().Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        return string.IsNullOrEmpty(cleanRel) ? workspaceRoot : Path.Combine(workspaceRoot, cleanRel);
    }

    public string GetWslDistributionName() => string.Empty;

    public string GetWslUserName() => string.Empty;

    public string GetWslUserName(string? wslDistribution) => string.Empty;

    public string ToHostPath(string path) => path;
}
