using System.Runtime.InteropServices;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Result of resolving a workspace ID strictly via HTTP (<c>GET /api/v1/workspaces</c>) and
/// <see cref="WorkspaceContextDetector.FindGitRepositoryRoot"/> without touching SQLite.
/// </summary>
public sealed record WorkspaceResolutionResult(
    bool Success,
    int? WorkspaceId,
    string? WorkspaceName,
    int ExitCode,
    string? ErrorCode,
    string? ErrorMessage);

public static class ControlPlaneWorkspaceResolver
{
    /// <summary>
    /// Resolves a workspace strictly over HTTP:
    /// explicit <paramref name="workspaceSelector"/> (ID or name) → current Git repo root matched against API → usage error (exit 2).
    /// Fails fast with <c>AMBIGUOUS_WORKSPACE_NAME</c> (exit 2) when multiple workspaces share a name.
    /// </summary>
    public static async Task<WorkspaceResolutionResult> ResolveAsync(
        ControlPlaneApiClient apiClient,
        string? workspaceSelector,
        string? currentDirectory,
        CancellationToken cancellationToken,
        bool allowMissing = false)
    {
        ArgumentNullException.ThrowIfNull(apiClient);

        // Numeric ID can be returned directly without extra network round-trip if explicitly provided.
        if (!string.IsNullOrWhiteSpace(workspaceSelector))
        {
            var trimmed = workspaceSelector.Trim();
            if (int.TryParse(trimmed, out var explicitId))
            {
                if (explicitId <= 0)
                {
                    return Fail(
                        ControlPlaneExitCodes.UsageError,
                        ControlPlaneErrorCodes.BadRequest,
                        $"Invalid workspace ID '{workspaceSelector}'. Expected a positive integer or workspace name.");
                }

                return new WorkspaceResolutionResult(true, explicitId, null, ControlPlaneExitCodes.Success, null, null);
            }
        }

        var workspacesResult = await apiClient.GetWorkspacesAsync(cancellationToken).ConfigureAwait(false);
        if (!workspacesResult.IsSuccess || workspacesResult.Value is null)
        {
            return Fail(
                ControlPlaneExitCodes.RuntimeError,
                workspacesResult.ErrorCode,
                workspacesResult.ErrorMessage ?? "Failed to list workspaces from server.");
        }

        var workspaces = workspacesResult.Value.Workspaces;

        if (!string.IsNullOrWhiteSpace(workspaceSelector))
        {
            var targetName = workspaceSelector.Trim();
            var matches = workspaces
                .Where(w => string.Equals(w.Name, targetName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(w => w.Id)
                .ToList();

            if (matches.Count == 0)
            {
                return Fail(
                    ControlPlaneExitCodes.RuntimeError,
                    ControlPlaneErrorCodes.WorkspaceNotFound,
                    $"Workspace '{targetName}' was not found.");
            }

            if (matches.Count > 1)
            {
                var listing = string.Join(", ", matches.Select(m => $"#{m.Id} ({m.RepositoryPath})"));
                return Fail(
                    ControlPlaneExitCodes.UsageError,
                    ControlPlaneErrorCodes.AmbiguousWorkspaceName,
                    $"Ambiguous workspace name '{targetName}' matched {matches.Count} workspaces: {listing}. Pass the numeric workspace ID instead.");
            }

            return new WorkspaceResolutionResult(true, matches[0].Id, matches[0].Name, ControlPlaneExitCodes.Success, null, null);
        }

        // Fallback: match current Git repository root against normalized API workspace paths (ZERO DB access).
        var cwd = currentDirectory ?? Directory.GetCurrentDirectory();
        var repoRoot = WorkspaceContextDetector.FindGitRepositoryRoot(cwd);
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var normalizedRepoRoot = NormalizePath(repoRoot);
            if (!string.IsNullOrWhiteSpace(normalizedRepoRoot))
            {
                var matches = workspaces
                    .Where(w =>
                    {
                        var normalizedCandidate = NormalizePath(w.RepositoryPath);
                        return !string.IsNullOrWhiteSpace(normalizedCandidate) &&
                               string.Equals(normalizedRepoRoot, normalizedCandidate, comparison);
                    })
                    .OrderBy(w => w.Id)
                    .ToList();

                if (matches.Count == 1)
                {
                    return new WorkspaceResolutionResult(true, matches[0].Id, matches[0].Name, ControlPlaneExitCodes.Success, null, null);
                }

                if (matches.Count > 1)
                {
                    var listing = string.Join(", ", matches.Select(m => $"#{m.Id} '{m.Name}' ({m.RepositoryPath})"));
                    return Fail(
                        ControlPlaneExitCodes.UsageError,
                        ControlPlaneErrorCodes.AmbiguousWorkspaceName,
                        $"Multiple workspaces matched repository root '{normalizedRepoRoot}': {listing}. Pass '--workspace <id>'.");
                }
            }
        }

        if (allowMissing)
        {
            return new WorkspaceResolutionResult(true, null, null, ControlPlaneExitCodes.Success, null, null);
        }

        return Fail(
            ControlPlaneExitCodes.UsageError,
            ControlPlaneErrorCodes.BadRequest,
            "Could not determine target workspace from current directory. Pass '--workspace <id|name>' or '--all'.");
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var trimmed = path.Trim();
            if (!Path.IsPathRooted(trimmed))
            {
                return null;
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Justification: Malformed repository paths returned by the server cannot match the local git root.
            _ = ex;
            return null;
        }
    }

    private static WorkspaceResolutionResult Fail(int exitCode, string? code, string message) =>
        new(false, null, null, exitCode, code, message);
}
