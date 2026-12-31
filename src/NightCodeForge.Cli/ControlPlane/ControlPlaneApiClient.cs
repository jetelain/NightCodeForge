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
/// Strictly HTTP-only client for the <c>/api/v1/*</c> local control-plane API,
/// using <see cref="ControlPlaneJsonContext"/> source generation.
/// </summary>
public sealed class ControlPlaneApiClient : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string? _actorHeader;

    public ControlPlaneApiClient(string baseUrl, string apiKey)
        : this(new HttpClient(), baseUrl, apiKey, ownsHttpClient: true, DefaultTimeout, actorHeader: null)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, string? actorHeader)
        : this(new HttpClient(), baseUrl, apiKey, ownsHttpClient: true, DefaultTimeout, actorHeader)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            DefaultTimeout,
            actorHeader: null)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler, string? actorHeader)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            DefaultTimeout,
            actorHeader)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler, TimeSpan timeout)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            timeout,
            actorHeader: null)
    {
    }

    public ControlPlaneApiClient(HttpClient httpClient, string baseUrl, string apiKey)
        : this(httpClient, baseUrl, apiKey, ownsHttpClient: false, httpClient?.Timeout ?? DefaultTimeout, actorHeader: null)
    {
    }

    private ControlPlaneApiClient(HttpClient httpClient, string baseUrl, string apiKey, bool ownsHttpClient, TimeSpan timeout, string? actorHeader)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        _baseUrl = baseUrl.Trim().TrimEnd('/');
        _ownsHttpClient = ownsHttpClient;
        _actorHeader = string.IsNullOrWhiteSpace(actorHeader) ? null : actorHeader.Trim();
        if (_ownsHttpClient)
        {
            _httpClient.Timeout = timeout;
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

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
        return GetAsync(path, ControlPlaneJsonContext.Default.DoctorResponseDto, cancellationToken);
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

    public Task<ControlPlaneApiResult<TaskMutationResponseDto>> RetryStageAsync(int taskId, RetryStageRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            $"/api/v1/tasks/{taskId}/retry-stage",
            request,
            ControlPlaneJsonContext.Default.RetryStageRequestDto,
            ControlPlaneJsonContext.Default.TaskMutationResponseDto,
            cancellationToken);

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

    public Task<ControlPlaneApiResult<RecreateContainerResponseDto>> RecreateContainerAsync(RecreateContainerRequestDto request, CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/remediation/recreate-container",
            request,
            ControlPlaneJsonContext.Default.RecreateContainerRequestDto,
            ControlPlaneJsonContext.Default.RecreateContainerResponseDto,
            cancellationToken);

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
        CancellationToken cancellationToken) =>
        PostAsync(
            "/api/v1/workspaces",
            request,
            ControlPlaneJsonContext.Default.CreateWorkspaceRequestDto,
            ControlPlaneJsonContext.Default.WorkspaceDetailDto,
            cancellationToken);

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
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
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

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
