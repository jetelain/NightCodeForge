using System.Text.Json;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Query filter criteria for <c>GET /api/v1/tasks</c>.
/// </summary>
public sealed record ControlPlaneTaskQuery(
    int? WorkspaceId,
    IReadOnlyList<TaskOverallStatus> Statuses,
    string? StageId,
    bool? WaitingForHuman,
    string? Search,
    TaskKind? Kind,
    int Limit);

/// <summary>
/// Read-only application service backing the <c>/api/v1/*</c> local control-plane endpoints.
/// Every returned text payload passes through <see cref="ISecretRedactor"/> before serialization.
/// </summary>
public interface IControlPlaneQueryService
{
    Task<ControlPlaneStatusResponse> GetStatusAsync(string listeningUrl, CancellationToken cancellationToken);
    Task<ControlPlaneWorkspacesResponse> GetWorkspacesAsync(CancellationToken cancellationToken);
    Task<ControlPlaneWorkspaceDetailDto?> GetWorkspaceByIdAsync(int workspaceId, CancellationToken cancellationToken);
    Task<ControlPlaneTasksResponse> GetTasksAsync(ControlPlaneTaskQuery query, CancellationToken cancellationToken);
    Task<ControlPlaneTaskDetailDto?> GetTaskByIdAsync(int taskId, CancellationToken cancellationToken);
    Task<ControlPlaneTaskLogsResponse?> GetTaskLogsAsync(int taskId, string? stageId, LogLevel? minLevel, int tail, bool includeStageOutput, CancellationToken cancellationToken);
    Task<ControlPlaneTaskDiffResponse?> GetTaskDiffAsync(int taskId, CancellationToken cancellationToken);
    Task<ControlPlaneTaskConversationsResponse?> GetTaskConversationsAsync(int taskId, string? stageId, int? tail, CancellationToken cancellationToken);
    Task<ControlPlaneDoctorResponse> RunDoctorAsync(int? workspaceId, int? taskId, CancellationToken cancellationToken);
}

public sealed class ControlPlaneQueryService : IControlPlaneQueryService
{
    public const int DefaultTaskLimit = 50;
    public const int MaxTaskLimit = 200;
    public const int DefaultLogTail = 100;
    public const int MaxLogTail = 1000;
    public const int MaxStageOutputChars = 8000;
    public const int MaxTurnTextChars = 4000;
    public const int MaxToolPayloadChars = 2000;
    public const int MaxCompactStatusTasks = 25;
    public const int MaxRecentErrors = 20;

    private static readonly TaskOverallStatus[] BacklogStatuses =
    [
        TaskOverallStatus.Suggested,
        TaskOverallStatus.Open,
        TaskOverallStatus.Reviewed,
        TaskOverallStatus.Implemented,
        TaskOverallStatus.Ready,
        TaskOverallStatus.Closed,
        TaskOverallStatus.Rejected,
        TaskOverallStatus.Cancelled,
        TaskOverallStatus.Failed
    ];

    private static readonly TaskOverallStatus[] InternalStatuses =
    [
        TaskOverallStatus.Draft,
        TaskOverallStatus.Triage
    ];

    private static readonly string[] KnownDeterministicStages =
    [
        "build",
        "test",
        "test-with-coverage",
        "format",
        "sast",
        "coverage",
        "ratchet",
        "verify"
    ];

    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly ITaskDiffReader _taskDiffReader;
    private readonly IEnvironmentDiagnosticShellService _diagnosticShellService;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly IOperationsControlService _operationsControlService;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptionsMonitor;
    private readonly ISecretRedactor _secretRedactor;
    private readonly IControlPlaneQueueProbe _queueProbe;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;

