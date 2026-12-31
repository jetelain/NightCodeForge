using System.Text;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Application service backing disambiguated Tier 1 (<c>shared</c>) and Tier 2 (<c>local</c>)
/// workspace memory endpoints under <c>/api/v1/workspaces/{id}/memory</c>.
/// </summary>
public interface IControlPlaneMemoryService
{
    Task<ControlPlaneMemoryListResponse> ListAsync(int workspaceId, CancellationToken cancellationToken);
    Task<ControlPlaneMemoryFileResponse> ReadSharedAsync(int workspaceId, string relativePath, CancellationToken cancellationToken);
    Task<ControlPlaneMemoryFileResponse> ReadLocalAsync(int workspaceId, string fileName, CancellationToken cancellationToken);
    Task<ControlPlaneSetMemoryResponse> SetLocalAsync(int workspaceId, string fileName, ControlPlaneSetMemoryRequest request, CancellationToken cancellationToken);
    Task<ControlPlaneDeleteMemoryResponse> DeleteLocalAsync(int workspaceId, string fileName, CancellationToken cancellationToken);
}

public sealed class ControlPlaneMemoryService : IControlPlaneMemoryService
{
    private readonly IWorkspaceMemoryService _memoryService;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ISecretRedactor _secretRedactor;

    public ControlPlaneMemoryService(
        IWorkspaceMemoryService memoryService,
        IWorkspaceRepository workspaceRepository,
        ISecretRedactor secretRedactor)
    {
        _memoryService = memoryService ?? throw new ArgumentNullException(nameof(memoryService));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
    }

    public async Task<ControlPlaneMemoryListResponse> ListAsync(int workspaceId, CancellationToken cancellationToken)
    {
        _ = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        var shared = await _memoryService.ListAsync(workspaceId, AgentMemoryScope.SharedRepository, cancellationToken);
        var local = await _memoryService.ListAsync(workspaceId, AgentMemoryScope.LocalWorkspace, cancellationToken);

        var pinnedEntry = local.FirstOrDefault(e => MemoryContentHelper.IsPinnedMemoryFile(e.RelativePath));
        ControlPlaneMemoryBudgetDto? pinnedBudget = null;
        if (pinnedEntry is not null)
        {
            var budget = MemoryContentHelper.ComputeBudgetFromEntry(pinnedEntry);
            pinnedBudget = new ControlPlaneMemoryBudgetDto(
                Lines: budget.Lines,
                Bytes: budget.Bytes,
                MaxLines: budget.MaxLines,
                MaxBytes: budget.MaxBytes,
                LinesPercent: Math.Round(budget.LinesPercent, 1),
                BytesPercent: Math.Round(budget.BytesPercent, 1),
                IsNearBudget: budget.IsNearBudget,
                IsOverBudget: budget.IsOverBudget);
        }

        return new ControlPlaneMemoryListResponse(
            WorkspaceId: workspaceId,
            Shared: shared.Select(ToEntryDto).ToList(),
            Local: local.Select(ToEntryDto).ToList(),
            PinnedBudget: pinnedBudget);
    }

    public async Task<ControlPlaneMemoryFileResponse> ReadSharedAsync(int workspaceId, string relativePath, CancellationToken cancellationToken)
    {
        var result = await _memoryService.ReadAsync(workspaceId, AgentMemoryScope.SharedRepository, relativePath, cancellationToken);
        return new ControlPlaneMemoryFileResponse(
            WorkspaceId: workspaceId,
            Entry: ToEntryDto(result.Entry),
            Content: _secretRedactor.Redact(result.Content) ?? string.Empty);
    }

    public async Task<ControlPlaneMemoryFileResponse> ReadLocalAsync(int workspaceId, string fileName, CancellationToken cancellationToken)
    {
        var result = await _memoryService.ReadAsync(workspaceId, AgentMemoryScope.LocalWorkspace, fileName, cancellationToken);
        return new ControlPlaneMemoryFileResponse(
            WorkspaceId: workspaceId,
            Entry: ToEntryDto(result.Entry),
            Content: _secretRedactor.Redact(result.Content) ?? string.Empty);
    }

    public async Task<ControlPlaneSetMemoryResponse> SetLocalAsync(
        int workspaceId,
        string fileName,
        ControlPlaneSetMemoryRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Content is null)
        {
            throw new MemoryValidationException("Memory 'content' field is required.");
        }

        var kind = await _memoryService.SaveLocalAsync(workspaceId, fileName, request.Content, cancellationToken);
        return new ControlPlaneSetMemoryResponse(
            WorkspaceId: workspaceId,
            FileName: fileName,
            ChangeKind: kind.ToString(),
            SizeBytes: Encoding.UTF8.GetByteCount(request.Content));
    }

    public async Task<ControlPlaneDeleteMemoryResponse> DeleteLocalAsync(
        int workspaceId,
        string fileName,
        CancellationToken cancellationToken)
    {
        await _memoryService.DeleteLocalAsync(workspaceId, fileName, cancellationToken);
        return new ControlPlaneDeleteMemoryResponse(
            WorkspaceId: workspaceId,
            FileName: fileName,
            Deleted: true);
    }

    private ControlPlaneMemoryEntryDto ToEntryDto(MemoryFileEntry entry) => new(
        Scope: entry.Scope == AgentMemoryScope.SharedRepository ? "shared" : "local",
        RelativePath: entry.RelativePath,
        SizeBytes: entry.SizeBytes,
        LineCount: entry.LineCount,
        ModifiedAtUtc: entry.ModifiedAtUtc,
        Summary: _secretRedactor.Redact(entry.Summary) ?? string.Empty,
        IsPinned: MemoryContentHelper.IsPinnedMemoryFile(entry.RelativePath));
}
