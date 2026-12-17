using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Infrastructure.Inference;

public class OllamaModelPreloadService : ILlmModelPreloadService
{
    private const string LocalGpuTarget = "Local GPU";
    private const string DefaultStageId = "preload";
    private const int KeepAliveIndefinite = -1;
    private const string ErrorJsonPropertyName = "error";
    private const int MaxErrorDetailLength = 256;
    private const int MaxErrorBodyChars = 8192;
    private const int StreamReaderBufferSize = 1024;
    private const string TruncationSuffix = "...";

    private readonly HttpClient _httpClient;
    private readonly IOperationsControlService _operationsControlService;
    private readonly IAgentActivityStreamer _streamer;
    private readonly IOperationsTelemetryService _telemetryService;
    private readonly IOptionsMonitor<LlmEndpointOptions> _options;
    private readonly ILogger<OllamaModelPreloadService> _logger;

    public OllamaModelPreloadService(
        HttpClient httpClient,
        IOperationsControlService operationsControlService,
        IAgentActivityStreamer streamer,
        IOperationsTelemetryService telemetryService,
        IOptionsMonitor<LlmEndpointOptions> options,
        ILogger<OllamaModelPreloadService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _operationsControlService = operationsControlService ?? throw new ArgumentNullException(nameof(operationsControlService));
        _streamer = streamer ?? throw new ArgumentNullException(nameof(streamer));
        _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        LlmEndpointHttpClient.Configure(httpClient, options);
    }

    public async Task<ModelPreloadResult> PreloadModelAsync(
        string modelName,
        ModelPreloadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return new ModelPreloadResult(false, modelName ?? string.Empty, Reason: "Model name cannot be empty.");
        }

        if (_operationsControlService.IsPaused)
        {
            _logger.LogWarning("Rejecting JIT model preload for '{ModelName}' because global operations are paused.", modelName);
            throw new OperationsPausedException($"Cannot preload model '{modelName}' while global operations are paused.");
        }

        var (keepAlivePayload, keepAliveDisplay, effectiveKeepAliveSeconds) = ResolveKeepAlive(options?.KeepAliveSeconds);

        _telemetryService.RecordModelPreload(new ModelPreloadTelemetryRecord(
            Model: modelName,
            SelectedTarget: LocalGpuTarget,
            Success: false,
            NumCtx: options?.ContextIntentTokens,
            KeepAliveSeconds: effectiveKeepAliveSeconds,
            DurationMs: null,
            Reason: "JIT model preload initiated.",
            Timestamp: DateTime.UtcNow,
            IsActive: true));

        var sw = Stopwatch.StartNew();
        try
        {
            _logger.LogInformation("Triggering JIT model preload for '{ModelName}' with keep_alive={KeepAlive}", modelName, keepAliveDisplay);
            var payload = new OllamaGeneratePreloadRequest
            {
                Model = modelName,
                KeepAlive = keepAlivePayload,
                Options = options?.ContextIntentTokens is > 0
                    ? new OllamaGeneratePreloadOptions { NumCtx = options.ContextIntentTokens.Value }
                    : null
            };
            var requestUri = LlmEndpointHttpClient.BuildRequestUri(_options, _httpClient, OllamaApiPaths.Generate);
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = JsonContent.Create(payload)
            };
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            var isSuccess = response.IsSuccessStatusCode;
            string reason;
            if (isSuccess)
            {
                await DrainSuccessBodyAsync(response, cancellationToken);
                sw.Stop();
                reason = "Model preloaded successfully";
            }
            else
            {
                sw.Stop();
                reason = await BuildFailureReasonAsync(response, cancellationToken);
            }

            var result = new ModelPreloadResult(
                Success: isSuccess,
                Model: modelName,
                SelectedTarget: LocalGpuTarget,
                KeepAliveSeconds: effectiveKeepAliveSeconds,
                ContextIntentTokens: options?.ContextIntentTokens,
                LoadAccepted: isSuccess,
                PreloadDurationMs: sw.ElapsedMilliseconds,
                Reason: reason);