    public ControlPlaneQueryService(
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        ITaskDiffReader taskDiffReader,
        IEnvironmentDiagnosticShellService diagnosticShellService,
        IInstanceOwnershipStore ownershipStore,
        IOperationsControlService operationsControlService,
        IOptionsMonitor<SecurityOptions> securityOptionsMonitor,
        ISecretRedactor secretRedactor,
        IControlPlaneQueueProbe queueProbe,
        IGitWorkspaceManager gitWorkspaceManager)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _taskDiffReader = taskDiffReader ?? throw new ArgumentNullException(nameof(taskDiffReader));
        _diagnosticShellService = diagnosticShellService ?? throw new ArgumentNullException(nameof(diagnosticShellService));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _securityOptionsMonitor = securityOptionsMonitor ?? throw new ArgumentNullException(nameof(securityOptionsMonitor));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _queueProbe = queueProbe ?? throw new ArgumentNullException(nameof(queueProbe));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
    }

    public async Task<ControlPlaneStatusResponse> GetStatusAsync(string listeningUrl, CancellationToken cancellationToken)
    {
        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken);
        var workspaceNames = workspaces.ToDictionary(w => w.Id, w => w.Name);
        var allTasks = await LoadAllTasksAsync(workspaces, cancellationToken);

        var (statusCounts, internalCounts) = BuildStatusCounts(allTasks);
        var inFlightTasks = allTasks.Where(IsInFlight).OrderByDescending(t => t.UpdatedAt).ToList();
        var failedTasks = allTasks.Where(t => t.Status == TaskOverallStatus.Failed).OrderByDescending(t => t.UpdatedAt).ToList();
        var waitingTasks = allTasks.Where(IsWaitingForHuman).OrderByDescending(t => t.UpdatedAt).ToList();

        var queueSnapshot = _queueProbe.GetSnapshot();
        var ownership = _ownershipStore.GetCurrent();

        return new ControlPlaneStatusResponse(
            Version: NcfConstants.NcfVersion,
            ListeningUrl: listeningUrl,
            OwnershipState: ownership.State.ToString(),
            OperationsPaused: _operationsControlService.IsPaused,
            AirGappedMode: _securityOptionsMonitor.CurrentValue.AirGappedMode,
            ActiveWorkerCount: queueSnapshot.ActiveWorkerCount,
            HangfireAvailable: queueSnapshot.HangfireAvailable,
            Queues: queueSnapshot.Queues,
            StatusCounts: statusCounts,
            InternalCounts: internalCounts,
            InFlightCount: inFlightTasks.Count,
            WaitingForHumanCount: waitingTasks.Count,
            InFlightTasks: inFlightTasks.Take(MaxCompactStatusTasks).Select(t => MapCompactTask(t, workspaceNames)).ToList(),
            FailedTasks: failedTasks.Take(MaxCompactStatusTasks).Select(t => MapCompactTask(t, workspaceNames)).ToList(),
            WaitingForHumanTasks: waitingTasks.Take(MaxCompactStatusTasks).Select(t => MapCompactTask(t, workspaceNames)).ToList());
    }

    public async Task<ControlPlaneWorkspacesResponse> GetWorkspacesAsync(CancellationToken cancellationToken)
    {
        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken);
        var summaries = new List<ControlPlaneWorkspaceSummaryDto>(workspaces.Count);

        foreach (var ws in workspaces
                     .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(w => w.Id))
        {
            var tasks = await _taskRepository.GetByWorkspaceIdAsync(ws.Id, cancellationToken);
            var (statusCounts, _) = BuildStatusCounts(tasks);

            summaries.Add(new ControlPlaneWorkspaceSummaryDto(
                Id: ws.Id,
                Name: RedactNonNull(ws.Name),
                Emoji: ws.Emoji,
                ColorCode: ws.ColorCode,
                RepositoryPath: RedactNonNull(ws.RepositoryPath),
                DefaultBaseBranch: ws.DefaultBaseBranch,
                ExecutionMode: ws.ExecutionMode.ToString(),
                DefaultWorkflowId: ws.DefaultWorkflowId,
                StatusCounts: statusCounts,
                InFlightCount: tasks.Count(IsInFlight),
                PendingReviewTaskCount: tasks.Count(TaskBadgeCounter.IsPendingHumanReview),
                WaitingForHumanTaskCount: tasks.Count(IsWaitingForHuman),
                Verification: MapVerificationSummary(ws, isVerificationStale: null)));
        }

        return new ControlPlaneWorkspacesResponse(summaries);
    }

    public async Task<ControlPlaneWorkspaceDetailDto?> GetWorkspaceByIdAsync(int workspaceId, CancellationToken cancellationToken)
    {
        var ws = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken);
        if (ws == null)
        {
            return null;
        }

        var tasks = await _taskRepository.GetByWorkspaceIdAsync(ws.Id, cancellationToken);
        var (statusCounts, internalCounts) = BuildStatusCounts(tasks);
        var gh = ws.GitHubSettings ?? new GitHubIntegrationSettings();
        bool? isVerificationStale = null;
        if (!string.IsNullOrWhiteSpace(ws.LastVerifiedCommitSha))
        {
            var currentHeadSha = await _gitWorkspaceManager.GetBaseBranchHeadShaAsync(ws, ws.DefaultBaseBranch, cancellationToken);
            if (!string.IsNullOrWhiteSpace(currentHeadSha))
            {
                isVerificationStale = !string.Equals(
                    ws.LastVerifiedCommitSha.Trim(),
                    currentHeadSha.Trim(),
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        return new ControlPlaneWorkspaceDetailDto(
            Id: ws.Id,
            Uid: ws.Uid,
            Name: RedactNonNull(ws.Name),
            Emoji: ws.Emoji,
            ColorCode: ws.ColorCode,
            RepositoryPath: RedactNonNull(ws.RepositoryPath),
            DefaultBaseBranch: ws.DefaultBaseBranch,
            ExecutionMode: ws.ExecutionMode.ToString(),
            ContainerImage: _secretRedactor.Redact(ws.ContainerImage),
            ContainerName: _secretRedactor.Redact(ws.ContainerName),
            Ext4MirrorPath: _secretRedactor.Redact(ws.Ext4MirrorPath),
            WslDistribution: ws.WslDistribution,
            BuildTimeoutSeconds: ws.BuildTimeoutSeconds,
            TestTimeoutSeconds: ws.TestTimeoutSeconds,
            DefaultWorkflowId: ws.DefaultWorkflowId,
            GlobalSkillsInjectionMode: ws.GlobalSkillsInjectionMode.ToString(),
            GitHub: new ControlPlaneWorkspaceGitHubSummaryDto(
                Enabled: gh.Enabled,
                RepositoryOwner: gh.RepositoryOwner,
                RepositoryName: gh.RepositoryName,
                IssueTriageEnabled: gh.IssueTriageEnabled,
                PullRequestDeliveryEnabled: gh.PullRequestDeliveryEnabled,
                TaskMirroringEnabled: gh.TaskMirroringEnabled,
                PollingIntervalMinutes: gh.PollingIntervalMinutes),
            StatusCounts: statusCounts,
            InternalCounts: internalCounts,
            InFlightCount: tasks.Count(IsInFlight),
            PendingReviewTaskCount: tasks.Count(TaskBadgeCounter.IsPendingHumanReview),
            WaitingForHumanTaskCount: tasks.Count(IsWaitingForHuman),
            CreatedAt: ws.CreatedAt,
            Verification: MapVerificationSummary(ws, isVerificationStale));
    }

    private ControlPlaneWorkspaceVerificationSummaryDto MapVerificationSummary(Workspace ws, bool? isVerificationStale) =>
        new(
            Status: (ws.LastVerificationStatus ?? WorkspaceVerificationStatus.Unverified).ToString(),
            VerifiedAtUtc: ws.LastVerifiedAtUtc,
            VerifiedCommitSha: ws.LastVerifiedCommitSha,
            Summary: _secretRedactor.Redact(ws.LastVerificationSummary),
            IsVerificationStale: isVerificationStale);

    public async Task<ControlPlaneTasksResponse> GetTasksAsync(ControlPlaneTaskQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var effectiveLimit = Math.Clamp(query.Limit <= 0 ? DefaultTaskLimit : query.Limit, 1, MaxTaskLimit);

        IReadOnlyList<ForgeTask> tasks;
        if (query.WorkspaceId.HasValue)
        {
            tasks = await _taskRepository.GetByWorkspaceIdAsync(query.WorkspaceId.Value, cancellationToken);
        }
        else
        {
            var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken);
            tasks = await LoadAllTasksAsync(workspaces, cancellationToken);
        }

        var statusById = tasks.ToDictionary(t => t.Id, t => t.Status);

        IEnumerable<ForgeTask> filtered = tasks;
        if (query.Statuses.Count > 0)
        {
            var statusSet = query.Statuses.ToHashSet();
            filtered = filtered.Where(t => statusSet.Contains(t.Status));
        }

        if (!string.IsNullOrWhiteSpace(query.StageId))
        {
            var stage = query.StageId.Trim();
            filtered = filtered.Where(t => string.Equals(t.CurrentStageId, stage, StringComparison.OrdinalIgnoreCase));
        }

        if (query.WaitingForHuman.HasValue)
        {
            var expected = query.WaitingForHuman.Value;
            filtered = filtered.Where(t => IsWaitingForHuman(t) == expected);
        }

        if (query.Kind.HasValue)
        {
            filtered = filtered.Where(t => t.Kind == query.Kind.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            filtered = filtered.Where(t =>
                t.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var matched = filtered
            .OrderByDescending(t => t.UpdatedAt)
            .ThenBy(t => t.Id)
            .ToList();

        var items = matched
            .Take(effectiveLimit)
            .Select(t => MapTaskSummary(t, statusById))
            .ToList();

        return new ControlPlaneTasksResponse(items, matched.Count, effectiveLimit);
    }

    public async Task<ControlPlaneTaskDetailDto?> GetTaskByIdAsync(int taskId, CancellationToken cancellationToken)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            return null;
        }

        var wsTasks = await _taskRepository.GetByWorkspaceIdAsync(task.WorkspaceId, cancellationToken);
        var wsTasksById = wsTasks.ToDictionary(t => t.Id);

        var dependsOn = await _taskRepository.GetDependenciesAsync(task.Id, cancellationToken);
        var blockedBy = dependsOn
            .Where(depId => !wsTasksById.TryGetValue(depId, out var depTask) || depTask.Status != TaskOverallStatus.Closed)
            .OrderBy(id => id)
            .ToList();

        var dependentTaskIds = task.DependentTasks
            .Select(d => d.TaskId)
            .Concat(wsTasks
                .Where(other => other.Id != task.Id && other.Dependencies.Any(d => d.DependsOnTaskId == task.Id))
                .Select(other => other.Id))
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        var childTasks = wsTasks
            .Where(t => t.ParentTaskId == task.Id)
            .Concat(task.ChildTasks.Where(c => c.Id != task.Id))
            .GroupBy(c => c.Id)
            .Select(g => g.First())
            .OrderBy(c => c.Id)
            .ToList();

        var childTaskIds = childTasks.Select(c => c.Id).ToList();
        var childStatusCounts = childTasks
            .GroupBy(c => c.Status.ToString())
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var blockingChildCount = childTasks.Count(c =>
            c.Status is not (TaskOverallStatus.Closed or TaskOverallStatus.Cancelled or TaskOverallStatus.Rejected));

        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        var detailedMetrics = QualityGateMetricsExtractor.ExtractDetailed(bag);
        var redactedMetrics = MapDetailedMetrics(detailedMetrics);

        var workflowRetryCount = bag.TryGet<int>(PipelineDataBagKeys.RetryCount, out var rc) ? rc : 0;
        int? maxRetries = bag.TryGet<int>(PipelineDataBagKeys.MaxRetries, out var mr) ? mr : null;
        var stageRetries = ExtractStageRetries(bag);

        var compilerErrors = ExtractCompilerErrors(bag);
        var diagnosticErrors = task.ExecutionLogs
            .Where(l => l.Level >= LogLevel.Error)
            .OrderByDescending(l => l.Timestamp)
            .Take(MaxRecentErrors)
            .Select(l => RedactNonNull(l.Message))
            .ToList();

        var stageExecutions = task.ExecutionRecords
            .OrderBy(r => r.StartedAt)
            .ThenBy(r => r.Id)
            .Select(r => new ControlPlaneStageExecutionDto(
                StageId: r.StageId,
                StageKind: r.StageKind,
                Status: r.Status.ToString(),
                HarnessId: r.HarnessId,
                ModelName: r.ModelName,
                StartedAt: r.StartedAt,
                CompletedAt: r.CompletedAt,
                DurationMs: r.DurationMs,
                PromptTokens: r.PromptTokens,
                CachedInputTokens: r.CachedInputTokens,
                CompletionTokens: r.CompletionTokens,
                TotalTokens: r.TotalTokens,
                Cost: r.Cost,
                CloudSavings: r.CloudSavings,
                Currency: r.Currency,
                TargetRouting: r.TargetRouting))
            .ToList();

        var questions = task.Questions
            .OrderBy(q => q.AskedAt)
            .ThenBy(q => q.Id)
            .Select(q => new ControlPlaneQuestionDto(
                Id: q.Id,
                StageId: q.StageId,
                Prompt: RedactNonNull(q.Prompt),
                Options: ParseQuestionOptions(q.OptionsJson),
                Status: q.Status.ToString(),
                Answer: _secretRedactor.Redact(q.Answer),
                AskedAt: q.AskedAt,
                AnsweredAt: q.AnsweredAt))
            .ToList();

        var workspaceName = task.Workspace?.Name;
        if (workspaceName == null)
        {
            var ws = await _workspaceRepository.GetByIdAsync(task.WorkspaceId, cancellationToken);
            workspaceName = ws?.Name;
        }

        string? taskMarkdownPath = bag.TryGet<string>(PipelineDataBagKeys.TaskMarkdownPath, out var mdPath)
            ? _secretRedactor.Redact(mdPath)
            : null;

        return new ControlPlaneTaskDetailDto(
            Id: task.Id,
            WorkspaceId: task.WorkspaceId,
            WorkspaceName: _secretRedactor.Redact(workspaceName),
            Title: RedactNonNull(task.Title),
            Description: RedactNonNull(task.Description),
            TaskMarkdownPath: taskMarkdownPath,
            Kind: task.Kind.ToString(),
            ParentTaskId: task.ParentTaskId,
            ChildTaskIds: childTaskIds,
            ChildStatusCounts: childStatusCounts,
            BlockingChildCount: blockingChildCount,
            WorkflowId: task.WorkflowId,
            WorkflowCode: task.Workflow?.Code,
            Status: task.Status.ToString(),
            HasExecutionRun: task.HasExecutionRun,
            Origin: task.Origin.ToString(),
            Priority: task.Priority,
            MergeMode: task.MergeMode.ToString(),
            Difficulty: task.Difficulty.ToString(),
            CurrentStageId: task.CurrentStageId,
            BaseBranch: task.BaseBranch,
            FeatureBranch: task.FeatureBranch,
            SquashCommitSha: task.SquashCommitSha,
            IsWaitingForHuman: IsWaitingForHuman(task),
            Version: task.Version,
            DependsOn: dependsOn.OrderBy(id => id).ToList(),
            DependentTaskIds: dependentTaskIds,
            BlockedByTaskIds: blockedBy,
            StageExecutions: stageExecutions,
            QualityGateMetrics: redactedMetrics,
            Retries: new ControlPlaneRetryCountersDto(workflowRetryCount, maxRetries, stageRetries),
            RecentCompilerErrors: compilerErrors,
            RecentDiagnosticErrors: diagnosticErrors,
            Questions: questions,
            CreatedAt: task.CreatedAt,
            UpdatedAt: task.UpdatedAt);
    }

    public async Task<ControlPlaneTaskLogsResponse?> GetTaskLogsAsync(
        int taskId,
        string? stageId,
        LogLevel? minLevel,
        int tail,
        bool includeStageOutput,
        CancellationToken cancellationToken)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            return null;
        }

        var effectiveTail = Math.Clamp(tail <= 0 ? DefaultLogTail : tail, 1, MaxLogTail);

        IEnumerable<ExecutionLog> filtered = task.ExecutionLogs;
        if (!string.IsNullOrWhiteSpace(stageId))
        {
            var stage = stageId.Trim();
            filtered = filtered.Where(l => string.Equals(l.StageId, stage, StringComparison.OrdinalIgnoreCase));
        }

        if (minLevel.HasValue)
        {
            var level = minLevel.Value;
            filtered = filtered.Where(l => l.Level >= level);
        }

        var ordered = filtered
            .OrderBy(l => l.Timestamp)
            .ThenBy(l => l.Id)
            .ToList();

        var bounded = ordered.Count > effectiveTail
            ? ordered.Skip(ordered.Count - effectiveTail).ToList()
            : ordered;

        var logs = bounded
            .Select(l => new ControlPlaneExecutionLogDto(
                Id: l.Id,
                StageId: l.StageId,
                Timestamp: l.Timestamp,
                Level: l.Level.ToString(),
                Source: RedactNonNull(l.Source),
                Message: RedactNonNull(l.Message),
                PayloadJson: RedactJson(l.PayloadJson)))
            .ToList();

        IReadOnlyList<ControlPlaneStageOutputDto> stageOutputs = Array.Empty<ControlPlaneStageOutputDto>();
        if (includeStageOutput)
        {
            var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
            stageOutputs = ExtractStageOutputs(bag, stageId);
        }

        return new ControlPlaneTaskLogsResponse(
            TaskId: task.Id,
            Logs: logs,
            TotalMatching: ordered.Count,
            StageOutputs: stageOutputs);
    }

    public async Task<ControlPlaneTaskDiffResponse?> GetTaskDiffAsync(int taskId, CancellationToken cancellationToken)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            return null;
        }

        var baseBranch = string.IsNullOrWhiteSpace(task.BaseBranch) ? TaskDiffReader.DefaultBaseBranch : task.BaseBranch;
        TaskDiffResult diffResult;
        try
        {
            diffResult = await _taskDiffReader.LoadTaskDiffAsync(task, baseBranch, strict: true, cancellationToken);
        }
        catch (TaskDiffUnavailableException ex)
        {
            var redactedMessage = RedactNonNull(ex.Message);
            throw ex.Provenance.HasValue
                ? new TaskDiffUnavailableException(ex.TaskId, ex.Provenance.Value, redactedMessage, ex)
                : new TaskDiffUnavailableException(ex.TaskId, redactedMessage);
        }

        var redactedFiles = diffResult.Files
            .Select(f => new ControlPlaneDiffFileDto(
                Path: f.Path,
                ChangeType: f.ChangeType.ToString(),
                Additions: f.Additions,
                Deletions: f.Deletions,
                OldContent: RedactNonNull(f.OldContent),
                NewContent: RedactNonNull(f.NewContent)))
            .ToList();

        return new ControlPlaneTaskDiffResponse(
            TaskId: task.Id,
            Provenance: diffResult.Provenance.ToString(),
            BaseBranch: diffResult.BaseBranch,
            SquashCommitSha: diffResult.SquashCommitSha,
            TotalAdditions: diffResult.TotalAdditions,
            TotalDeletions: diffResult.TotalDeletions,
            Files: redactedFiles);
    }

    public async Task<ControlPlaneTaskConversationsResponse?> GetTaskConversationsAsync(
        int taskId,
        string? stageId,
        int? tail,
        CancellationToken cancellationToken)
    {
        var task = await _taskRepository.GetByIdAsync(taskId, cancellationToken);
        if (task == null)
        {
            return null;
        }

        var conversations = await _taskRepository.GetStageConversationsWithTurnsAsync(taskId, cancellationToken);
        IEnumerable<Conversation> filtered = conversations.Where(c => c.ConversationType == ConversationType.StageRun);
        if (!string.IsNullOrWhiteSpace(stageId))
        {
            var stage = stageId.Trim();
            filtered = filtered.Where(c => string.Equals(c.StageId, stage, StringComparison.OrdinalIgnoreCase));
        }

        var mapped = new List<ControlPlaneConversationDto>();
        foreach (var conv in filtered.OrderBy(c => c.StartedAt).ThenBy(c => c.AttemptIndex))
        {
            var orderedTurns = conv.Turns.OrderBy(t => t.TurnIndex).ToList();
            var totalTurns = orderedTurns.Count;
            if (tail.HasValue && tail.Value > 0 && orderedTurns.Count > tail.Value)
            {
                orderedTurns = orderedTurns.Skip(orderedTurns.Count - tail.Value).ToList();
            }

            var turnDtos = orderedTurns.Select(MapTurn).ToList();
            mapped.Add(new ControlPlaneConversationDto(
                ConversationId: conv.Id,
                StageId: conv.StageId,
                StageKind: conv.StageKind.ToString(),
                AttemptIndex: conv.AttemptIndex,
                Status: conv.Status.ToString(),
                ModelName: conv.ModelName,
                HarnessId: conv.HarnessId,
                StartedAt: conv.StartedAt,
                CompletedAt: conv.CompletedAt,
                InputTokens: conv.InputTokens,
                OutputTokens: conv.OutputTokens,
                CachedInputTokens: conv.CachedInputTokens,
                Turns: turnDtos,
                TotalTurns: totalTurns));
        }

        return new ControlPlaneTaskConversationsResponse(task.Id, mapped);
    }

    public async Task<ControlPlaneDoctorResponse> RunDoctorAsync(
        int? workspaceId,
        int? taskId,
        CancellationToken cancellationToken)
    {
        int? resolvedWorkspaceId = workspaceId;
        SandboxScopeKind scopeKind;

        if (taskId.HasValue)
        {
            var task = await _taskRepository.GetByIdAsync(taskId.Value, cancellationToken)
                ?? throw new TaskNotFoundException(taskId.Value);

            if (workspaceId.HasValue)
            {
                _ = await _workspaceRepository.GetByIdAsync(workspaceId.Value, cancellationToken)
                    ?? throw new WorkspaceNotFoundException(workspaceId.Value);

                if (task.WorkspaceId != workspaceId.Value)
                {
                    throw new ArgumentException(
                        $"Task #{task.Id} belongs to workspace #{task.WorkspaceId}, not workspace #{workspaceId.Value}.");
                }
            }

            resolvedWorkspaceId = task.WorkspaceId;
            scopeKind = SandboxScopeKind.TaskWorktree;
        }
        else if (workspaceId.HasValue)
        {
            _ = await _workspaceRepository.GetByIdAsync(workspaceId.Value, cancellationToken)
                ?? throw new WorkspaceNotFoundException(workspaceId.Value);
            scopeKind = SandboxScopeKind.WorkspaceClone;
        }
        else
        {
            scopeKind = SandboxScopeKind.SystemNightwatch;
        }

        var target = new EnvironmentDiagnosticTarget(
            WorkspaceId: resolvedWorkspaceId,
            TaskId: taskId,
            ScopeKindOverride: scopeKind);

        var checks = await _diagnosticShellService.RunEnvironmentDoctorAsync(target, cancellationToken);
        var mappedChecks = checks
            .Select(c => new ControlPlaneDoctorCheckDto(
                Category: c.Category,
                Name: c.Name,
                Status: c.Status.ToString(),
                Summary: RedactNonNull(c.Summary),
                DiagnosticOutput: _secretRedactor.Redact(c.DiagnosticOutput),
                RemediationHint: null))
            .ToList();

        var isHealthy = checks.All(c => c.Status != DoctorCheckStatus.Failed);

        return new ControlPlaneDoctorResponse(
            ScopeKind: scopeKind.ToString(),
            WorkspaceId: resolvedWorkspaceId,
            TaskId: taskId,
            IsHealthy: isHealthy,
            Checks: mappedChecks);
    }

    private async Task<List<ForgeTask>> LoadAllTasksAsync(
        IReadOnlyList<Workspace> workspaces,
        CancellationToken cancellationToken)
    {
        var all = new List<ForgeTask>();
        foreach (var ws in workspaces)
        {
            var wsTasks = await _taskRepository.GetByWorkspaceIdAsync(ws.Id, cancellationToken);
            all.AddRange(wsTasks);
        }

        return all;
    }

    private static (Dictionary<string, int> StatusCounts, Dictionary<string, int> InternalCounts) BuildStatusCounts(
        IReadOnlyCollection<ForgeTask> tasks)
    {
        var statusCounts = BacklogStatuses.ToDictionary(s => s.ToString(), _ => 0, StringComparer.Ordinal);
        var internalCounts = InternalStatuses.ToDictionary(s => s.ToString(), _ => 0, StringComparer.Ordinal);

        foreach (var task in tasks)
        {
            var key = task.Status.ToString();
            if (task.Status is TaskOverallStatus.Draft or TaskOverallStatus.Triage)
            {
                internalCounts[key] = internalCounts.GetValueOrDefault(key) + 1;
            }
            else
            {
                statusCounts[key] = statusCounts.GetValueOrDefault(key) + 1;
            }
        }

        return (statusCounts, internalCounts);
    }

    private static bool IsInFlight(ForgeTask task) =>
        (task.Status == TaskOverallStatus.Open && task.HasExecutionRun) ||
        task.Status is TaskOverallStatus.Reviewed or TaskOverallStatus.Implemented;

    private static bool IsWaitingForHuman(ForgeTask task) =>
        task.IsWaitingForHuman ||
        task.Questions.Any(q => TaskBadgeCounter.IsPendingQuestion(q, task));

    private ControlPlaneCompactTaskDto MapCompactTask(ForgeTask task, IReadOnlyDictionary<int, string> workspaceNames) =>
        new(
            Id: task.Id,
            WorkspaceId: task.WorkspaceId,
            WorkspaceName: RedactNonNull(workspaceNames.GetValueOrDefault(task.WorkspaceId) ?? string.Empty),
            Title: RedactNonNull(task.Title),
            Status: task.Status.ToString(),
            CurrentStageId: task.CurrentStageId,
            UpdatedAt: task.UpdatedAt);

    private ControlPlaneTaskSummaryDto MapTaskSummary(
        ForgeTask task,
        IReadOnlyDictionary<int, TaskOverallStatus> statusById)
    {
        var bag = PipelineDataBag.FromJson(task.PipelineDataJson);
        var retryCount = bag.TryGet<int>(PipelineDataBagKeys.RetryCount, out var rc) ? rc : 0;
        var dependsOn = task.Dependencies
            .Select(d => d.DependsOnTaskId)
            .Distinct()
            .OrderBy(id => id)
            .ToList();
        var blockedBy = dependsOn
            .Where(depId => !statusById.TryGetValue(depId, out var depStatus) || depStatus != TaskOverallStatus.Closed)
            .ToList();

        return new ControlPlaneTaskSummaryDto(
            Id: task.Id,
            WorkspaceId: task.WorkspaceId,
            Title: RedactNonNull(task.Title),
            Kind: task.Kind.ToString(),
            ParentTaskId: task.ParentTaskId,
            WorkflowCode: task.Workflow?.Code,
            Status: task.Status.ToString(),
            HasExecutionRun: task.HasExecutionRun,
            CurrentStageId: task.CurrentStageId,
            Priority: task.Priority,
            MergeMode: task.MergeMode.ToString(),
            Difficulty: task.Difficulty.ToString(),
            WorkflowId: task.WorkflowId,
            BaseBranch: task.BaseBranch,
            FeatureBranch: task.FeatureBranch,
            IsWaitingForHuman: IsWaitingForHuman(task),
            RetryCount: retryCount,
            DependsOn: dependsOn,
            BlockedByTaskIds: blockedBy,
            CreatedAt: task.CreatedAt,
            UpdatedAt: task.UpdatedAt);
    }

    private ControlPlaneQualityGateMetricsDto MapDetailedMetrics(DetailedQualityGateMetrics metrics) =>
        new(
            Coverage: new ControlPlaneCoverageMetricsDto(
                BaselineLineRate: metrics.Coverage.BaselineLineRate,
                CurrentLineRate: metrics.Coverage.CurrentLineRate,
                Delta: metrics.Coverage.Delta,
                BaselinePercent: metrics.Coverage.BaselinePercent,
                CurrentPercent: metrics.Coverage.CurrentPercent,
                DeltaPercent: metrics.Coverage.DeltaPercent),
            Tests: new ControlPlaneTestMetricsDto(
                BaselineTotal: metrics.Tests.BaselineTotal,
                CurrentTotal: metrics.Tests.CurrentTotal,
                Passed: metrics.Tests.Passed,
                Failed: metrics.Tests.Failed,
                DurationMs: metrics.Tests.DurationMs),
            Warnings: new ControlPlaneWarningMetricsDto(
                Baseline: metrics.Warnings.Baseline,
                Current: metrics.Warnings.Current,
                Delta: metrics.Warnings.Delta),
            Sast: new ControlPlaneSastMetricsDto(
                GateStatus: _secretRedactor.Redact(metrics.Sast.GateStatus),
                FindingsSummary: _secretRedactor.Redact(metrics.Sast.FindingsSummary),
                OverallStatus: metrics.Sast.OverallStatus,
                BlockingCount: metrics.Sast.BlockingCount,
                AdvisoryCount: metrics.Sast.AdvisoryCount),
            FailureReasons: new ControlPlaneFailureReasonsDto(
                Coverage: _secretRedactor.Redact(metrics.FailureReasons.Coverage),
                Test: _secretRedactor.Redact(metrics.FailureReasons.Test),
                Build: _secretRedactor.Redact(metrics.FailureReasons.Build),
                Format: _secretRedactor.Redact(metrics.FailureReasons.Format),
                Sast: _secretRedactor.Redact(metrics.FailureReasons.Sast),
                Ratchet: _secretRedactor.Redact(metrics.FailureReasons.Ratchet)));

    private static IReadOnlyDictionary<string, int> ExtractStageRetries(PipelineDataBag bag)
    {
        if (bag.TryGet<Dictionary<string, int>>(PipelineDataBagKeys.StageRetries, out var dict) && dict != null)
        {
            return new Dictionary<string, int>(dict, StringComparer.OrdinalIgnoreCase);
        }

        return new Dictionary<string, int>();
    }

    private IReadOnlyList<string> ExtractCompilerErrors(PipelineDataBag bag)
    {
        if (bag.TryGet<List<string>>(PipelineDataBagKeys.CompilerErrors, out var list) && list != null)
        {
            return list
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Take(MaxRecentErrors)
                .Select(RedactNonNull)
                .ToList();
        }

        if (bag.TryGet<string>(PipelineDataBagKeys.CompilerErrors, out var single) && !string.IsNullOrWhiteSpace(single))
        {
            return [RedactNonNull(single)];
        }

        return Array.Empty<string>();
    }

    private IReadOnlyList<ControlPlaneStageOutputDto> ExtractStageOutputs(PipelineDataBag bag, string? stageFilter)
    {
        var allEntries = bag.GetAll();
        var discoveredStages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var stage in KnownDeterministicStages)
        {
            if (allEntries.ContainsKey(PipelineDataBagKeys.StageCommand(stage)) ||
                allEntries.ContainsKey(PipelineDataBagKeys.StageCommands(stage)) ||
                allEntries.ContainsKey(PipelineDataBagKeys.StageOutput(stage)))
            {
                discoveredStages.Add(stage);
            }
        }

        foreach (var key in allEntries.Keys)
        {
            if (key.EndsWith(".output", StringComparison.OrdinalIgnoreCase))
            {
                discoveredStages.Add(key[..^".output".Length]);
            }
            else if (key.EndsWith(".command", StringComparison.OrdinalIgnoreCase))
            {
                discoveredStages.Add(key[..^".command".Length]);
            }
            else if (key.EndsWith(".commands", StringComparison.OrdinalIgnoreCase))
            {
                discoveredStages.Add(key[..^".commands".Length]);
            }
        }

        var results = new List<ControlPlaneStageOutputDto>();
        foreach (var stage in discoveredStages)
        {
            if (!string.IsNullOrWhiteSpace(stageFilter) &&
                !string.Equals(stage, stageFilter.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? command = bag.TryGet<string>(PipelineDataBagKeys.StageCommand(stage), out var cmd) && !string.IsNullOrWhiteSpace(cmd)
                ? RedactNonNull(cmd)
                : null;

            List<string> commands = new();
            if (bag.TryGet<List<string>>(PipelineDataBagKeys.StageCommands(stage), out var cmdList) && cmdList != null)
            {
                commands = cmdList.Where(c => !string.IsNullOrWhiteSpace(c)).Select(RedactNonNull).ToList();
            }

            string? output = null;
            bool truncated = false;
            if (bag.TryGet<string>(PipelineDataBagKeys.StageOutput(stage), out var rawOut) && !string.IsNullOrEmpty(rawOut))
            {
                var redacted = RedactNonNull(rawOut);
                (output, truncated) = Truncate(redacted, MaxStageOutputChars);
            }

            results.Add(new ControlPlaneStageOutputDto(stage, command, commands, output, truncated));
        }

        return results;
    }

    private ControlPlaneConversationTurnDto MapTurn(ConversationTurn turn)
    {
        var (text, textTrunc) = TruncateOptional(_secretRedactor.Redact(turn.Content), MaxTurnTextChars);
        var (args, argsTrunc) = TruncateOptional(RedactJson(turn.ToolArguments), MaxToolPayloadChars);
        var (result, resultTrunc) = TruncateOptional(RedactJson(turn.ToolResult), MaxToolPayloadChars);

        return new ControlPlaneConversationTurnDto(
            TurnIndex: turn.TurnIndex,
            Role: turn.Role.ToString(),
            Timestamp: turn.Timestamp,
            Text: text,
            ToolName: turn.ToolName,
            ToolArguments: args,
            ToolResult: result,
            DurationMs: turn.DurationMs,
            IsError: turn.IsError,
            Truncated: textTrunc || argsTrunc || resultTrunc);
    }

    private IReadOnlyList<string> ParseQuestionOptions(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson))
        {
            return Array.Empty<string>();
        }

        try
        {
            var options = JsonSerializer.Deserialize<List<string>>(optionsJson);
            return options?.Select(RedactNonNull).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [RedactNonNull(optionsJson)];
        }
    }

    private string RedactNonNull(string value) =>
        _secretRedactor.Redact(value) ?? string.Empty;

    private string? RedactJson(string? json) =>
        string.IsNullOrEmpty(json) ? json : SecretRedactor.RedactJson(_secretRedactor, json);

    private static (string Value, bool Truncated) Truncate(string value, int maxChars)
    {
        if (value.Length <= maxChars)
        {
            return (value, false);
        }

        return (value[..maxChars], true);
    }

    private static (string? Value, bool Truncated) TruncateOptional(string? value, int maxChars)
    {
        if (value is null)
        {
            return (null, false);
        }

        return Truncate(value, maxChars);
    }
}
