using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Structured result returned by <see cref="ControlPlaneApiClient"/> calls.
/// </summary>
public sealed record ControlPlaneApiResult<T>(
    bool IsSuccess,
    T? Value,
    HttpStatusCode? StatusCode,
    string? ErrorMessage,
    string? ErrorCode,
    ControlPlaneErrorDto? ErrorDetails = null)
{
    public static ControlPlaneApiResult<T> Ok(T value, HttpStatusCode statusCode) =>
        new(true, value, statusCode, null, null);

    public static ControlPlaneApiResult<T> Fail(HttpStatusCode? statusCode, string message, string? code = null, ControlPlaneErrorDto? errorDetails = null) =>
        new(false, default, statusCode, message, code, errorDetails);
}

/// <summary>
/// Active SSE HTTP response wrapper returned by streaming methods on <see cref="ControlPlaneApiClient"/>.
/// Callers must dispose this object when finished reading events.
/// </summary>
public sealed class ControlPlaneSseStreamResult : IDisposable
{
    private readonly HttpResponseMessage? _response;
    private readonly Stream? _stream;

    private ControlPlaneSseStreamResult(
        bool isSuccess,
        HttpResponseMessage? response,
        Stream? stream,
        HttpStatusCode? statusCode,
        string? errorMessage,
        string? errorCode)
    {
        IsSuccess = isSuccess;
        _response = response;
        _stream = stream;
        StatusCode = statusCode;
        ErrorMessage = errorMessage;
        ErrorCode = errorCode;
    }

    public bool IsSuccess { get; }
    public Stream Stream => _stream ?? throw new InvalidOperationException("SSE stream is not available for a failed response.");
    public HttpStatusCode? StatusCode { get; }
    public string? ErrorMessage { get; }
    public string? ErrorCode { get; }

    public static ControlPlaneSseStreamResult Ok(HttpResponseMessage response, Stream stream) =>
        new(true, response, stream, response.StatusCode, null, null);

    public static ControlPlaneSseStreamResult Fail(HttpStatusCode? statusCode, string message, string? code = null) =>
        new(false, null, null, statusCode, message, code);

    public void Dispose()
    {
        _stream?.Dispose();
        _response?.Dispose();
    }
}

/// <summary>
/// Strictly HTTP-only client for the <c>/api/v1/*</c> local control-plane API,
/// using <see cref="ControlPlaneJsonContext"/> source generation.
/// </summary>
public sealed class ControlPlaneApiClient : IDisposable
{
    private const string JsonMediaType = "application/json";
    private const int VerifyHttpTimeoutMarginSeconds = 120;
    private static readonly TimeSpan MaxCancelAfterTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LongOperationTimeout = TimeSpan.FromMinutes(30);

    private readonly HttpClient _httpClient;
    private readonly HttpClient _streamingHttpClient;
    private readonly bool _ownsHttpClient;
    private readonly bool _ownsStreamingHttpClient;
    private readonly string _baseUrl;
    private readonly string? _actorHeader;
    private readonly TimeSpan _longOperationTimeout = LongOperationTimeout;

