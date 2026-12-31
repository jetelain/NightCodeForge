using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Default implementation of <see cref="IWorkspaceLifecycleService"/> enforcing uniqueness constraints,
/// path canonicalization, watcher lifecycle restarts, and safe deletion guards.
/// Relying on <see cref="IWorkspaceRepository"/> ensures <c>machine-bindings.json</c> stays synchronized.
/// </summary>
public sealed class WorkspaceLifecycleService : IWorkspaceLifecycleService
{
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IWorkspaceDeletionGuard _deletionGuard;
    private readonly ITaskMarkdownSyncService _markdownSyncService;
    private readonly ILogger<WorkspaceLifecycleService> _logger;

    public WorkspaceLifecycleService(
        IWorkspaceRepository workspaceRepository,
        IWorkspaceDeletionGuard deletionGuard,
        ITaskMarkdownSyncService markdownSyncService,
        ILogger<WorkspaceLifecycleService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _deletionGuard = deletionGuard ?? throw new ArgumentNullException(nameof(deletionGuard));
        _markdownSyncService = markdownSyncService ?? throw new ArgumentNullException(nameof(markdownSyncService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<Workspace> UpdateWorkspaceAsync(
        int workspaceId,
        WorkspaceUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var allWorkspaces = await _workspaceRepository.GetAllAsync(cancellationToken);

        if (request.Name is not null)
        {
            var trimmedName = request.Name.Trim();
            if (trimmedName.Length < WorkspaceCreationModel.MinNameLength ||
                trimmedName.Length > WorkspaceCreationModel.MaxNameLength)
            {
                throw new ArgumentException(
                    $"Workspace name must be between {WorkspaceCreationModel.MinNameLength} and {WorkspaceCreationModel.MaxNameLength} characters.",
                    nameof(request));
            }

            if (allWorkspaces.Any(w => w.Id != workspace.Id &&
                                       string.Equals(w.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
            {
                throw WorkspaceConflictException.DuplicateName(trimmedName);
            }

            workspace.Name = trimmedName;
        }

        var pathChanged = false;
        if (request.RepositoryPath is not null)
        {
            var canonicalPath = WorkspacePathValidationHelper.CanonicalizeAndValidateHostPath(request.RepositoryPath);
            if (!Directory.Exists(canonicalPath))
            {
                throw new ArgumentException(
                    $"Repository directory '{canonicalPath}' does not exist.",
                    nameof(request));
            }

            if (allWorkspaces.Any(w => w.Id != workspace.Id &&
                                       WorkspacePathValidationHelper.ArePathsEqual(w.RepositoryPath, canonicalPath)))
            {
                throw WorkspaceConflictException.DuplicateRepositoryPath(canonicalPath);
            }

            pathChanged = !WorkspacePathValidationHelper.ArePathsEqual(workspace.RepositoryPath, canonicalPath);
            workspace.RepositoryPath = canonicalPath;
        }

        if (request.DefaultBaseBranch is not null)
        {
            var branch = request.DefaultBaseBranch.Trim();
            if (string.IsNullOrWhiteSpace(branch))
            {
                throw new ArgumentException("Default base branch cannot be empty.", nameof(request));
            }

            workspace.DefaultBaseBranch = branch;
        }

        if (request.ExecutionMode.HasValue)
        {
            if (!Enum.IsDefined(request.ExecutionMode.Value))
            {
                throw new ArgumentException($"Invalid execution mode '{request.ExecutionMode.Value}'.", nameof(request));
            }

            workspace.ExecutionMode = request.ExecutionMode.Value;
        }

        if (request.Emoji is not null)
        {
            workspace.Emoji = string.IsNullOrWhiteSpace(request.Emoji) ? null : request.Emoji.Trim();
        }

        if (request.ColorCode is not null)
        {
            workspace.ColorCode = string.IsNullOrWhiteSpace(request.ColorCode) ? null : request.ColorCode.Trim();
        }

        if (request.ContainerImage is not null)
        {
            workspace.ContainerImage = string.IsNullOrWhiteSpace(request.ContainerImage) ? null : request.ContainerImage.Trim();
        }

        if (request.WslDistribution is not null)
        {
            workspace.WslDistribution = string.IsNullOrWhiteSpace(request.WslDistribution) ? null : request.WslDistribution.Trim();
        }

        if (request.BuildTimeoutSeconds.HasValue)
        {
            ValidateTimeout(request.BuildTimeoutSeconds.Value, nameof(request.BuildTimeoutSeconds));
            workspace.BuildTimeoutSeconds = request.BuildTimeoutSeconds.Value;
        }

        if (request.TestTimeoutSeconds.HasValue)
        {
            ValidateTimeout(request.TestTimeoutSeconds.Value, nameof(request.TestTimeoutSeconds));
            workspace.TestTimeoutSeconds = request.TestTimeoutSeconds.Value;
        }

        await _workspaceRepository.UpdateAsync(workspace, cancellationToken);

        if (pathChanged)
        {
            _logger.LogInformation(
                "Workspace #{WorkspaceId} repository path changed to '{RepositoryPath}'. Restarting markdown sync watcher.",
                workspace.Id,
                workspace.RepositoryPath);
            _markdownSyncService.StopWatching(workspace.Id);
            _markdownSyncService.StartWatching(workspace.Id, workspace.RepositoryPath);
        }

        _logger.LogInformation("Updated workspace #{WorkspaceId} ('{Name}').", workspace.Id, workspace.Name);
        return workspace;
    }

    public async Task RemoveWorkspaceAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var block = await _deletionGuard.CheckDeletionBlockedAsync(workspace, cancellationToken);
        if (block is not null)
        {
            _logger.LogWarning(
                "Refusing removal of workspace #{WorkspaceId} ('{Name}'): {Reason}",
                workspace.Id,
                workspace.Name,
                block.Reason);
            throw WorkspaceConflictException.InUse(workspace.Id, block.Reason);
        }

        _markdownSyncService.StopWatching(workspace.Id);

        // Deletes only the DB record and machine-bindings.json entry; never deletes the host repository directory.
        await _workspaceRepository.DeleteAsync(workspace.Id, cancellationToken);

        _logger.LogInformation(
            "Removed workspace #{WorkspaceId} ('{Name}') from NightCodeForge database without modifying host directory '{RepositoryPath}'.",
            workspace.Id,
            workspace.Name,
            workspace.RepositoryPath);
    }

    private static void ValidateTimeout(int seconds, string parameterName)
    {
        if (seconds < WorkspaceCreationModel.MinTimeoutSeconds ||
            seconds > WorkspaceCreationModel.MaxTimeoutSeconds)
        {
            throw new ArgumentException(
                $"{parameterName} must be between {WorkspaceCreationModel.MinTimeoutSeconds} and {WorkspaceCreationModel.MaxTimeoutSeconds} seconds.",
                parameterName);
        }
    }
}
