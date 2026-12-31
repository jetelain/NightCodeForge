using System.Runtime.CompilerServices;
using System.Text;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// A single parsed Server-Sent Events (SSE) frame.
/// </summary>
public sealed record SseEvent(string EventType, string Data);

/// <summary>
/// Zero-allocation-friendly incremental SSE parser that ignores comment heartbeats
/// (such as <c>: keepalive</c>) and supports multi-line <c>data:</c> payloads.
/// </summary>
public static class ControlPlaneSseReader
{
    public const string DefaultEventType = "message";

    public static async IAsyncEnumerable<SseEvent> ReadEventsAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        string? currentEvent = null;
        var dataLines = new List<string>();

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line == null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    var eventType = string.IsNullOrWhiteSpace(currentEvent) ? DefaultEventType : currentEvent;
                    yield return new SseEvent(eventType, string.Join('\n', dataLines));
                    dataLines.Clear();
                }

                currentEvent = null;
                continue;
            }

            // Ignore SSE comments (including ': keepalive' heartbeats).
            if (line[0] == ':')
            {
                continue;
            }

            var colonIdx = line.IndexOf(':');
            string field;
            string value;
            if (colonIdx < 0)
            {
                field = line;
                value = string.Empty;
            }
            else
            {
                field = line[..colonIdx];
                value = line[(colonIdx + 1)..];
                if (value.Length > 0 && value[0] == ' ')
                {
                    value = value[1..];
                }
            }

            if (string.Equals(field, "event", StringComparison.Ordinal))
            {
                currentEvent = value.Trim();
            }
            else if (string.Equals(field, "data", StringComparison.Ordinal))
            {
                dataLines.Add(value);
            }
        }

        if (dataLines.Count > 0)
        {
            var eventType = string.IsNullOrWhiteSpace(currentEvent) ? DefaultEventType : currentEvent;
            yield return new SseEvent(eventType, string.Join('\n', dataLines));
        }
    }
}
