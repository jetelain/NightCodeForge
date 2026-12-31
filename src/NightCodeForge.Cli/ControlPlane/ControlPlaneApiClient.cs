using System.Net;
using System.Net.Http.Headers;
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
    string? ErrorCode)
{
    public static ControlPlaneApiResult<T> Ok(T value, HttpStatusCode statusCode) =>
        new(true, value, statusCode, null, null);

    public static ControlPlaneApiResult<T> Fail(HttpStatusCode? statusCode, string message, string? code = null) =>
        new(false, default, statusCode, message, code);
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

    public ControlPlaneApiClient(string baseUrl, string apiKey)
        : this(new HttpClient(), baseUrl, apiKey, ownsHttpClient: true, DefaultTimeout)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            DefaultTimeout)
    {
    }

    public ControlPlaneApiClient(string baseUrl, string apiKey, HttpMessageHandler innerHandler, TimeSpan timeout)
        : this(
            new HttpClient(innerHandler ?? throw new ArgumentNullException(nameof(innerHandler)), disposeHandler: false),
            baseUrl,
            apiKey,
            ownsHttpClient: true,
            timeout)
    {
    }

    public ControlPlaneApiClient(HttpClient httpClient, string baseUrl, string apiKey)
        : this(httpClient, baseUrl, apiKey, ownsHttpClient: false, httpClient?.Timeout ?? DefaultTimeout)
    {
    }

    private ControlPlaneApiClient(HttpClient httpClient, string baseUrl, string apiKey, bool ownsHttpClient, TimeSpan timeout)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        _baseUrl = baseUrl.Trim().TrimEnd('/');
        _ownsHttpClient = ownsHttpClient;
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
            var message = statusCode == HttpStatusCode.Unauthorized
                ? $"Authentication failed (401 {parsedError.Code}): {parsedError.Error}. Check your API key or regenerate 'default-key.dat'."
                : $"{parsedError.Error} ({(int)statusCode} {parsedError.Code})";
            return ControlPlaneApiResult<T>.Fail(statusCode, message, parsedError.Code);
        }

        return statusCode switch
        {
            HttpStatusCode.Unauthorized => ControlPlaneApiResult<T>.Fail(
                statusCode,
                "Authentication failed (401 UNAUTHORIZED). Check your API key or start the server to refresh 'default-key.dat'.",
                ApiAuthErrorCodes.Unauthorized),
            HttpStatusCode.Forbidden => ControlPlaneApiResult<T>.Fail(
                statusCode,
                "Access denied (403 FORBIDDEN). Ensure your API key has the 'api:read' or 'api' scope.",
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
