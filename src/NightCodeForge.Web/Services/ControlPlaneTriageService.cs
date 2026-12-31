using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Endpoints;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Pre-serialized redacted SSE event frame buffered for replay and fan-out to live observers.
/// </summary>
public sealed record ControlPlaneSseFrame(string EventType, string JsonData);

/// <summary>
/// Manages background untrusted intake triage runs, buffered SSE replay, passive observer
/// detach, explicit cancellation, and post-restart SQLite status/transcript fallback.
/// </summary>
public interface IControlPlaneTriageService : IDisposable
{
    Task<ControlPlaneStartTriageResponse> StartTriageAsync(
        int workspaceId,
        ControlPlaneStartTriageRequest request,
        CancellationToken cancellationToken);

    Task<ControlPlaneTriageRunStatusResponse?> GetRunStatusAsync(
        int runId,
        CancellationToken cancellationToken);

    Task<bool> StreamRunAsync(
        int runId,
        HttpResponse response,
        CancellationToken observerCancellationToken);

    Task<ControlPlaneTriageRunStatusResponse?> CancelRunAsync(
        int runId,
        CancellationToken cancellationToken);
}

public sealed class ControlPlaneTriageService : IControlPlaneTriageService
{
    private const int MaxRetainedCompletedRuns = 200;
    private const string CancelledErrorCode = "CANCELLED";
    private static readonly TimeSpan ActivityDrainTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAgentActivityStreamer _activityStreamer;
    private readonly ISecretRedactor _secretRedactor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ControlPlaneTriageService> _logger;

    private readonly ConcurrentDictionary<int, ActiveTriageRun> _runs = new();
    private int _disposed;

    public ControlPlaneTriageService(
        IServiceScopeFactory scopeFactory,
        IAgentActivityStreamer activityStreamer,
        ISecretRedactor secretRedactor,
        TimeProvider timeProvider,
        ILogger<ControlPlaneTriageService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _activityStreamer = activityStreamer ?? throw new ArgumentNullException(nameof(activityStreamer));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<ControlPlaneStartTriageResponse> StartTriageAsync(
        int workspaceId,
        ControlPlaneStartTriageRequest request,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.ReportMarkdown))
        {
            throw new ArgumentException("Field 'reportMarkdown' is required and cannot be blank.", nameof(request));
        }

