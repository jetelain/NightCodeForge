using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR.Client;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Showcase;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Client-side connection manager for the <see cref="NightCodeForge.Infrastructure.Hubs.OrchestratorHub"/>.
/// Encapsulates connection lifecycle, exponential auto-reconnect, and typed C# event delegates for Blazor components.
/// </summary>
public class OrchestratorHubClientConnection : IAsyncDisposable
{
    private readonly NavigationManager _navigationManager;
    private readonly Microsoft.Extensions.Logging.ILogger<OrchestratorHubClientConnection> _logger;
    private readonly WorkerStateService _workerStateService;
    private const string RefuseLoopbackFallbackSuffix =
        "Refusing to fall back to the browser navigation origin to avoid sending default-key.dat off-loopback.";

    private readonly IServer _server;
    private readonly IApiKeyStore _apiKeyStore;
    private readonly IShowcaseOverlayProvider _showcaseOverlayProvider;
    private readonly HashSet<int> _activeTaskGroups = new();
    private readonly object _taskGroupsLock = new();
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private HubConnection? _hubConnection;

    public HubConnection? HubConnection => _hubConnection;
    public HubConnectionState State => _hubConnection?.State ?? HubConnectionState.Disconnected;
    public IReadOnlyCollection<int> ActiveTaskGroups
    {
        get
        {
            lock (_taskGroupsLock)
            {
                return _activeTaskGroups.ToList();
            }
        }
    }

    public event Action<int, string, bool>? OnTokenDeltaReceived;
    public event Action<int, string, string, string, int?>? OnToolExecutionReceived;
    public event Action<int, string, string>? OnGitProgressReceived;
    public event Action<string, int?, string?, string>? OnWorkerStatusReceived;
    public event Action<int, string, string, string>? OnStageTransitionReceived;
    public event Action<int, string, bool, string>? OnDeterministicGateResultReceived;
    public event Action<int, string>? OnHostDirtyAlertReceived;
    public event Action<int, string, string, string, DateTime>? OnExecutionLogReceived;
    public event Action<int, string, string>? OnBacklogMutationReceived;

    /// <summary>Agent memory file changed: (workspaceId, taskId, stageId, memoryScope, relativePath, changeKind, summary).</summary>
    public event Action<int, int?, string, string, string, string, string>? OnMemoryUpdatedReceived;
    public event Action<int, string, string, string, int, DateTime>? OnOptimizationActionReceived;
    public event Action<NightCodeForge.Core.Workflow.LlmCallRecord>? OnLlmCallStarted;
    public event Action<string, int, double, double, int>? OnLlmCallProgress;
    public event Action<NightCodeForge.Core.Workflow.LlmCallRecord>? OnLlmCallCompleted;
    public event Action<NightCodeForge.Core.Workflow.ShellCommandRecord>? OnShellCommandStarted;
    public event Action<string, string, bool>? OnShellCommandOutput;
    public event Action<NightCodeForge.Core.Workflow.ShellCommandRecord>? OnShellCommandCompleted;
    public event Action<bool, string?, string?>? OnOperationsStatusChanged;
    public event Action<NightCodeForge.Core.Workflow.ActiveTaskSummary?>? OnActiveTaskReceived;
    public event Action<int, int>? OnPendingCountsReceived;
    public event Action<EgressBlockedEvent>? OnEgressBlockedReceived;
    public event Action<HubConnectionState>? OnConnectionStateChanged;