    internal TimeSpan LongOperationTimeoutOverride
    {
        get => _longOperationTimeout;
        init
        {
            if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value > MaxCancelAfterTimeout))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    value,
                    $"Long-operation timeout must be between > 0 and {MaxCancelAfterTimeout.TotalMilliseconds:0}ms, or Timeout.InfiniteTimeSpan.");
            }

            _longOperationTimeout = value;
        }
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey)
        : this(new HttpClient(), new HttpClient(), baseUrl, apiKey, ownsHttpClient: true, ownsStreamingHttpClient: true, DefaultTimeout, actorHeader: null)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, string? actorHeader)
        : this(new HttpClient(), new HttpClient(), baseUrl, apiKey, ownsHttpClient: true, ownsStreamingHttpClient: true, DefaultTimeout, actorHeader)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            new HttpClient(innerHandler, disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            ownsStreamingHttpClient: true,
            DefaultTimeout,
            actorHeader: null)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler, string? actorHeader)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            new HttpClient(innerHandler, disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            ownsStreamingHttpClient: true,
            DefaultTimeout,
            actorHeader)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler, TimeSpan timeout)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            new HttpClient(innerHandler, disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            ownsStreamingHttpClient: true,
            timeout,
            actorHeader: null)
    {
    }

    /// <remarks>
    /// The caller-owned <see cref="HttpClient.Timeout"/> is not mutated; when finite and shorter than
    /// <see cref="LongOperationTimeout"/>, it caps long-operation calls as well.
    /// </remarks>
    public ControlPlaneApiClient(HttpClient httpClient, string baseUrl, string apiKey)
        : this(httpClient, httpClient, baseUrl, apiKey, ownsHttpClient: false, ownsStreamingHttpClient: false, httpClient?.Timeout ?? DefaultTimeout, actorHeader: null)
    {
    }

    private ControlPlaneApiClient(
        HttpClient httpClient,
        HttpClient streamingHttpClient,
        string baseUrl,
        string apiKey,
        bool ownsHttpClient,
        bool ownsStreamingHttpClient,
        TimeSpan timeout,
        string? actorHeader)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _streamingHttpClient = streamingHttpClient ?? throw new ArgumentNullException(nameof(streamingHttpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        _baseUrl = baseUrl.Trim().TrimEnd('/');
        _ownsHttpClient = ownsHttpClient;
        _ownsStreamingHttpClient = ownsStreamingHttpClient;
        _actorHeader = string.IsNullOrWhiteSpace(actorHeader) ? null : actorHeader.Trim();
        if (_ownsHttpClient)
        {
            _httpClient.Timeout = timeout;
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        }

        if (_ownsStreamingHttpClient)
        {
            _streamingHttpClient.Timeout = Timeout.InfiniteTimeSpan;
        }

        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (!ReferenceEquals(_streamingHttpClient, _httpClient))
        {
            _streamingHttpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    public TimeSpan StreamingTimeout => _streamingHttpClient.Timeout;

    public string BaseUrl => _baseUrl;

    public Task<ControlPlaneApiResult<StatusResponseDto>> GetStatusAsync(CancellationToken cancellationToken) =>
        GetAsync("/api/v1/status", ControlPlaneJsonContext.Default.StatusResponseDto, cancellationToken);

    public Task<ControlPlaneApiResult<WorkspacesResponseDto>> GetWorkspacesAsync(CancellationToken cancellationToken) =>
        GetAsync("/api/v1/workspaces", ControlPlaneJsonContext.Default.WorkspacesResponseDto, cancellationToken);

    public Task<ControlPlaneApiResult<WorkspaceDetailDto>> GetWorkspaceByIdAsync(int id, CancellationToken cancellationToken) =>
        GetAsync($"/api/v1/workspaces/{id}", ControlPlaneJsonContext.Default.WorkspaceDetailDto, cancellationToken);

    public Task<ControlPlaneApiResult<TasksResponseDto>> GetTasksAsync(
        int? workspaceId,
        IReadOnlyList<string> statuses,
        string? stageId,
        bool? waitingForHuman,
        string? search,
        string? kind,
        int? limit,
        CancellationToken cancellationToken)
    {
        var queryParts = new List<string>();
        if (workspaceId.HasValue) queryParts.Add($"workspaceId={workspaceId.Value}");
        foreach (var status in statuses)
        {
            if (!string.IsNullOrWhiteSpace(status))
            {
                queryParts.Add($"status={Uri.EscapeDataString(status.Trim())}");
            }
        }
        if (!string.IsNullOrWhiteSpace(stageId)) queryParts.Add($"stageId={Uri.EscapeDataString(stageId.Trim())}");
        if (waitingForHuman.HasValue) queryParts.Add($"waitingForHuman={(waitingForHuman.Value ? "true" : "false")}");
        if (!string.IsNullOrWhiteSpace(search)) queryParts.Add($"search={Uri.EscapeDataString(search.Trim())}");
        if (!string.IsNullOrWhiteSpace(kind)) queryParts.Add($"kind={Uri.EscapeDataString(kind.Trim())}");
        if (limit.HasValue) queryParts.Add($"limit={limit.Value}");

        var path = queryParts.Count > 0 ? $"/api/v1/tasks?{string.Join("&", queryParts)}" : "/api/v1/tasks";
        return GetAsync(path, ControlPlaneJsonContext.Default.TasksResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<TaskDetailDto>> GetTaskByIdAsync(int id, CancellationToken cancellationToken) =>
        GetAsync($"/api/v1/tasks/{id}", ControlPlaneJsonContext.Default.TaskDetailDto, cancellationToken);

    public Task<ControlPlaneApiResult<TaskLogsResponseDto>> GetTaskLogsAsync(
        int id,
        string? stageId,
        string? level,
        int? tail,
        bool includeStageOutput,
        CancellationToken cancellationToken)
    {
        var queryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stageId)) queryParts.Add($"stageId={Uri.EscapeDataString(stageId.Trim())}");
        if (!string.IsNullOrWhiteSpace(level)) queryParts.Add($"level={Uri.EscapeDataString(level.Trim())}");
        if (tail.HasValue) queryParts.Add($"tail={tail.Value}");
        queryParts.Add($"includeStageOutput={(includeStageOutput ? "true" : "false")}");

        var path = $"/api/v1/tasks/{id}/logs?{string.Join("&", queryParts)}";
        return GetAsync(path, ControlPlaneJsonContext.Default.TaskLogsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<TaskDiffResponseDto>> GetTaskDiffAsync(int id, CancellationToken cancellationToken) =>
        GetAsync($"/api/v1/tasks/{id}/diff", ControlPlaneJsonContext.Default.TaskDiffResponseDto, cancellationToken);

    public Task<ControlPlaneApiResult<TaskConversationsResponseDto>> GetTaskConversationsAsync(
        int id,
        string? stageId,
        int? tail,
        CancellationToken cancellationToken)
    {
        var queryParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(stageId)) queryParts.Add($"stageId={Uri.EscapeDataString(stageId.Trim())}");
        if (tail.HasValue) queryParts.Add($"tail={tail.Value}");

        var path = queryParts.Count > 0
            ? $"/api/v1/tasks/{id}/conversations?{string.Join("&", queryParts)}"
            : $"/api/v1/tasks/{id}/conversations";
        return GetAsync(path, ControlPlaneJsonContext.Default.TaskConversationsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<DoctorResponseDto>> GetDoctorAsync(
        int? workspaceId,
        int? taskId,
        CancellationToken cancellationToken)
    {
        var queryParts = new List<string>();
        if (workspaceId.HasValue) queryParts.Add($"workspaceId={workspaceId.Value}");
        if (taskId.HasValue) queryParts.Add($"taskId={taskId.Value}");

        var path = queryParts.Count > 0
            ? $"/api/v1/diagnostics/doctor?{string.Join("&", queryParts)}"
            : "/api/v1/diagnostics/doctor";
        return SendLongOperationAsync(
            HttpMethod.Get,
            path,
            jsonBody: null,
            ControlPlaneJsonContext.Default.DoctorResponseDto,
            cancellationToken);
    }

    // ---- Step 12.68B Mutation Operations ----

    public Task<ControlPlaneApiResult<SyncTasksResponseDto>> SyncTasksAsync(int workspaceId, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/workspaces/{workspaceId}/sync-tasks",
            new EmptyRequestDto(),
            ControlPlaneJsonContext.Default.EmptyRequestDto,
            ControlPlaneJsonContext.Default.SyncTasksResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<PromoteResponseDto>> PromoteTaskAsync(int taskId, PromoteTaskRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/promote",
            request,
            ControlPlaneJsonContext.Default.PromoteTaskRequestDto,
            ControlPlaneJsonContext.Default.PromoteResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<PromoteResponseDto>> PromoteBatchAsync(PromoteBatchRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/tasks/promote-batch",
            request,
            ControlPlaneJsonContext.Default.PromoteBatchRequestDto,
            ControlPlaneJsonContext.Default.PromoteResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> RejectTaskAsync(int taskId, ReasonRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/reject",
            request,
            ControlPlaneJsonContext.Default.ReasonRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> CancelTaskAsync(int taskId, ReasonRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/cancel",
            request,
            ControlPlaneJsonContext.Default.ReasonRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<DemoteTaskResponseDto>> DemoteTaskAsync(int taskId, DemoteTaskRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/demote",
            request,
            ControlPlaneJsonContext.Default.DemoteTaskRequestDto,
            ControlPlaneJsonContext.Default.DemoteTaskResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> AnswerTaskAsync(int taskId, AnswerTaskRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/answer",
            request,
            ControlPlaneJsonContext.Default.AnswerTaskRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> RequestChangesAsync(int taskId, RequestChangesRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/request-changes",
            request,
            ControlPlaneJsonContext.Default.RequestChangesRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<ApproveTaskResponseDto>> ApproveTaskAsync(int taskId, ApproveTaskRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/approve",
            request,
            ControlPlaneJsonContext.Default.ApproveTaskRequestDto,
            ControlPlaneJsonContext.Default.ApproveTaskResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> RetryStageAsync(int taskId, RetryStageRequestDto request, CancellationToken cancellationToken)
    {
        var path = $"/api/v1/tasks/{taskId}/retry-stage";
        if (request.RecreateContainer)
        {
            var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.RetryStageRequestDto);
            return SendLongOperationAsync(
                HttpMethod.Post,
                path,
                jsonBody,
                ControlPlaneJsonContext.Default.TaskMutationResponseDto,
                cancellationToken);
        }

        return PostAsync(
            path,
            request,
            ControlPlaneJsonContext.Default.RetryStageRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> RestartTaskAsync(int taskId, bool hardReset, RestartTaskRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            hardReset ? $"/api/v1/tasks/{taskId}/hard-reset" : $"/api/v1/tasks/{taskId}/restart",
            request,
            ControlPlaneJsonContext.Default.RestartTaskRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<PurgeGitLocksResponseDto>> PurgeGitLocksAsync(PurgeGitLocksRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/remediation/purge-git-locks",
            request,
            ControlPlaneJsonContext.Default.PurgeGitLocksRequestDto,
            ControlPlaneJsonContext.Default.PurgeGitLocksResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<RecreateContainerResponseDto>> RecreateContainerAsync(RecreateContainerRequestDto request, CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.RecreateContainerRequestDto);
        return SendLongOperationAsync(
            HttpMethod.Post,
            "/api/v1/remediation/recreate-container",
            jsonBody,
            ControlPlaneJsonContext.Default.RecreateContainerResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<PruneStackImagesResponseDto>> PruneStackImagesAsync(PruneStackImagesRequestDto request, CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.PruneStackImagesRequestDto);
        return SendLongOperationAsync(
            HttpMethod.Post,
            "/api/v1/remediation/prune-stack-images",
            jsonBody,
            ControlPlaneJsonContext.Default.PruneStackImagesResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<ResetRouterAffinityResponseDto>> ResetRouterAffinityAsync(ResetRouterAffinityRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/remediation/reset-router-affinity",
            request,
            ControlPlaneJsonContext.Default.ResetRouterAffinityRequestDto,
            ControlPlaneJsonContext.Default.ResetRouterAffinityResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<OperationsResponseDto>> PauseOperationsAsync(OperationsRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/operations/pause",
            request,
            ControlPlaneJsonContext.Default.OperationsRequestDto,
            ControlPlaneJsonContext.Default.OperationsResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<OperationsResponseDto>> ResumeOperationsAsync(CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/operations/resume",
            new EmptyRequestDto(),
            ControlPlaneJsonContext.Default.EmptyRequestDto,
            ControlPlaneJsonContext.Default.OperationsResponseDto,
            cancellationToken);

    // ---- Step 12.73 Live Inference Concurrency Operations ----

    public Task<ControlPlaneApiResult<ConcurrencySnapshotDto>> GetConcurrencyAsync(CancellationToken cancellationToken) =>
        GetAsync(
            "/api/v1/ops/concurrency",
            ControlPlaneJsonContext.Default.ConcurrencySnapshotDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<SetConcurrencyResponseDto>> SetConcurrencyAsync(
        SetConcurrencyRequestDto request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Put,
            "/api/v1/ops/concurrency",
            request,
            ControlPlaneJsonContext.Default.SetConcurrencyRequestDto,
            ControlPlaneJsonContext.Default.SetConcurrencyResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<CancelConcurrencyResponseDto>> CancelPendingConcurrencyAsync(CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Delete,
            "/api/v1/ops/concurrency/pending",
            ControlPlaneJsonContext.Default.CancelConcurrencyResponseDto,
            cancellationToken);

    // ---- Step 12.68C Workspace Provisioning, Settings & Memory Operations ----

    public Task<ControlPlaneApiResult<WorkspaceProbeResponseDto>> ProbeWorkspaceAsync(
        WorkspaceProbeRequestDto request,
        CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/workspaces/probe",
            request,
            ControlPlaneJsonContext.Default.WorkspaceProbeRequestDto,
            ControlPlaneJsonContext.Default.WorkspaceProbeResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<WorkspaceDetailDto>> CreateWorkspaceAsync(
        CreateWorkspaceRequestDto request,
        CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.CreateWorkspaceRequestDto);
        return SendLongOperationAsync(
            HttpMethod.Post,
            "/api/v1/workspaces",
            jsonBody,
            ControlPlaneJsonContext.Default.WorkspaceDetailDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<WorkspaceDetailDto>> UpdateWorkspaceAsync(
        int workspaceId,
        UpdateWorkspaceRequestDto request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Patch,
            $"/api/v1/workspaces/{workspaceId}",
            request,
            ControlPlaneJsonContext.Default.UpdateWorkspaceRequestDto,
            ControlPlaneJsonContext.Default.WorkspaceDetailDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<RemoveWorkspaceResponseDto>> RemoveWorkspaceAsync(
        int workspaceId,
        CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Delete,
            $"/api/v1/workspaces/{workspaceId}",
            ControlPlaneJsonContext.Default.RemoveWorkspaceResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<VerifyWorkspaceResponseDto>> VerifyWorkspaceAsync(
        int workspaceId,
        VerifyWorkspaceRequestDto request,
        CancellationToken cancellationToken)
    {
        var body = System.Text.Json.JsonSerializer.Serialize(
            request,
            ControlPlaneJsonContext.Default.VerifyWorkspaceRequestDto);
        TimeSpan? timeoutOverride = null;
        if (request.TimeoutSeconds.HasValue && LongOperationTimeoutOverride == LongOperationTimeout)
        {
            var computed = TimeSpan.FromSeconds((request.TimeoutSeconds.Value * 2L) + VerifyHttpTimeoutMarginSeconds);
            if (computed > LongOperationTimeoutOverride)
            {
                timeoutOverride = computed;
            }
        }

        return SendLongOperationAsync(
            HttpMethod.Post,
            $"/api/v1/workspaces/{workspaceId}/verify",
            jsonBody: body,
            ControlPlaneJsonContext.Default.VerifyWorkspaceResponseDto,
            cancellationToken,
            timeoutOverride);
    }

    public Task<ControlPlaneApiResult<GitHubStatusResponseDto>> GetGitHubStatusAsync(CancellationToken cancellationToken) =>
        GetAsync(
            "/api/v1/github/status",
            ControlPlaneJsonContext.Default.GitHubStatusResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<GitHubTestResponseDto>> TestWorkspaceGitHubAsync(
        int workspaceId,
        CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/workspaces/{workspaceId}/github/test",
            new EmptyRequestDto(),
            ControlPlaneJsonContext.Default.EmptyRequestDto,
            ControlPlaneJsonContext.Default.GitHubTestResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<SettingsResponseDto>> GetSettingsAsync(
        string section,
        int? workspaceId,
        CancellationToken cancellationToken)
    {
        var path = workspaceId.HasValue
            ? $"/api/v1/workspaces/{workspaceId.Value}/settings/{Uri.EscapeDataString(section)}"
            : $"/api/v1/settings/{Uri.EscapeDataString(section)}";
        return GetAsync(path, ControlPlaneJsonContext.Default.SettingsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<SettingsResponseDto>> PatchSettingsRawAsync(
        string section,
        int? workspaceId,
        string rawJsonBody,
        CancellationToken cancellationToken)
    {
        var path = workspaceId.HasValue
            ? $"/api/v1/workspaces/{workspaceId.Value}/settings/{Uri.EscapeDataString(section)}"
            : $"/api/v1/settings/{Uri.EscapeDataString(section)}";
        return SendRawJsonAsync(
            HttpMethod.Patch,
            path,
            rawJsonBody,
            ControlPlaneJsonContext.Default.SettingsResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<MemoryListResponseDto>> ListMemoryAsync(
        int workspaceId,
        CancellationToken cancellationToken) =>
        GetAsync(
            $"/api/v1/workspaces/{workspaceId}/memory",
            ControlPlaneJsonContext.Default.MemoryListResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<MemoryFileResponseDto>> ReadSharedMemoryAsync(
        int workspaceId,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var normalized = relativePath.Trim().Replace('\\', '/');
        var encodedSegments = string.Join('/', normalized.Split('/').Select(Uri.EscapeDataString));
        return GetAsync(
            $"/api/v1/workspaces/{workspaceId}/memory/shared/{encodedSegments}",
            ControlPlaneJsonContext.Default.MemoryFileResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<MemoryFileResponseDto>> ReadLocalMemoryAsync(
        int workspaceId,
        string fileName,
        CancellationToken cancellationToken) =>
        GetAsync(
            $"/api/v1/workspaces/{workspaceId}/memory/local/{Uri.EscapeDataString(fileName)}",
            ControlPlaneJsonContext.Default.MemoryFileResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<SetMemoryResponseDto>> SetLocalMemoryAsync(
        int workspaceId,
        string fileName,
        string content,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Put,
            $"/api/v1/workspaces/{workspaceId}/memory/local/{Uri.EscapeDataString(fileName)}",
            new SetMemoryRequestDto(content),
            ControlPlaneJsonContext.Default.SetMemoryRequestDto,
            ControlPlaneJsonContext.Default.SetMemoryResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<DeleteMemoryResponseDto>> DeleteLocalMemoryAsync(
        int workspaceId,
        string fileName,
        CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Delete,
            $"/api/v1/workspaces/{workspaceId}/memory/local/{Uri.EscapeDataString(fileName)}",
            ControlPlaneJsonContext.Default.DeleteMemoryResponseDto,
            cancellationToken);

    private Task<ControlPlaneApiResult<TResponse>> PostAsync<TRequest, TResponse>(
        string relativePath,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken) =>
        SendJsonAsync(HttpMethod.Post, relativePath, payload, requestTypeInfo, responseTypeInfo, cancellationToken);

    private Task<ControlPlaneApiResult<TResponse>> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativePath,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(payload, requestTypeInfo);
        return SendRawJsonAsync(method, relativePath, jsonBody, responseTypeInfo, cancellationToken);
    }

    private async Task<ControlPlaneApiResult<TResponse>> SendRawJsonAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        string jsonBody,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        var url = $"{_baseUrl}{relativePath}";
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, JsonMediaType)
        };

        if (!string.IsNullOrWhiteSpace(_actorHeader))
        {
            request.Headers.TryAddWithoutValidation(ControlPlaneHeaders.Actor, _actorHeader);
        }

        return await SendAndReadAsync(request, url, relativePath, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlPlaneApiResult<TResponse>> SendNoBodyAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        var url = $"{_baseUrl}{relativePath}";
        using var request = new HttpRequestMessage(method, url);

        if (!string.IsNullOrWhiteSpace(_actorHeader))
        {
            request.Headers.TryAddWithoutValidation(ControlPlaneHeaders.Actor, _actorHeader);
        }

        return await SendAndReadAsync(request, url, relativePath, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlPlaneApiResult<TResponse>> SendAndReadAsync<TResponse>(
        HttpRequestMessage request,
        string url,
        string relativePath,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return ControlPlaneApiResult<TResponse>.Fail(
                null,
                $"Unable to reach NightCodeForge server at '{_baseUrl}' ({ex.Message}). Run 'ncf server start' or check '--url'.");
        }
        catch (TaskCanceledException)
        {
            return ControlPlaneApiResult<TResponse>.Fail(
                null,
                $"Request to '{url}' timed out after {_httpClient.Timeout.TotalSeconds:0}s.");
        }

        return await ReadResponseAsync(response, relativePath, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ControlPlaneApiResult<TResponse>> SendLongOperationAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        string? jsonBody,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken,
        TimeSpan? timeoutOverride = null)
    {
        var url = $"{_baseUrl}{relativePath}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, JsonMediaType);
        }

        if (!string.IsNullOrWhiteSpace(_actorHeader))
        {
            request.Headers.TryAddWithoutValidation(ControlPlaneHeaders.Actor, _actorHeader);
        }

        var timeout = timeoutOverride ?? LongOperationTimeoutOverride;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var response = await _streamingHttpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            return await ReadResponseAsync(response, relativePath, responseTypeInfo, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            var effectiveTimeout = timeoutCts.IsCancellationRequested || _streamingHttpClient.Timeout == Timeout.InfiniteTimeSpan
                ? timeout
                : _streamingHttpClient.Timeout;
            var timeoutLabel = effectiveTimeout < TimeSpan.FromSeconds(1)
                ? $"{effectiveTimeout.TotalMilliseconds:0}ms"
                : $"{effectiveTimeout.TotalSeconds:0}s";
            return ControlPlaneApiResult<TResponse>.Fail(
                null,
                $"Request to '{url}' timed out after {timeoutLabel}.");
        }
        catch (HttpRequestException ex)
        {
            return ControlPlaneApiResult<TResponse>.Fail(
                null,
                $"Unable to reach NightCodeForge server at '{_baseUrl}' ({ex.Message}). Run 'ncf server start' or check '--url'.");
        }
    }

    private async Task<ControlPlaneApiResult<T>> ReadResponseAsync<T>(
        HttpResponseMessage response,
        string relativePath,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return BuildErrorResult<T>(response.StatusCode, body);
            }

            try
            {
                var dto = JsonSerializer.Deserialize(body, jsonTypeInfo);
                if (dto is null)
                {
                    return ControlPlaneApiResult<T>.Fail(response.StatusCode, $"Server returned an empty JSON payload for '{relativePath}'.");
                }

                return ControlPlaneApiResult<T>.Ok(dto, response.StatusCode);
            }
            catch (JsonException ex)
            {
                return ControlPlaneApiResult<T>.Fail(
                    response.StatusCode,
                    $"Failed to parse JSON response from '{relativePath}': {ex.Message}");
            }
        }
    }

    private async Task<ControlPlaneApiResult<T>> GetAsync<T>(
        string relativePath,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        var url = $"{_baseUrl}{relativePath}";
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return ControlPlaneApiResult<T>.Fail(
                null,
                $"Unable to reach NightCodeForge server at '{_baseUrl}' ({ex.Message}). Run 'ncf server start' or check '--url'.");
        }
        catch (TaskCanceledException)
        {
            return ControlPlaneApiResult<T>.Fail(
                null,
                $"Request to '{url}' timed out after {_httpClient.Timeout.TotalSeconds:0}s.");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return BuildErrorResult<T>(response.StatusCode, body);
            }

            try
            {
                var dto = JsonSerializer.Deserialize(body, jsonTypeInfo);
                if (dto is null)
                {
                    return ControlPlaneApiResult<T>.Fail(response.StatusCode, $"Server returned an empty JSON payload for '{relativePath}'.");
                }

                return ControlPlaneApiResult<T>.Ok(dto, response.StatusCode);
            }
            catch (JsonException ex)
            {
                return ControlPlaneApiResult<T>.Fail(
                    response.StatusCode,
                    $"Failed to parse JSON response from '{relativePath}': {ex.Message}");
            }
        }
    }

    private static ControlPlaneApiResult<T> BuildErrorResult<T>(HttpStatusCode statusCode, string body)
    {
        ControlPlaneErrorDto? parsedError = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                parsedError = JsonSerializer.Deserialize(body, ControlPlaneJsonContext.Default.ControlPlaneErrorDto);
            }
            catch (JsonException)
            {
                // Justification: Non-JSON error bodies (e.g., proxy HTML) fall back to HTTP status-code messaging below.
                parsedError = null;
            }
        }

        if (parsedError is not null && !string.IsNullOrWhiteSpace(parsedError.Error))
        {
            var fileSuffix = !string.IsNullOrWhiteSpace(parsedError.File) ? $" [file: {parsedError.File}]" : string.Empty;
            var detailsSuffix = !string.IsNullOrWhiteSpace(parsedError.Details) ? $" — {parsedError.Details}" : string.Empty;
            var message = statusCode == HttpStatusCode.Unauthorized
                ? $"Authentication failed (401 {parsedError.Code}): {parsedError.Error}. Check your API key or regenerate 'default-key.dat'."
                : $"{parsedError.Error}{fileSuffix}{detailsSuffix} ({(int)statusCode} {parsedError.Code})";
            return ControlPlaneApiResult<T>.Fail(statusCode, message, parsedError.Code, parsedError);
        }

        return statusCode switch
        {
            HttpStatusCode.Unauthorized => ControlPlaneApiResult<T>.Fail(
                statusCode,
                "Authentication failed (401 UNAUTHORIZED). Check your API key or start the server to refresh 'default-key.dat'.",
                ApiAuthErrorCodes.Unauthorized),
            HttpStatusCode.Forbidden => ControlPlaneApiResult<T>.Fail(
                statusCode,
                "Access denied (403 FORBIDDEN). Ensure your API key has the required scope ('api:read', 'api:tasks', 'api:admin', or 'api').",
                ApiAuthErrorCodes.Forbidden),
            _ => ControlPlaneApiResult<T>.Fail(
                statusCode,
                $"Server returned HTTP {(int)statusCode} {statusCode}.")
        };
    }

    // ---- Step 12.68D Triage & Ideation Methods ----

    public Task<ControlPlaneApiResult<StartTriageResponseDto>> StartTriageAsync(
        int workspaceId,
        StartTriageRequestDto request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"/api/v1/workspaces/{workspaceId}/triage",
            request,
            ControlPlaneJsonContext.Default.StartTriageRequestDto,
            ControlPlaneJsonContext.Default.StartTriageResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<TriageRunStatusDto>> GetTriageRunAsync(
        int runId,
        CancellationToken cancellationToken) =>
        GetAsync(
            $"/api/v1/triage/{runId}",
            ControlPlaneJsonContext.Default.TriageRunStatusDto,
            cancellationToken);

    public Task<ControlPlaneSseStreamResult> StreamTriageRunAsync(
        int runId,
        CancellationToken cancellationToken) =>
        OpenSseStreamAsync(HttpMethod.Get, $"/api/v1/triage/{runId}/stream", jsonBody: null, cancellationToken);

    public Task<ControlPlaneApiResult<TriageRunStatusDto>> CancelTriageRunAsync(
        int runId,
        CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Post,
            $"/api/v1/triage/{runId}/cancel",
            ControlPlaneJsonContext.Default.TriageRunStatusDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<IdeationSessionsResponseDto>> ListIdeationSessionsAsync(
        int workspaceId,
        int? taskId,
        CancellationToken cancellationToken)
    {
        var path = taskId.HasValue
            ? $"/api/v1/workspaces/{workspaceId}/ideation/sessions?taskId={taskId.Value}"
            : $"/api/v1/workspaces/{workspaceId}/ideation/sessions";
        return GetAsync(path, ControlPlaneJsonContext.Default.IdeationSessionsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<IdeationSessionDetailDto>> CreateIdeationSessionAsync(
        int workspaceId,
        CreateIdeationSessionRequestDto request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"/api/v1/workspaces/{workspaceId}/ideation/sessions",
            request,
            ControlPlaneJsonContext.Default.CreateIdeationSessionRequestDto,
            ControlPlaneJsonContext.Default.IdeationSessionDetailDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<IdeationSessionDetailDto>> GetIdeationSessionAsync(
        int sessionId,
        CancellationToken cancellationToken) =>
        GetAsync(
            $"/api/v1/ideation/sessions/{sessionId}",
            ControlPlaneJsonContext.Default.IdeationSessionDetailDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<DeleteIdeationSessionResponseDto>> DeleteIdeationSessionAsync(
        int sessionId,
        CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Delete,
            $"/api/v1/ideation/sessions/{sessionId}",
            ControlPlaneJsonContext.Default.DeleteIdeationSessionResponseDto,
            cancellationToken);

    public async Task<ControlPlaneApiResult<IdeationTurnResponseDto>> SendIdeationMessageJsonAsync(
        int sessionId,
        SendIdeationMessageRequestDto request,
        CancellationToken cancellationToken)
    {
        var relativePath = $"/api/v1/ideation/sessions/{sessionId}/messages";
        var url = $"{_baseUrl}{relativePath}";
        var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.SendIdeationMessageRequestDto);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, JsonMediaType)
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(JsonMediaType));
        if (!string.IsNullOrWhiteSpace(_actorHeader))
        {
            httpRequest.Headers.TryAddWithoutValidation(ControlPlaneHeaders.Actor, _actorHeader);
        }

        HttpResponseMessage response;
        try
        {
            response = await _streamingHttpClient.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return ControlPlaneApiResult<IdeationTurnResponseDto>.Fail(
                null,
                $"Unable to reach NightCodeForge server at '{_baseUrl}' ({ex.Message}). Run 'ncf server start' or check '--url'.");
        }

        return await ReadResponseAsync(
            response,
            relativePath,
            ControlPlaneJsonContext.Default.IdeationTurnResponseDto,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<ControlPlaneSseStreamResult> StreamIdeationMessageAsync(
        int sessionId,
        SendIdeationMessageRequestDto request,
        CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.SendIdeationMessageRequestDto);
        return OpenSseStreamAsync(
            HttpMethod.Post,
            $"/api/v1/ideation/sessions/{sessionId}/messages",
            jsonBody,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<AnswerQuestionResponseDto>> AnswerIdeationQuestionAsync(
        int sessionId,
        Guid questionGroupId,
        AnswerQuestionRequestDto request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"/api/v1/ideation/sessions/{sessionId}/questions/{questionGroupId}/answer",
            request,
            ControlPlaneJsonContext.Default.AnswerQuestionRequestDto,
            ControlPlaneJsonContext.Default.AnswerQuestionResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<CancelIdeationTurnResponseDto>> CancelIdeationTurnAsync(
        int sessionId,
        CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Post,
            $"/api/v1/ideation/sessions/{sessionId}/cancel",
            ControlPlaneJsonContext.Default.CancelIdeationTurnResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<AcceptProposalResponseDto>> AcceptIdeationProposalAsync(
        int sessionId,
        int proposalId,
        AcceptProposalRequestDto request,
        CancellationToken cancellationToken) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"/api/v1/ideation/sessions/{sessionId}/proposals/{proposalId}/accept",
            request,
            ControlPlaneJsonContext.Default.AcceptProposalRequestDto,
            ControlPlaneJsonContext.Default.AcceptProposalResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<RejectProposalResponseDto>> RejectIdeationProposalAsync(
        int sessionId,
        int proposalId,
        CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Post,
            $"/api/v1/ideation/sessions/{sessionId}/proposals/{proposalId}/reject",
            ControlPlaneJsonContext.Default.RejectProposalResponseDto,
            cancellationToken);

    // ---- Step 12.68E Overwatch Endpoints ----

    public Task<ControlPlaneApiResult<QueueSnapshotDto>> GetQueueAsync(CancellationToken cancellationToken) =>
        GetAsync("/api/v1/queue", ControlPlaneJsonContext.Default.QueueSnapshotDto, cancellationToken);

    public Task<ControlPlaneApiResult<PromoteUrgentResponseDto>> PromoteQueueUrgentAsync(int taskId, CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Post,
            $"/api/v1/queue/{taskId}/promote-urgent",
            ControlPlaneJsonContext.Default.PromoteUrgentResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<QueueReorderResponseDto>> ReorderQueueAsync(CancellationToken cancellationToken) =>
        SendNoBodyAsync(
            HttpMethod.Post,
            "/api/v1/queue/reorder",
            ControlPlaneJsonContext.Default.QueueReorderResponseDto,
            cancellationToken);

    public Task<ControlPlaneApiResult<LlmStatusDto>> GetLlmStatusAsync(CancellationToken cancellationToken) =>
        GetAsync("/api/v1/llm/status", ControlPlaneJsonContext.Default.LlmStatusDto, cancellationToken);

    public Task<ControlPlaneApiResult<LlmModelsResponseDto>> GetLlmModelsAsync(string? search, CancellationToken cancellationToken)
    {
        var path = string.IsNullOrWhiteSpace(search)
            ? "/api/v1/llm/models"
            : $"/api/v1/llm/models?search={Uri.EscapeDataString(search.Trim())}";
        return GetAsync(path, ControlPlaneJsonContext.Default.LlmModelsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<LlmPreloadResponseDto>> PreloadLlmModelAsync(
        LlmPreloadRequestDto request,
        CancellationToken cancellationToken)
    {
        var jsonBody = JsonSerializer.Serialize(request, ControlPlaneJsonContext.Default.LlmPreloadRequestDto);
        return SendLongOperationAsync(
            HttpMethod.Post,
            "/api/v1/llm/preload",
            jsonBody,
            ControlPlaneJsonContext.Default.LlmPreloadResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<BlockedEgressResponseDto>> GetBlockedEgressAsync(
        int? workspaceId,
        int? taskId,
        int? tail,
        CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (workspaceId.HasValue) query.Add($"workspaceId={workspaceId.Value}");
        if (taskId.HasValue) query.Add($"taskId={taskId.Value}");
        if (tail.HasValue) query.Add($"tail={tail.Value}");
        var path = query.Count == 0 ? "/api/v1/egress/blocked" : $"/api/v1/egress/blocked?{string.Join('&', query)}";
        return GetAsync(path, ControlPlaneJsonContext.Default.BlockedEgressResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<WorkflowsResponseDto>> GetWorkflowsAsync(int? workspaceId, CancellationToken cancellationToken)
    {
        var path = workspaceId.HasValue
            ? $"/api/v1/workflows?workspaceId={workspaceId.Value}"
            : "/api/v1/workflows";
        return GetAsync(path, ControlPlaneJsonContext.Default.WorkflowsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<WorkflowDto>> GetWorkflowByCodeAsync(string code, int? workspaceId, CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(code.Trim());
        var path = workspaceId.HasValue
            ? $"/api/v1/workflows/{encoded}?workspaceId={workspaceId.Value}"
            : $"/api/v1/workflows/{encoded}";
        return GetAsync(path, ControlPlaneJsonContext.Default.WorkflowDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<TaskFrictionDigestDto>> GetTaskFrictionAsync(int taskId, CancellationToken cancellationToken) =>
        GetAsync($"/api/v1/tasks/{taskId}/friction", ControlPlaneJsonContext.Default.TaskFrictionDigestDto, cancellationToken);

    public Task<ControlPlaneApiResult<MetricsSummaryDto>> GetMetricsSummaryAsync(int? workspaceId, int? days, CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (workspaceId.HasValue) query.Add($"workspaceId={workspaceId.Value}");
        if (days.HasValue) query.Add($"days={days.Value}");
        var path = query.Count == 0 ? "/api/v1/metrics/summary" : $"/api/v1/metrics/summary?{string.Join('&', query)}";
        return GetAsync(path, ControlPlaneJsonContext.Default.MetricsSummaryDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<OverwatchLogsResponseDto>> GetLogsAsync(
        string? source,
        string? level,
        int? tail,
        CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(source)) query.Add($"source={Uri.EscapeDataString(source.Trim())}");
        if (!string.IsNullOrWhiteSpace(level)) query.Add($"level={Uri.EscapeDataString(level.Trim())}");
        if (tail.HasValue) query.Add($"tail={tail.Value}");
        var path = query.Count == 0 ? "/api/v1/logs" : $"/api/v1/logs?{string.Join('&', query)}";
        return GetAsync(path, ControlPlaneJsonContext.Default.OverwatchLogsResponseDto, cancellationToken);
    }

    public Task<ControlPlaneSseStreamResult> StreamEventsAsync(
        int? workspaceId,
        string? events,
        CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (workspaceId.HasValue) query.Add($"workspaceId={workspaceId.Value}");
        if (!string.IsNullOrWhiteSpace(events)) query.Add($"events={Uri.EscapeDataString(events.Trim())}");
        var path = query.Count == 0 ? "/api/v1/events/stream" : $"/api/v1/events/stream?{string.Join('&', query)}";
        return OpenSseStreamAsync(HttpMethod.Get, path, jsonBody: null, cancellationToken);
    }

    public Task<ControlPlaneApiResult<SandboxActionResponseDto>> UpsertSandboxEnvAsync(
        int? workspaceId,
        SandboxEnvUpsertRequestDto request,
        CancellationToken cancellationToken)
    {
        var path = workspaceId.HasValue
            ? $"/api/v1/workspaces/{workspaceId.Value}/settings/sandbox/env"
            : "/api/v1/settings/sandbox/env";
        return SendJsonAsync(
            HttpMethod.Post,
            path,
            request,
            ControlPlaneJsonContext.Default.SandboxEnvUpsertRequestDto,
            ControlPlaneJsonContext.Default.SandboxActionResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<SandboxActionResponseDto>> DeleteSandboxEnvAsync(
        int? workspaceId,
        string name,
        CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(name.Trim());
        var path = workspaceId.HasValue
            ? $"/api/v1/workspaces/{workspaceId.Value}/settings/sandbox/env/{encoded}"
            : $"/api/v1/settings/sandbox/env/{encoded}";
        return SendNoBodyAsync(HttpMethod.Delete, path, ControlPlaneJsonContext.Default.SandboxActionResponseDto, cancellationToken);
    }

    public Task<ControlPlaneApiResult<SandboxActionResponseDto>> AddSandboxRefAsync(
        int? workspaceId,
        SandboxRefAddRequestDto request,
        CancellationToken cancellationToken)
    {
        var path = workspaceId.HasValue
            ? $"/api/v1/workspaces/{workspaceId.Value}/settings/sandbox/refs"
            : "/api/v1/settings/sandbox/refs";
        return SendJsonAsync(
            HttpMethod.Post,
            path,
            request,
            ControlPlaneJsonContext.Default.SandboxRefAddRequestDto,
            ControlPlaneJsonContext.Default.SandboxActionResponseDto,
            cancellationToken);
    }

    public Task<ControlPlaneApiResult<SandboxActionResponseDto>> RemoveSandboxRefAsync(
        int? workspaceId,
        string alias,
        CancellationToken cancellationToken)
    {
        var encoded = Uri.EscapeDataString(alias.Trim());
        var path = workspaceId.HasValue
            ? $"/api/v1/workspaces/{workspaceId.Value}/settings/sandbox/refs/{encoded}"
            : $"/api/v1/settings/sandbox/refs/{encoded}";
        return SendNoBodyAsync(HttpMethod.Delete, path, ControlPlaneJsonContext.Default.SandboxActionResponseDto, cancellationToken);
    }

    private async Task<ControlPlaneSseStreamResult> OpenSseStreamAsync(
        HttpMethod method,
        string relativePath,
        string? jsonBody,
        CancellationToken cancellationToken)
    {
        var url = $"{_baseUrl}{relativePath}";
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (jsonBody != null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, JsonMediaType);
        }
        if (!string.IsNullOrWhiteSpace(_actorHeader))
        {
            request.Headers.TryAddWithoutValidation(ControlPlaneHeaders.Actor, _actorHeader);
        }

        HttpResponseMessage response;
        try
        {
            response = await _streamingHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return ControlPlaneSseStreamResult.Fail(
                null,
                $"Unable to reach NightCodeForge server at '{_baseUrl}' ({ex.Message}). Run 'ncf server start' or check '--url'.");
        }

        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var err = BuildErrorResult<object>(response.StatusCode, body);
                return ControlPlaneSseStreamResult.Fail(response.StatusCode, err.ErrorMessage ?? $"HTTP {(int)response.StatusCode}", err.ErrorCode);
            }
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return ControlPlaneSseStreamResult.Ok(response, stream);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
        if (_ownsStreamingHttpClient && !ReferenceEquals(_streamingHttpClient, _httpClient))
        {
            _streamingHttpClient.Dispose();
        }
    }
}
