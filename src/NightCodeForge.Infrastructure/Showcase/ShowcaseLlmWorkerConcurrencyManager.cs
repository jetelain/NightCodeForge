using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Exceptions;

namespace NightCodeForge.Infrastructure.Showcase;

/// <summary>
/// Read-only <see cref="ILlmWorkerConcurrencyManager"/> for Frozen Showcase Host Mode.
/// Keeps Showcase startup isolated from live Hangfire workers and rejects all concurrency mutations.
/// </summary>
public sealed class ShowcaseLlmWorkerConcurrencyManager : ILlmWorkerConcurrencyManager
{
    private readonly IOptionsMonitor<LlmProviderOptions> _llmOptions;
    private readonly ILogger<ShowcaseLlmWorkerConcurrencyManager> _logger;

    public ShowcaseLlmWorkerConcurrencyManager(
        IOptionsMonitor<LlmProviderOptions> llmOptions,
        ILogger<ShowcaseLlmWorkerConcurrencyManager> logger)
    {
        _llmOptions = llmOptions ?? throw new ArgumentNullException(nameof(llmOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event Action<LlmWorkerConcurrencySnapshot>? ConcurrencyChanged
    {
        add { }
        remove { }
    }

    public LlmWorkerConcurrencySnapshot GetSnapshot()
    {
        var configured = Math.Clamp(
            _llmOptions.CurrentValue?.MaxConcurrentInferenceTasks ?? LlmProviderOptions.MinConcurrentInferenceTasks,
            LlmProviderOptions.MinConcurrentInferenceTasks,
            LlmProviderOptions.MaxConcurrentInferenceTasksLimit);

        return new LlmWorkerConcurrencySnapshot(
            ActiveWorkerCount: configured,
            ConfiguredWorkerCount: configured,
            PendingTargetWorkerCount: null,
            ProcessingJobCount: 0,
            EnqueuedJobCount: 0,
            CanApplyImmediately: false,
            IsStandby: false,
            MinWorkerCount: LlmProviderOptions.MinConcurrentInferenceTasks,
            MaxWorkerCount: LlmProviderOptions.MaxConcurrentInferenceTasksLimit);
    }

    public Task<LlmConcurrencyChangeResult> RequestConcurrencyChangeAsync(
        int workerCount,
        bool applyWhenIdle,
        string changedBy,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning("Blocked RequestConcurrencyChangeAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Live inference concurrency scaling is disabled in showcase mode.");
    }

    public Task<LlmConcurrencyCancelResult> CancelPendingChangeAsync(
        string changedBy,
        CancellationToken cancellationToken)
    {
        _logger.LogWarning("Blocked CancelPendingChangeAsync in showcase mode.");
        throw new ShowcaseReadOnlyOperationException("Live inference concurrency scaling is disabled in showcase mode.");
    }
}