    public OrchestratorHubClientConnection(
        NavigationManager navigationManager,
        Microsoft.Extensions.Logging.ILogger<OrchestratorHubClientConnection> logger,
        WorkerStateService workerStateService,
        IServer server,
        IApiKeyStore apiKeyStore,
        IShowcaseOverlayProvider showcaseOverlayProvider)
    {
        _navigationManager = navigationManager ?? throw new ArgumentNullException(nameof(navigationManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _workerStateService = workerStateService ?? throw new ArgumentNullException(nameof(workerStateService));
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _apiKeyStore = apiKeyStore ?? throw new ArgumentNullException(nameof(apiKeyStore));
        _showcaseOverlayProvider = showcaseOverlayProvider ?? throw new ArgumentNullException(nameof(showcaseOverlayProvider));
    }

    public virtual async Task StartAsync()
    {
        await _connectionGate.WaitAsync();
        try
        {
            if (_hubConnection != null)
            {
                if (_hubConnection.State == HubConnectionState.Connected)
                {
                    await RejoinActiveTaskGroupsAsync();
                    return;
                }

                if (_hubConnection.State == HubConnectionState.Connecting || _hubConnection.State == HubConnectionState.Reconnecting)
                {
                    var waited = 0;
                    while ((_hubConnection.State == HubConnectionState.Connecting || _hubConnection.State == HubConnectionState.Reconnecting) && waited < 3000)
                    {
                        await Task.Delay(100);
                        waited += 100;
                    }

                    if (_hubConnection.State == HubConnectionState.Connected)
                    {
                        await RejoinActiveTaskGroupsAsync();
                        return;
                    }

                    if (_hubConnection.State == HubConnectionState.Connecting || _hubConnection.State == HubConnectionState.Reconnecting)
                    {
                        return;
                    }
                }
            }

            if (_hubConnection == null)
            {
                var hubUri = ResolveLocalHubUri();

                _hubConnection = new HubConnectionBuilder()
                    .WithUrl(hubUri, options =>
                    {
                        if (!_showcaseOverlayProvider.IsShowcaseEnabled)
                        {
                            options.AccessTokenProvider = () => Task.FromResult<string?>(_apiKeyStore.GetDefaultKey());
                        }
                    })
                    .WithAutomaticReconnect(new[]
                    {
                        TimeSpan.Zero,
                        TimeSpan.FromSeconds(2),
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromSeconds(10)
                    })
                    .Build();

                RegisterHandlers(_hubConnection);

                _hubConnection.Reconnecting += _ =>
                {
                    OnConnectionStateChanged?.Invoke(HubConnectionState.Reconnecting);
                    return Task.CompletedTask;
                };

                _hubConnection.Reconnected += async _ =>
                {
                    OnConnectionStateChanged?.Invoke(HubConnectionState.Connected);
                    await RejoinActiveTaskGroupsAsync();
                };

                _hubConnection.Closed += _ =>
                {
                    OnConnectionStateChanged?.Invoke(HubConnectionState.Disconnected);
                    return Task.CompletedTask;
                };
            }

            await _hubConnection.StartAsync();
            OnConnectionStateChanged?.Invoke(HubConnectionState.Connected);
            await RejoinActiveTaskGroupsAsync();
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async Task JoinTaskGroupAsync(int taskId)
    {
        if (taskId <= 0) return;

        lock (_taskGroupsLock)
        {
            _activeTaskGroups.Add(taskId);
        }

        if (_hubConnection == null || _hubConnection.State != HubConnectionState.Connected)
        {
            try
            {
                await StartAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to start hub connection when joining task group {TaskId}.", taskId);
            }
        }

        if (_hubConnection?.State == HubConnectionState.Connected)
        {
            try
            {
                await _hubConnection.InvokeAsync("JoinTaskGroup", taskId);
            }
            catch (Exception ex)
            {
                // Silently avoid breaking caller if hub connection is in flight; reconnect handler will catch it
                _logger.LogDebug(ex, "Failed to join task group {TaskId}; will retry on reconnect.", taskId);
            }
        }
    }

    public async Task LeaveTaskGroupAsync(int taskId)
    {
        if (taskId <= 0) return;

        lock (_taskGroupsLock)
        {
            _activeTaskGroups.Remove(taskId);
        }

        if (_hubConnection?.State == HubConnectionState.Connected)
        {
            try
            {
                await _hubConnection.InvokeAsync("LeaveTaskGroup", taskId);
            }
            catch (Exception ex)
            {
                // Best-effort cleanup
                _logger.LogDebug(ex, "Failed to leave task group {TaskId}", taskId);
            }
        }
    }

    private async Task RejoinActiveTaskGroupsAsync()
    {
        if (_hubConnection?.State != HubConnectionState.Connected) return;

        int[] groups;
        lock (_taskGroupsLock)
        {
            groups = _activeTaskGroups.ToArray();
        }

        foreach (var taskId in groups)
        {
            try
            {
                await _hubConnection.InvokeAsync("JoinTaskGroup", taskId);
            }
            catch (Exception ex)
            {
                // Non-fatal if one group join fails during batch reconnection
                _logger.LogDebug(ex, "Failed to rejoin task group {TaskId} on reconnect.", taskId);
            }
        }
    }

    public void RegisterHandlers(HubConnection hub)
    {
        hub.On<int, string, bool>("ReceiveTokenDelta", TriggerTokenDelta);
        hub.On<int, string, string, string, int?>("ReceiveToolExecution", TriggerToolExecution);
        hub.On<int, string, string>("ReceiveGitProgress", TriggerGitProgress);
        hub.On<string, int?, string?, string>("ReceiveWorkerStatus", TriggerWorkerStatus);
        hub.On<int, string, string, string>("ReceiveStageTransition", TriggerStageTransition);
        hub.On<int, string, bool, string>("ReceiveDeterministicGateResult", TriggerDeterministicGateResult);
        hub.On<int, string>("ReceiveHostDirtyAlert", TriggerHostDirtyAlert);
        hub.On<int, string, string, string, DateTime>("ReceiveExecutionLog", TriggerExecutionLog);
        hub.On<int, string, string>("ReceiveBacklogMutation", TriggerBacklogMutation);
        hub.On<int, int?, string, string, string, string, string>("ReceiveMemoryUpdated", TriggerMemoryUpdated);
        hub.On<int, string, string, string, int, DateTime>("ReceiveOptimizationAction", TriggerOptimizationAction);
        hub.On<NightCodeForge.Core.Workflow.LlmCallRecord>("ReceiveLlmCallStarted", TriggerLlmCallStarted);
        hub.On<string, int, double, double, int>("ReceiveLlmCallProgress", TriggerLlmCallProgress);
        hub.On<NightCodeForge.Core.Workflow.LlmCallRecord>("ReceiveLlmCallCompleted", TriggerLlmCallCompleted);
        hub.On<NightCodeForge.Core.Workflow.ShellCommandRecord>("ReceiveShellCommandStarted", TriggerShellCommandStarted);
        hub.On<string, string, bool>("ReceiveShellCommandOutput", TriggerShellCommandOutput);
        hub.On<NightCodeForge.Core.Workflow.ShellCommandRecord>("ReceiveShellCommandCompleted", TriggerShellCommandCompleted);
        hub.On<bool, string?, string?>("ReceiveOperationsStatusChanged", TriggerOperationsStatusChanged);
        hub.On<NightCodeForge.Core.Workflow.ActiveTaskSummary?>("ReceiveActiveTask", TriggerActiveTask);
        hub.On<int, int>("ReceivePendingCounts", TriggerPendingCounts);
        hub.On<EgressBlockedEvent>("ReceiveEgressBlocked", TriggerEgressBlocked);
    }

    public void TriggerEgressBlocked(EgressBlockedEvent blockedEvent) =>
        OnEgressBlockedReceived?.Invoke(blockedEvent);

    public void TriggerPendingCounts(int pendingQuestionCount, int pendingReviewCount)
    {
        _workerStateService.UpdatePendingCounts(pendingQuestionCount, pendingReviewCount);
        OnPendingCountsReceived?.Invoke(pendingQuestionCount, pendingReviewCount);
    }

    public void TriggerActiveTask(NightCodeForge.Core.Workflow.ActiveTaskSummary? activeTask)
    {
        if (activeTask != null)
        {
            _workerStateService.HandleWorkerStatus(WorkerStatusConstants.Running, activeTask.TaskId, activeTask.CurrentStageId, activeTask.HardwareTarget, activeTask.TaskTitle);
        }
        else
        {
            if (_workerStateService.Current.Status == WorkerExecutionStatus.Running)
            {
                _workerStateService.HandleWorkerStatus(WorkerStatusConstants.Idle, null, null, "Local GPU");
            }
        }
        OnActiveTaskReceived?.Invoke(activeTask);
    }

    public void TriggerTokenDelta(int taskId, string token, bool isThinking) =>
        OnTokenDeltaReceived?.Invoke(taskId, token, isThinking);

    public void TriggerToolExecution(int taskId, string toolName, string arguments, string status, int? durationMs) =>
        OnToolExecutionReceived?.Invoke(taskId, toolName, arguments, status, durationMs);

    public void TriggerGitProgress(int taskId, string operation, string message) =>
        OnGitProgressReceived?.Invoke(taskId, operation, message);

    public void TriggerWorkerStatus(string status, int? activeTaskId, string? stageId, string hardwareTarget)
    {
        _workerStateService.HandleWorkerStatus(status, activeTaskId, stageId, hardwareTarget);
        OnWorkerStatusReceived?.Invoke(status, activeTaskId, stageId, hardwareTarget);
    }

    public void TriggerStageTransition(int taskId, string stageId, string stageKind, string status) =>
        OnStageTransitionReceived?.Invoke(taskId, stageId, stageKind, status);

    public void TriggerDeterministicGateResult(int taskId, string gateName, bool passed, string metricsSummary) =>
        OnDeterministicGateResultReceived?.Invoke(taskId, gateName, passed, metricsSummary);

    public void TriggerHostDirtyAlert(int taskId, string branchName) =>
        OnHostDirtyAlertReceived?.Invoke(taskId, branchName);

    public void TriggerExecutionLog(int taskId, string stageId, string level, string message, DateTime timestamp) =>
        OnExecutionLogReceived?.Invoke(taskId, stageId, level, message, timestamp);

    public void TriggerBacklogMutation(int taskId, string toolName, string message) =>
        OnBacklogMutationReceived?.Invoke(taskId, toolName, message);

    public void TriggerMemoryUpdated(int workspaceId, int? taskId, string stageId, string memoryScope, string relativePath, string changeKind, string summary) =>
        OnMemoryUpdatedReceived?.Invoke(workspaceId, taskId, stageId, memoryScope, relativePath, changeKind, summary);

    public void TriggerOptimizationAction(int taskId, string stageId, string actionType, string description, int tokensOrBytesSaved, DateTime timestamp) =>
        OnOptimizationActionReceived?.Invoke(taskId, stageId, actionType, description, tokensOrBytesSaved, timestamp);

    public void TriggerLlmCallStarted(NightCodeForge.Core.Workflow.LlmCallRecord call) =>
        OnLlmCallStarted?.Invoke(call);

    public void TriggerLlmCallProgress(string callId, int tokens, double durationMs, double tps, int reasoningTokens = 0) =>
        OnLlmCallProgress?.Invoke(callId, tokens, durationMs, tps, reasoningTokens);

    public void TriggerLlmCallCompleted(NightCodeForge.Core.Workflow.LlmCallRecord call) =>
        OnLlmCallCompleted?.Invoke(call);

    public void TriggerShellCommandStarted(NightCodeForge.Core.Workflow.ShellCommandRecord command) =>
        OnShellCommandStarted?.Invoke(command);

    public void TriggerShellCommandOutput(string commandId, string chunk, bool isError) =>
        OnShellCommandOutput?.Invoke(commandId, chunk, isError);

    public void TriggerShellCommandCompleted(NightCodeForge.Core.Workflow.ShellCommandRecord command) =>
        OnShellCommandCompleted?.Invoke(command);

    public void TriggerConnectionStateChanged(HubConnectionState state) =>
        OnConnectionStateChanged?.Invoke(state);

    public void TriggerOperationsStatusChanged(bool isPaused, string? reclaimStatus, string? lastReclaimError) =>
        OnOperationsStatusChanged?.Invoke(isPaused, reclaimStatus, lastReclaimError);

    internal Uri ResolveLocalHubUri()
    {
        var addresses = _server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is null || addresses.Count == 0)
        {
            throw new InvalidOperationException(
                "Unable to resolve a local loopback Kestrel address for OrchestratorHub (no bound server addresses available). " +
                RefuseLoopbackFallbackSuffix);
        }

        Uri? httpCandidate = null;
        Uri? httpsCandidate = null;

        foreach (var raw in addresses.SelectMany(static a => a.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            if (!TryNormalizeLoopbackHubUri(raw, out var candidate) || candidate is null)
            {
                continue;
            }

            if (string.Equals(candidate.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                httpCandidate ??= candidate;
            }
            else if (string.Equals(candidate.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                httpsCandidate ??= candidate;
            }
        }

        return httpCandidate
            ?? httpsCandidate
            ?? throw new InvalidOperationException(
                "Unable to resolve a local loopback Kestrel address for OrchestratorHub from bound server addresses. " +
                RefuseLoopbackFallbackSuffix);
    }

    private static bool TryNormalizeLoopbackHubUri(string rawAddress, out Uri? hubUri)
    {
        hubUri = null;
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return false;
        }

        var trimmed = rawAddress.Trim();
        var isIpv6Wildcard = trimmed.Contains("://[", StringComparison.Ordinal) &&
            (trimmed.Contains("://[::]:", StringComparison.Ordinal) ||
             trimmed.Contains("://[0:0:0:0:0:0:0:0]:", StringComparison.Ordinal));

        var normalizedForParse = trimmed
            .Replace("://+:", "://127.0.0.1:", StringComparison.Ordinal)
            .Replace("://*:", "://127.0.0.1:", StringComparison.Ordinal)
            .Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.Ordinal)
            .Replace("://[::]:", "://[::1]:", StringComparison.Ordinal)
            .Replace("://[0:0:0:0:0:0:0:0]:", "://[::1]:", StringComparison.Ordinal);

        if (!Uri.TryCreate(normalizedForParse, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.Port <= 0)
        {
            return false;
        }

        string loopbackHost;
        var parsedHost = uri.Host.Trim('[', ']');
        if (isIpv6Wildcard)
        {
            loopbackHost = $"[{SecurityOptions.LoopbackIpv6Address}]";
        }
        else if (string.Equals(parsedHost, SecurityOptions.LoopbackHostName, StringComparison.OrdinalIgnoreCase))
        {
            loopbackHost = SecurityOptions.LoopbackHostName;
        }
        else if (IPAddress.TryParse(parsedHost, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            loopbackHost = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? $"[{SecurityOptions.LoopbackIpv6Address}]"
                : SecurityOptions.LoopbackIpv4Address;
        }
        else
        {
            loopbackHost = SecurityOptions.LoopbackIpv4Address;
        }

        hubUri = new Uri($"{uri.Scheme}://{loopbackHost}:{uri.Port}{NightCodeForge.Infrastructure.Hubs.OrchestratorHub.HubUrl}");
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_hubConnection != null)
        {
            await _hubConnection.DisposeAsync();
        }
        _connectionGate.Dispose();
    }
}
