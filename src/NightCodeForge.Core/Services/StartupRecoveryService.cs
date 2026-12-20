using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Implements startup crash recovery: delegates Git lock/mirror/worktree recovery to <see cref="IWorkspaceGitRecoveryService"/>,
/// reaps orphaned task containers, and delegates active-task recovery and re-enqueueing to <see cref="IActiveTaskRecoveryService"/>.
/// </summary>
public class StartupRecoveryService : IStartupRecoveryService
{
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly IWorkspaceGitRecoveryService _gitRecoveryService;
    private readonly IActiveTaskRecoveryService _activeTaskRecoveryService;
    private readonly IExecutionEnvironmentProvider _environmentProvider;
    private readonly ILogger<StartupRecoveryService> _logger;

    public StartupRecoveryService(
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        IWorkspaceGitRecoveryService gitRecoveryService,
        IActiveTaskRecoveryService activeTaskRecoveryService,
        IExecutionEnvironmentProvider environmentProvider,
        ILogger<StartupRecoveryService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _gitRecoveryService = gitRecoveryService ?? throw new ArgumentNullException(nameof(gitRecoveryService));
        _activeTaskRecoveryService = activeTaskRecoveryService ?? throw new ArgumentNullException(nameof(activeTaskRecoveryService));
        _environmentProvider = environmentProvider ?? throw new ArgumentNullException(nameof(environmentProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task ReconcileWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Beginning startup recovery and workspace reconciliation...");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            _gitRecoveryService.VerifyWslAvailability();
        }

        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken);

        foreach (var workspace in workspaces)
        {
            await _gitRecoveryService.RecoverWorkspaceAsync(workspace, cancellationToken);
        }

        // Reap sandbox containers of closed / rejected / deleted tasks
        foreach (var workspace in workspaces.Where(w => w.Id > 0))
        {
            try
            {
                await TaskContainerReaper.ReapAsync(_environmentProvider, _taskRepository, workspace, _logger, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to reap orphaned task containers for workspace #{WorkspaceId}", workspace.Id);
            }
        }

        var reconciledCount = await _activeTaskRecoveryService.RecoverAllActiveTasksAsync(
            ActiveTaskRecoveryService.StartupRecoverySource,
            cancellationToken);

        _logger.LogInformation("Startup workspace reconciliation completed. Reconciled {Count} active tasks.", reconciledCount);
    }
}