            if (isSuccess)
            {
                var noticeMsg = $"JIT Model Preload: '{modelName}' resident on node '{LocalGpuTarget}' (keep-alive: {keepAliveDisplay}, {sw.ElapsedMilliseconds.ToString("N0", CultureInfo.InvariantCulture)} ms)";
                _logger.LogInformation("{PreloadNotice}", noticeMsg);

                _telemetryService.RecordModelPreload(new ModelPreloadTelemetryRecord(
                    Model: modelName,
                    SelectedTarget: LocalGpuTarget,
                    Success: true,
                    NumCtx: options?.ContextIntentTokens,
                    KeepAliveSeconds: effectiveKeepAliveSeconds,
                    DurationMs: sw.ElapsedMilliseconds,
                    Reason: result.Reason,
                    Timestamp: DateTime.UtcNow,
                    IsActive: false));

                try
                {
                    await _streamer.BroadcastAsync(new AgentActivityEvent(
                        SessionId: Guid.NewGuid().ToString("N"),
                        TaskId: options?.TaskId ?? 0,
                        StageId: options?.StageId ?? DefaultStageId,
                        Kind: AgentActivityKind.OptimizationAction,
                        Content: noticeMsg,
                        Timestamp: DateTime.UtcNow,
                        Metadata: new Dictionary<string, object?>
                        {
                            [AgentActivityMetadataKeys.ActionType] = AgentActivityMetadataKeys.ActionTypeJitModelPreload,
                            [AgentActivityMetadataKeys.Model] = modelName,
                            [AgentActivityMetadataKeys.SelectedTarget] = LocalGpuTarget,
                            [AgentActivityMetadataKeys.KeepAlive] = keepAliveDisplay,
                            [AgentActivityMetadataKeys.DurationMs] = sw.ElapsedMilliseconds
                        }), cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to broadcast standalone JIT preload success event.");
                }
            }
            else
            {
                var warningMsg = $"JIT Model Preload Warning: '{modelName}' failed ({result.Reason}).";
                _logger.LogWarning("{PreloadWarning}", warningMsg);

                _telemetryService.RecordModelPreload(new ModelPreloadTelemetryRecord(
                    Model: modelName,
                    SelectedTarget: LocalGpuTarget,
                    Success: false,
                    NumCtx: options?.ContextIntentTokens,
                    KeepAliveSeconds: effectiveKeepAliveSeconds,
                    DurationMs: sw.ElapsedMilliseconds,
                    Reason: warningMsg,
                    Timestamp: DateTime.UtcNow,
                    IsActive: false));

                try
                {
                    await _streamer.BroadcastAsync(new AgentActivityEvent(
                        SessionId: Guid.NewGuid().ToString("N"),
                        TaskId: options?.TaskId ?? 0,
                        StageId: options?.StageId ?? DefaultStageId,
                        Kind: AgentActivityKind.Notice,
                        Content: warningMsg,
                        Timestamp: DateTime.UtcNow,
                        Metadata: new Dictionary<string, object?>
                        {
                            [AgentActivityMetadataKeys.Model] = modelName,
                            [AgentActivityMetadataKeys.Reason] = result.Reason,
                            [AgentActivityMetadataKeys.Warning] = true
                        }), cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to broadcast standalone JIT preload warning event.");
                }
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            _telemetryService.RecordModelPreload(new ModelPreloadTelemetryRecord(
                Model: modelName,
                SelectedTarget: LocalGpuTarget,
                Success: false,
                NumCtx: options?.ContextIntentTokens,
                KeepAliveSeconds: effectiveKeepAliveSeconds,
                DurationMs: sw.ElapsedMilliseconds,
                Reason: "JIT model preload cancelled.",
                Timestamp: DateTime.UtcNow,
                IsActive: false));
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException)
        {
            sw.Stop();
            _logger.LogWarning(ex, "JIT model preload failed for '{ModelName}'", modelName);

            var failResult = new ModelPreloadResult(
                Success: false,
                Model: modelName,
                SelectedTarget: LocalGpuTarget,
                LoadAccepted: false,
                PreloadDurationMs: sw.ElapsedMilliseconds,
                Reason: ex.Message);

            _telemetryService.RecordModelPreload(new ModelPreloadTelemetryRecord(
                Model: modelName,
                SelectedTarget: LocalGpuTarget,
                Success: false,
                NumCtx: options?.ContextIntentTokens,
                KeepAliveSeconds: effectiveKeepAliveSeconds,
                DurationMs: sw.ElapsedMilliseconds,
                Reason: ex.Message,
                Timestamp: DateTime.UtcNow,
                IsActive: false));

            return failResult;
        }
    }

    private static (object PayloadValue, string DisplayValue, int? EffectiveKeepAliveSeconds) ResolveKeepAlive(int? keepAliveSeconds) =>
        keepAliveSeconds switch
        {
            < 0 => (KeepAliveIndefinite, KeepAliveIndefinite.ToString(CultureInfo.InvariantCulture), KeepAliveIndefinite),
            > 0 => FormatPositiveKeepAlive(keepAliveSeconds.Value),
            _ => (WorkflowDefaults.ModelPreloadKeepAlive, WorkflowDefaults.ModelPreloadKeepAlive, null)
        };

    private static (object PayloadValue, string DisplayValue, int? EffectiveKeepAliveSeconds) FormatPositiveKeepAlive(int seconds)
    {
        var formatted = $"{seconds.ToString(CultureInfo.InvariantCulture)}s";
        return (formatted, formatted, seconds);
    }

    private async Task DrainSuccessBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return;
        }

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[StreamReaderBufferSize];
            var totalRead = 0;
            while (totalRead < MaxErrorBodyChars)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to drain success body from Ollama preload response.");
        }
    }

    private async Task<string> BuildFailureReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errorDetail = await ReadErrorDetailAsync(response, cancellationToken);
        return string.IsNullOrEmpty(errorDetail)
            ? $"Generate returned HTTP {response.StatusCode}"
            : $"Generate returned HTTP {response.StatusCode}: {errorDetail}";
    }

    private async Task<string?> ReadErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return null;
        }

        string? rawBody;
        try
        {
            rawBody = await ReadBoundedBodyAsync(response.Content, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read error body from Ollama preload response (HTTP {StatusCode}).", response.StatusCode);
            return null;
        }

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        if (TryExtractJsonErrorDetail(rawBody, response.StatusCode, out var jsonErrorDetail))
        {
            return jsonErrorDetail is null ? null : NormalizeErrorDetail(jsonErrorDetail);
        }

        return NormalizeErrorDetail(rawBody);
    }

    private async Task<string?> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var encoding = ResolveContentEncoding(content);
        using var reader = new StreamReader(
            stream,
            encoding,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: Math.Min(MaxErrorBodyChars, StreamReaderBufferSize),
            leaveOpen: true);

        var buffer = new char[MaxErrorBodyChars];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead == 0 ? null : new string(buffer, 0, totalRead);
    }

    private Encoding ResolveContentEncoding(HttpContent content)
    {
        var charSet = content.Headers.ContentType?.CharSet?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charSet);
        }
        catch (ArgumentException ex)
        {
            _logger.LogDebug(ex, "Invalid charset '{CharSet}' on Ollama preload error response; falling back to UTF-8.", charSet);
            return Encoding.UTF8;
        }
    }

    private bool TryExtractJsonErrorDetail(string rawBody, HttpStatusCode statusCode, out string? errorDetail)
    {
        var trimmed = rawBody.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
        {
            errorDetail = null;
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(ErrorJsonPropertyName, out var errorProp) &&
                errorProp.ValueKind == JsonValueKind.String)
            {
                var errorMessage = errorProp.GetString();
                if (!string.IsNullOrWhiteSpace(errorMessage))
                {
                    errorDetail = errorMessage;
                    return true;
                }

                if (HasSingleProperty(doc.RootElement))
                {
                    errorDetail = null;
                    return true;
                }
            }
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Ollama preload error response was not valid JSON (HTTP {StatusCode}).", statusCode);
        }

        errorDetail = null;
        return false;
    }

    private static bool HasSingleProperty(JsonElement root)
    {
        var count = 0;
        foreach (var _ in root.EnumerateObject())
        {
            count++;
            if (count > 1)
            {
                return false;
            }
        }

        return count == 1;
    }

    private static string? NormalizeErrorDetail(string raw)
    {
        Span<char> buffer = stackalloc char[MaxErrorDetailLength];
        var written = 0;
        var pendingSpace = false;
        var truncated = false;

        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (written > 0)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                if (written == MaxErrorDetailLength)
                {
                    truncated = true;
                    break;
                }

                buffer[written++] = ' ';
                pendingSpace = false;
            }

            if (written == MaxErrorDetailLength)
            {
                truncated = true;
                break;
            }

            buffer[written++] = ch;
        }

        if (written == 0)
        {
            return null;
        }

        if (!truncated)
        {
            return new string(buffer[..written]);
        }

        var prefixLength = MaxErrorDetailLength - TruncationSuffix.Length;
        while (prefixLength > 0 && buffer[prefixLength - 1] == ' ')
        {
            prefixLength--;
        }

        if (prefixLength > 0 && char.IsHighSurrogate(buffer[prefixLength - 1]))
        {
            prefixLength--;
        }

        return string.Concat(buffer[..prefixLength], TruncationSuffix);
    }

    private sealed class OllamaGeneratePreloadRequest
    {
        [JsonPropertyName("model")]
        public required string Model { get; init; }

        [JsonPropertyName("keep_alive")]
        public required object KeepAlive { get; init; }

        [JsonPropertyName("options")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OllamaGeneratePreloadOptions? Options { get; init; }
    }

    private sealed class OllamaGeneratePreloadOptions
    {
        [JsonPropertyName("num_ctx")]
        public int NumCtx { get; init; }
    }
}
