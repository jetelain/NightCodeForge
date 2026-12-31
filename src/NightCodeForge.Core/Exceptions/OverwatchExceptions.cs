namespace NightCodeForge.Core.Exceptions;

/// <summary>
/// Thrown when no queued Hangfire inference job exists for a requested task promotion.
/// </summary>
public sealed class QueueJobNotFoundException : InvalidOperationException
{
    public int TaskId { get; }

    public QueueJobNotFoundException(int taskId)
        : base($"No queued Hangfire inference job was found for Task #{taskId}.")
    {
        TaskId = taskId;
    }

    public QueueJobNotFoundException(int taskId, string message)
        : base(message)
    {
        TaskId = taskId;
    }
}

/// <summary>
/// Thrown when an LLM model ID requested for warmup or validation is not found in the active catalog/allowlist.
/// </summary>
public sealed class ModelNotFoundException : InvalidOperationException
{
    public string ModelId { get; }

    public ModelNotFoundException(string modelId)
        : base($"Model '{modelId}' was not found in the active LLM model catalog.")
    {
        ModelId = modelId;
    }

    public ModelNotFoundException(string modelId, string message)
        : base(message)
    {
        ModelId = modelId;
    }
}

/// <summary>
/// Thrown when an invalid or non-allowlisted log source is requested from the overwatch logs API.
/// </summary>
public sealed class InvalidLogSourceException : ArgumentException
{
    public string LogSource { get; }

    public InvalidLogSourceException(string source, IReadOnlyList<string> allowedSources)
        : base($"Invalid log source '{source}'. Allowed sources: {string.Join(", ", allowedSources)}.")
    {
        LogSource = source;
    }
}

/// <summary>
/// Thrown when a client attempts to remove or disable immutable cloud metadata SSRF protections in <c>mdfetch-safety</c>.
/// </summary>
public sealed class MetadataDenyImmutableException : ArgumentException
{
    public MetadataDenyImmutableException(string message)
        : base(message)
    {
    }
}
