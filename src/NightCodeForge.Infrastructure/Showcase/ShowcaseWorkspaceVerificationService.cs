using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Safe offline stub for <see cref="IWorkspaceVerificationService"/> in Frozen Showcase Mode.
/// Never invokes Docker, WSL, or Git.
/// </summary>
public sealed class ShowcaseWorkspaceVerificationService : IWorkspaceVerificationService
{
    private readonly ILogger<ShowcaseWorkspaceVerificationService> _logger;

    public ShowcaseWorkspaceVerificationService(ILogger<ShowcaseWorkspaceVerificationService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<WorkspaceVerificationResult> VerifyWorkspaceAsync(
        int workspaceId,
        WorkspaceVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked sandbox verification for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
        throw new ShowcaseReadOnlyOperationException("Workspace sandbox verification is disabled in showcase mode.");
    }
}
