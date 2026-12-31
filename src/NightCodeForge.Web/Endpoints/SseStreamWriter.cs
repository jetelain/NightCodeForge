using System.Text;
using System.Text.Json;

namespace NightCodeForge.Web.Endpoints;

/// <summary>
/// Helpers for writing Server-Sent Events (SSE) responses with proxy-safe headers
/// and periodic keepalive heartbeats.
/// </summary>
public static class SseStreamWriter
{
    public const string ContentType = "text/event-stream; charset=utf-8";
    public const string KeepaliveComment = ": keepalive\n\n";
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(20);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void ConfigureHeaders(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        response.StatusCode = StatusCodes.Status200OK;
        response.Headers.ContentType = ContentType;
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
    }

    public static async Task WriteEventAsync<T>(
        HttpResponse response,
        string eventType,
        T payload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await WriteRawFrameAsync(response, eventType, json, cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteRawFrameAsync(
        HttpResponse response,
        string eventType,
        string data,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

        var sb = new StringBuilder();
        sb.Append("event: ").Append(eventType).Append('\n');
        var normalized = (data ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        foreach (var line in normalized.Split('\n'))
        {
            sb.Append("data: ").Append(line).Append('\n');
        }
        sb.Append('\n');

        await response.WriteAsync(sb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteKeepaliveAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        await response.WriteAsync(KeepaliveComment, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the next item signal produced by <paramref name="startNextWait"/>, writing periodic SSE keepalive
    /// comments without re-invoking <paramref name="startNextWait"/> across idle ticks. Cancels and disposes the
    /// linked heartbeat delay timer as soon as the pending wait completes.
    /// </summary>
    public static async Task<bool> WaitForNextOrKeepaliveAsync(
        Func<Task<bool>> startNextWait,
        HttpResponse response,
        TimeSpan heartbeatInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(startNextWait);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(heartbeatInterval, TimeSpan.Zero);

        Task<bool>? pending = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            pending ??= startNextWait();
            if (pending.IsCompleted)
            {
                return await pending.ConfigureAwait(false);
            }

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(heartbeatInterval, delayCts.Token);
            var completed = await Task.WhenAny(pending, delayTask).ConfigureAwait(false);

            if (completed == pending)
            {
                await delayCts.CancelAsync().ConfigureAwait(false);
                return await pending.ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await WriteKeepaliveAsync(response, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }
}