        Workspace workspace;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var workspaceRepo = scope.ServiceProvider.GetRequiredService<IWorkspaceRepository>();
            workspace = await workspaceRepo.GetByIdAsync(workspaceId, cancellationToken).ConfigureAwait(false)
                ?? throw new WorkspaceNotFoundException(workspaceId);
        }

        var title = string.IsNullOrWhiteSpace(request.Title)
            ? BuildDefaultTitle(request.ReportMarkdown)
            : request.Title.Trim();
        var baseBranch = string.IsNullOrWhiteSpace(request.BaseBranch)
            ? (string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch) ? WorkflowDefaults.DefaultBaseBranch : workspace.DefaultBaseBranch.Trim())
            : request.BaseBranch.Trim();
        var origin = ParseOrigin(request.Origin);

        var reportRequest = new TriageReportRequest(
            Title: title,
            Description: request.ReportMarkdown,
            BaseBranch: baseBranch,
            Origin: origin,
            ExternalSource: string.IsNullOrWhiteSpace(request.ExternalSource) ? null : request.ExternalSource.Trim(),
            ExternalReferenceId: string.IsNullOrWhiteSpace(request.ExternalReferenceId) ? null : request.ExternalReferenceId.Trim());

        var runCts = new CancellationTokenSource();
        var taskIdTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        ActiveTriageRun? registeredRun = null;

        // Intentionally decoupled from caller HTTP RequestAborted so passive disconnects never cancel background triage.
        _ = Task.Run(async () =>
        {
            CancellationTokenSource? activityCts = null;
            Task? activityTask = null;
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var triageService = scope.ServiceProvider.GetRequiredService<ITriageService>();

                var result = await triageService.RunTriageSessionAsync(
                    workspace,
                    reportRequest,
                    onTriageTaskCreated: createdTaskId =>
                    {
                        if (createdTaskId <= 0)
                        {
                            taskIdTcs.TrySetException(new InvalidOperationException(
                                $"Triage session returned invalid persisted task ID {createdTaskId}."));
                            return;
                        }

                        var run = new ActiveTriageRun(
                            runId: createdTaskId,
                            workspaceId: workspace.Id,
                            title: title,
                            baseBranch: baseBranch,
                            startedAt: _timeProvider.GetUtcNow(),
                            cts: runCts);

                        registeredRun = run;
                        _runs[createdTaskId] = run;
                        PruneOldCompletedRuns();

                        activityCts = new CancellationTokenSource();
                        activityTask = ForwardActivityAsync(run, activityCts.Token);

                        EmitEvent(run, ControlPlaneSseEventTypes.Started, new
                        {
                            runId = run.RunId,
                            workspaceId = run.WorkspaceId,
                            title = Redact(run.Title),
                            baseBranch = Redact(run.BaseBranch),
                            status = ControlPlaneRunStatuses.Running,
                            startedAt = run.StartedAt
                        }, isTerminal: false);

                        taskIdTcs.TrySetResult(createdTaskId);
                    },
                    cancellationToken: runCts.Token).ConfigureAwait(false);

                if (registeredRun == null)
                {
                    if (result.TriageTaskId <= 0)
                    {
                        var ex = new InvalidOperationException(
                            "Triage session completed without providing a persisted ForgeTask ID.");
                        taskIdTcs.TrySetException(ex);
                        return;
                    }

                    var lateRun = new ActiveTriageRun(
                        runId: result.TriageTaskId,
                        workspaceId: workspace.Id,
                        title: title,
                        baseBranch: baseBranch,
                        startedAt: _timeProvider.GetUtcNow(),
                        cts: runCts);
                    registeredRun = lateRun;
                    _runs[result.TriageTaskId] = lateRun;
                    taskIdTcs.TrySetResult(result.TriageTaskId);
                }

                await DrainActivityForwarderAsync(activityCts, activityTask).ConfigureAwait(false);
                activityCts = null;

                var createdIds = result.CreatedTaskIds.Order().ToList();
                var modifiedIds = result.UpdatedTaskIds.Order().ToList();
                var removedIds = result.RemovedTaskIds.Order().ToList();
                var summary = $"Triage completed: {createdIds.Count} created, {modifiedIds.Count} modified, {removedIds.Count} removed.";

                var completedAt = _timeProvider.GetUtcNow();
                var becameTerminal = registeredRun.TryMarkTerminal(
                    ControlPlaneRunStatuses.Completed,
                    completedAt,
                    createdIds,
                    modifiedIds,
                    removedIds,
                    summary,
                    error: null);

                if (becameTerminal)
                {
                    EmitEvent(registeredRun, ControlPlaneSseEventTypes.Completed, new
                    {
                        runId = registeredRun.RunId,
                        workspaceId = registeredRun.WorkspaceId,
                        status = ControlPlaneRunStatuses.Completed,
                        completedAt,
                        createdTaskIds = createdIds,
                        modifiedTaskIds = modifiedIds,
                        removedTaskIds = removedIds,
                        summary = Redact(summary)
                    }, isTerminal: true);
                }
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
                await DrainActivityForwarderAsync(activityCts, activityTask).ConfigureAwait(false);
                activityCts = null;

                if (registeredRun != null)
                {
                    var cancelledAt = _timeProvider.GetUtcNow();
                    var becameTerminal = registeredRun.TryMarkTerminal(
                        ControlPlaneRunStatuses.Cancelled,
                        cancelledAt,
                        createdIds: [],
                        modifiedIds: [],
                        removedIds: [],
                        summary: "Triage run was cancelled.",
                        error: null);

                    await PersistCancelledConversationIfRunningAsync(registeredRun.RunId).ConfigureAwait(false);

                    if (becameTerminal)
                    {
                        EmitEvent(registeredRun, ControlPlaneSseEventTypes.Error, new
                        {
                            runId = registeredRun.RunId,
                            status = ControlPlaneRunStatuses.Cancelled,
                            code = CancelledErrorCode,
                            error = "Triage run was cancelled.",
                            completedAt = cancelledAt
                        }, isTerminal: true);
                    }
                }

                taskIdTcs.TrySetCanceled(runCts.Token);
            }
            catch (Exception ex)
            {
                await DrainActivityForwarderAsync(activityCts, activityTask).ConfigureAwait(false);
                activityCts = null;

                var redactedError = Redact(ex.Message);
                _logger.LogWarning(ex, "Background triage run failed for workspace #{WorkspaceId}.", workspaceId);

                if (registeredRun != null)
                {
                    var failedAt = _timeProvider.GetUtcNow();
                    var becameTerminal = registeredRun.TryMarkTerminal(
                        ControlPlaneRunStatuses.Failed,
                        failedAt,
                        createdIds: [],
                        modifiedIds: [],
                        removedIds: [],
                        summary: null,
                        error: redactedError);

                    if (becameTerminal)
                    {
                        EmitEvent(registeredRun, ControlPlaneSseEventTypes.Error, new
                        {
                            runId = registeredRun.RunId,
                            status = ControlPlaneRunStatuses.Failed,
                            code = ControlPlaneErrorCodes.OperationFailed,
                            error = redactedError,
                            completedAt = failedAt
                        }, isTerminal: true);
                    }
                }

                taskIdTcs.TrySetException(ex);
            }
            finally
            {
                activityCts?.Dispose();
                runCts.Dispose();
            }
        });

        var runId = await taskIdTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (runId <= 0)
        {
            throw new InvalidOperationException("Triage run failed to persist a valid task ID.");
        }

        return new ControlPlaneStartTriageResponse(
            RunId: runId,
            WorkspaceId: workspace.Id,
            Title: Redact(title),
            Status: ControlPlaneRunStatuses.Running,
            StatusUrl: $"{ControlPlaneEndpoints.RoutePrefix}/triage/{runId}",
            StreamUrl: $"{ControlPlaneEndpoints.RoutePrefix}/triage/{runId}/stream");
    }

    public async Task<ControlPlaneTriageRunStatusResponse?> GetRunStatusAsync(
        int runId,
        CancellationToken cancellationToken)
    {
        if (runId <= 0)
        {
            return null;
        }

        if (_runs.TryGetValue(runId, out var run))
        {
            return run.ToStatusDto(_secretRedactor);
        }

        return await LoadPersistedRunStatusAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> StreamRunAsync(
        int runId,
        HttpResponse response,
        CancellationToken observerCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (runId <= 0)
        {
            return false;
        }

        if (_runs.TryGetValue(runId, out var run))
        {
            var (snapshot, reader, isTerminal, unsubscribe) = run.Subscribe();
            try
            {
                SseStreamWriter.ConfigureHeaders(response);
                foreach (var frame in snapshot)
                {
                    await SseStreamWriter.WriteRawFrameAsync(
                        response,
                        frame.EventType,
                        frame.JsonData,
                        observerCancellationToken).ConfigureAwait(false);
                }

                if (isTerminal || reader == null)
                {
                    return true;
                }

                await StreamLiveFramesAsync(response, reader, observerCancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (observerCancellationToken.IsCancellationRequested)
            {
                // Passive observer disconnect: never cancel run.Cts!
                return true;
            }
            finally
            {
                unsubscribe();
            }
        }

        var fallback = await LoadPersistedRunWithConversationsAsync(runId, observerCancellationToken).ConfigureAwait(false);
        if (fallback == null)
        {
            return false;
        }

        SseStreamWriter.ConfigureHeaders(response);
        var (status, conversations) = fallback.Value;

        await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Started, new
        {
            runId = status.RunId,
            workspaceId = status.WorkspaceId,
            title = status.Title,
            baseBranch = status.BaseBranch,
            status = status.Status,
            startedAt = status.StartedAt
        }, observerCancellationToken).ConfigureAwait(false);

        foreach (var conv in conversations)
        {
            foreach (var turn in (conv.Turns ?? []).OrderBy(t => t.TurnIndex))
            {
                switch (turn.Role)
                {
                    case StageTurnRole.Assistant when !string.IsNullOrEmpty(turn.Content):
                        await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Delta, new
                        {
                            runId = status.RunId,
                            text = Redact(turn.Content)
                        }, observerCancellationToken).ConfigureAwait(false);
                        break;
                    case StageTurnRole.Tool:
                        await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.ToolStart, new
                        {
                            runId = status.RunId,
                            toolName = Redact(turn.ToolName),
                            arguments = Redact(turn.ToolArguments)
                        }, observerCancellationToken).ConfigureAwait(false);
                        break;
                    case StageTurnRole.ToolResult:
                        await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.ToolResult, new
                        {
                            runId = status.RunId,
                            toolName = Redact(turn.ToolName),
                            result = Redact(turn.ToolResult),
                            isError = turn.IsError,
                            durationMs = turn.DurationMs
                        }, observerCancellationToken).ConfigureAwait(false);
                        break;
                }
            }
        }

        if (string.Equals(status.Status, ControlPlaneRunStatuses.Completed, StringComparison.Ordinal))
        {
            await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Completed, new
            {
                runId = status.RunId,
                workspaceId = status.WorkspaceId,
                status = status.Status,
                completedAt = status.CompletedAt,
                createdTaskIds = status.CreatedTaskIds,
                modifiedTaskIds = status.ModifiedTaskIds,
                removedTaskIds = status.RemovedTaskIds,
                summary = status.Summary
            }, observerCancellationToken).ConfigureAwait(false);
        }
        else
        {
            var errorMessage = string.Equals(status.Status, ControlPlaneRunStatuses.Running, StringComparison.Ordinal)
                ? "Triage run was interrupted by a host restart while still running."
                : (status.Error ?? status.Summary ?? $"Triage run ended with status '{status.Status}'.");

            await SseStreamWriter.WriteEventAsync(response, ControlPlaneSseEventTypes.Error, new
            {
                runId = status.RunId,
                status = status.Status,
                error = errorMessage,
                completedAt = status.CompletedAt
            }, observerCancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<ControlPlaneTriageRunStatusResponse?> CancelRunAsync(
        int runId,
        CancellationToken cancellationToken)
    {
        if (runId <= 0)
        {
            return null;
        }

        if (_runs.TryGetValue(runId, out var run))
        {
            var cancelledAt = _timeProvider.GetUtcNow();
            var becameTerminal = run.TryMarkTerminal(
                ControlPlaneRunStatuses.Cancelled,
                cancelledAt,
                createdIds: [],
                modifiedIds: [],
                removedIds: [],
                summary: "Triage run was cancelled.",
                error: null);

            if (becameTerminal)
            {
                run.RequestCancel();
                await PersistCancelledConversationIfRunningAsync(runId).ConfigureAwait(false);
                EmitEvent(run, ControlPlaneSseEventTypes.Error, new
                {
                    runId = run.RunId,
                    status = ControlPlaneRunStatuses.Cancelled,
                    code = CancelledErrorCode,
                    error = "Triage run was cancelled.",
                    completedAt = cancelledAt
                }, isTerminal: true);
            }

            return run.ToStatusDto(_secretRedactor);
        }

        var fallback = await LoadPersistedRunWithConversationsAsync(runId, cancellationToken).ConfigureAwait(false);
        if (fallback == null)
        {
            return null;
        }

        var (status, conversations) = fallback.Value;
        var runningConversations = conversations.Where(c => c.Status == StageExecutionStatus.Running).ToList();
        if (runningConversations.Count > 0)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            foreach (var conv in runningConversations)
            {
                await taskRepo.CompleteConversationAsync(
                    conv.Id,
                    StageExecutionStatus.Cancelled,
                    summary: "Cancelled via control-plane API.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return status with
            {
                Status = ControlPlaneRunStatuses.Cancelled,
                CompletedAt = _timeProvider.GetUtcNow(),
                Summary = "Cancelled via control-plane API."
            };
        }

        return status;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var run in _runs.Values)
        {
            run.RequestCancel();
        }
    }

    private async Task ForwardActivityAsync(ActiveTriageRun run, CancellationToken ct)
    {
        try
        {
            await foreach (var evt in _activityStreamer.SubscribeAsync(run.RunId, ct).ConfigureAwait(false))
            {
                var redactedContent = Redact(evt.Content);
                switch (evt.Kind)
                {
                    case AgentActivityKind.MessageDelta:
                        EmitEvent(run, ControlPlaneSseEventTypes.Delta, new
                        {
                            runId = run.RunId,
                            text = redactedContent
                        }, isTerminal: false);
                        break;
                    case AgentActivityKind.ThinkingDelta:
                        EmitEvent(run, ControlPlaneSseEventTypes.Reasoning, new
                        {
                            runId = run.RunId,
                            text = redactedContent
                        }, isTerminal: false);
                        break;
                    case AgentActivityKind.ToolStarted:
                        EmitEvent(run, ControlPlaneSseEventTypes.ToolStart, new
                        {
                            runId = run.RunId,
                            toolName = ExtractMetadataString(evt.Metadata, AgentActivityMetadataKeys.ToolName),
                            content = redactedContent
                        }, isTerminal: false);
                        break;
                    case AgentActivityKind.ToolCompleted:
                        EmitEvent(run, ControlPlaneSseEventTypes.ToolResult, new
                        {
                            runId = run.RunId,
                            toolName = ExtractMetadataString(evt.Metadata, AgentActivityMetadataKeys.ToolName),
                            content = redactedContent,
                            durationMs = evt.Metadata != null && evt.Metadata.TryGetValue(AgentActivityMetadataKeys.DurationMs, out var dur) ? dur : null
                        }, isTerminal: false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Expected when the triage run completes or cancels.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Activity forwarder ended unexpectedly for triage run #{RunId}.", run.RunId);
        }
    }

    private async Task DrainActivityForwarderAsync(CancellationTokenSource? activityCts, Task? activityTask)
    {
        if (activityCts == null)
        {
            return;
        }

        try
        {
            if (activityTask != null)
            {
                await Task.Delay(ActivityDrainTimeout).ConfigureAwait(false);
            }
            activityCts.Cancel();
            if (activityTask != null)
            {
                await activityTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during drain.
        }
        finally
        {
            activityCts.Dispose();
        }
    }

    private async Task PersistCancelledConversationIfRunningAsync(int runId)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            var conversations = await taskRepo.GetStageConversationsWithTurnsAsync(runId, CancellationToken.None).ConfigureAwait(false);
            foreach (var conv in conversations.Where(c => c.Status == StageExecutionStatus.Running))
            {
                await taskRepo.CompleteConversationAsync(
                    conv.Id,
                    StageExecutionStatus.Cancelled,
                    summary: "Cancelled via control-plane API.",
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Cancelled conversation status for triage run #{RunId}.", runId);
        }
    }

    private async Task StreamLiveFramesAsync(
        HttpResponse response,
        ChannelReader<ControlPlaneSseFrame> reader,
        CancellationToken observerCt)
    {
        while (!observerCt.IsCancellationRequested)
        {
            var waitTask = reader.WaitToReadAsync(observerCt).AsTask();
            var delayTask = Task.Delay(SseStreamWriter.DefaultHeartbeatInterval, observerCt);
            var completed = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);

            if (completed == delayTask)
            {
                observerCt.ThrowIfCancellationRequested();
                await SseStreamWriter.WriteKeepaliveAsync(response, observerCt).ConfigureAwait(false);
                continue;
            }

            if (!await waitTask.ConfigureAwait(false))
            {
                return;
            }

            while (reader.TryRead(out var frame))
            {
                await SseStreamWriter.WriteRawFrameAsync(response, frame.EventType, frame.JsonData, observerCt).ConfigureAwait(false);
            }
        }
    }

    private async Task<ControlPlaneTriageRunStatusResponse?> LoadPersistedRunStatusAsync(
        int runId,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadPersistedRunWithConversationsAsync(runId, cancellationToken).ConfigureAwait(false);
        return loaded?.Status;
    }

    private async Task<(ControlPlaneTriageRunStatusResponse Status, IReadOnlyList<Conversation> Conversations)?> LoadPersistedRunWithConversationsAsync(
        int runId,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var taskRepo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();

        var task = await taskRepo.GetByIdAsync(runId, cancellationToken).ConfigureAwait(false);
        if (task == null || task.Status != TaskOverallStatus.Triage)
        {
            return null;
        }

        var conversations = await taskRepo.GetStageConversationsWithTurnsAsync(runId, cancellationToken).ConfigureAwait(false);
        var latest = conversations
            .OrderByDescending(c => c.StartedAt)
            .ThenByDescending(c => c.Id)
            .FirstOrDefault();

        var derivedStatus = latest?.Status switch
        {
            StageExecutionStatus.Completed => ControlPlaneRunStatuses.Completed,
            StageExecutionStatus.Failed => ControlPlaneRunStatuses.Failed,
            StageExecutionStatus.Cancelled => ControlPlaneRunStatuses.Cancelled,
            StageExecutionStatus.Interrupted => ControlPlaneRunStatuses.Cancelled,
            StageExecutionStatus.Running => ControlPlaneRunStatuses.Running,
            StageExecutionStatus.WaitingForHuman => ControlPlaneRunStatuses.Running,
            _ => ControlPlaneRunStatuses.Pending
        };

        var summary = latest?.Summary != null ? Redact(latest.Summary) : null;
        var error = derivedStatus == ControlPlaneRunStatuses.Failed ? summary : null;

        var status = new ControlPlaneTriageRunStatusResponse(
            RunId: task.Id,
            WorkspaceId: task.WorkspaceId,
            Title: Redact(task.Title),
            BaseBranch: Redact(task.BaseBranch),
            Status: derivedStatus,
            StartedAt: new DateTimeOffset(DateTime.SpecifyKind(task.CreatedAt, DateTimeKind.Utc)),
            CompletedAt: latest?.CompletedAt.HasValue == true
                ? new DateTimeOffset(DateTime.SpecifyKind(latest.CompletedAt.Value, DateTimeKind.Utc))
                : null,
            CreatedTaskIds: [],
            ModifiedTaskIds: [],
            RemovedTaskIds: [],
            Summary: summary,
            Error: error);

        return (status, conversations);
    }

    private void EmitEvent<T>(ActiveTriageRun run, string eventType, T payload, bool isTerminal)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        run.Publish(new ControlPlaneSseFrame(eventType, json), isTerminal);
    }

    private string Redact(string? value) =>
        value == null ? string.Empty : (_secretRedactor.Redact(value) ?? string.Empty);

    private string? ExtractMetadataString(IReadOnlyDictionary<string, object?>? metadata, string key) =>
        metadata != null && metadata.TryGetValue(key, out var raw) && raw != null
            ? Redact(raw.ToString())
            : null;

    private void PruneOldCompletedRuns()
    {
        var completed = _runs.Values
            .Where(r => r.IsTerminal)
            .OrderBy(r => r.CompletedAt ?? r.StartedAt)
            .ToList();

        var excess = completed.Count - MaxRetainedCompletedRuns;
        for (int i = 0; i < excess; i++)
        {
            _runs.TryRemove(completed[i].RunId, out _);
        }
    }

    private static string BuildDefaultTitle(string reportMarkdown)
    {
        var firstLine = reportMarkdown
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "CLI Triage Report";
        var cleaned = firstLine.TrimStart('#', ' ', '\t');
        if (cleaned.Length > 120)
        {
            cleaned = cleaned[..120].TrimEnd();
        }
        return string.IsNullOrWhiteSpace(cleaned) ? "CLI Triage Report" : cleaned;
    }

    private static TaskOrigin ParseOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return TaskOrigin.UntrustedIntake;
        }

        if (Enum.TryParse<TaskOrigin>(origin.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"Invalid origin value '{origin}'.");
    }

    private sealed class ActiveTriageRun
    {
        private readonly object _gate = new();
        private readonly List<ControlPlaneSseFrame> _bufferedFrames = new();
        private readonly List<Channel<ControlPlaneSseFrame>> _subscribers = new();
        private readonly CancellationTokenSource _cts;

        private string _status = ControlPlaneRunStatuses.Running;
        private DateTimeOffset? _completedAt;
        private IReadOnlyList<int> _createdTaskIds = [];
        private IReadOnlyList<int> _modifiedTaskIds = [];
        private IReadOnlyList<int> _removedTaskIds = [];
        private string? _summary;
        private string? _error;
        private bool _isTerminal;

        public ActiveTriageRun(
            int runId,
            int workspaceId,
            string title,
            string baseBranch,
            DateTimeOffset startedAt,
            CancellationTokenSource cts)
        {
            RunId = runId;
            WorkspaceId = workspaceId;
            Title = title;
            BaseBranch = baseBranch;
            StartedAt = startedAt;
            _cts = cts;
        }

        public int RunId { get; }
        public int WorkspaceId { get; }
        public string Title { get; }
        public string BaseBranch { get; }
        public DateTimeOffset StartedAt { get; }

        public bool IsTerminal
        {
            get { lock (_gate) { return _isTerminal; } }
        }

        public DateTimeOffset? CompletedAt
        {
            get { lock (_gate) { return _completedAt; } }
        }

        public void RequestCancel()
        {
            try
            {
                if (!_cts.IsCancellationRequested)
                {
                    _cts.Cancel();
                }
            }
            catch (ObjectDisposedException)
            {
                // Justification: background run already finished and disposed its CTS.
            }
        }

        public bool TryMarkTerminal(
            string status,
            DateTimeOffset completedAt,
            IReadOnlyList<int> createdIds,
            IReadOnlyList<int> modifiedIds,
            IReadOnlyList<int> removedIds,
            string? summary,
            string? error)
        {
            lock (_gate)
            {
                if (_isTerminal)
                {
                    return false;
                }

                _isTerminal = true;
                _status = status;
                _completedAt = completedAt;
                _createdTaskIds = createdIds;
                _modifiedTaskIds = modifiedIds;
                _removedTaskIds = removedIds;
                _summary = summary;
                _error = error;
                return true;
            }
        }

        public void Publish(ControlPlaneSseFrame frame, bool isTerminal)
        {
            lock (_gate)
            {
                _bufferedFrames.Add(frame);
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(frame);
                    if (isTerminal)
                    {
                        subscriber.Writer.TryComplete();
                    }
                }

                if (isTerminal)
                {
                    _subscribers.Clear();
                }
            }
        }

        public (IReadOnlyList<ControlPlaneSseFrame> Snapshot, ChannelReader<ControlPlaneSseFrame>? Reader, bool IsTerminal, Action Unsubscribe) Subscribe()
        {
            lock (_gate)
            {
                var snapshot = _bufferedFrames.ToList();
                if (_isTerminal)
                {
                    return (snapshot, null, true, static () => { });
                }

                var channel = Channel.CreateUnbounded<ControlPlaneSseFrame>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });
                _subscribers.Add(channel);

                return (snapshot, channel.Reader, false, () =>
                {
                    lock (_gate)
                    {
                        _subscribers.Remove(channel);
                    }
                    channel.Writer.TryComplete();
                });
            }
        }

        public ControlPlaneTriageRunStatusResponse ToStatusDto(ISecretRedactor redactor)
        {
            lock (_gate)
            {
                return new ControlPlaneTriageRunStatusResponse(
                    RunId: RunId,
                    WorkspaceId: WorkspaceId,
                    Title: redactor.Redact(Title) ?? string.Empty,
                    BaseBranch: redactor.Redact(BaseBranch) ?? string.Empty,
                    Status: _status,
                    StartedAt: StartedAt,
                    CompletedAt: _completedAt,
                    CreatedTaskIds: _createdTaskIds,
                    ModifiedTaskIds: _modifiedTaskIds,
                    RemovedTaskIds: _removedTaskIds,
                    Summary: _summary == null ? null : redactor.Redact(_summary),
                    Error: _error == null ? null : redactor.Redact(_error));
            }
        }
    }
}
