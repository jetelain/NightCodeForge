using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Read-only <see cref="IAttachmentIntakeService"/> for showcase mode.
/// Permits listing and loading persisted attachments while blocking upload/attach/delete mutations.
/// </summary>
public sealed class ShowcaseAttachmentIntakeService : IAttachmentIntakeService
{
    private readonly ITaskAttachmentRepository _attachmentRepository;
    private readonly ILogger<ShowcaseAttachmentIntakeService> _logger;

    public ShowcaseAttachmentIntakeService(
        ITaskAttachmentRepository attachmentRepository,
        ILogger<ShowcaseAttachmentIntakeService> logger)
    {
        _attachmentRepository = attachmentRepository ?? throw new ArgumentNullException(nameof(attachmentRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<TaskAttachment> IngestFileDropAsync(
        int workspaceId,
        string fileName,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked attachment file upload '{FileName}' for Workspace #{WorkspaceId} in showcase mode.", fileName, workspaceId);
        throw new ShowcaseReadOnlyOperationException("Uploading attachments is disabled in showcase mode.");
    }

    public Task<TaskAttachment> IngestHostPathAsync(
        int workspaceId,
        string hostPath,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked host-path attachment ingestion '{HostPath}' for Workspace #{WorkspaceId} in showcase mode.", hostPath, workspaceId);
        throw new ShowcaseReadOnlyOperationException("Attaching host files is disabled in showcase mode.");
    }

    public Task DeleteAttachmentAsync(
        int attachmentId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Blocked deletion of attachment #{AttachmentId} in showcase mode.", attachmentId);
        throw new ShowcaseReadOnlyOperationException("Deleting attachments is disabled in showcase mode.");
    }

    public Task<IReadOnlyList<TaskAttachment>> ListWorkspaceAttachmentsAsync(
        int workspaceId,
        CancellationToken cancellationToken = default) =>
        _attachmentRepository.GetByWorkspaceIdAsync(workspaceId, cancellationToken);

    public Task<TaskAttachment?> GetAttachmentAsync(
        int attachmentId,
        CancellationToken cancellationToken = default) =>
        _attachmentRepository.GetByIdAsync(attachmentId, cancellationToken);

    public Task SyncManifestAsync(
        int workspaceId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Suppressed attachment manifest sync for Workspace #{WorkspaceId} in showcase mode.", workspaceId);
        return Task.CompletedTask;
    }
}
