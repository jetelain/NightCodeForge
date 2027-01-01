using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Host-side service that enumerates registered workspaces and active tasks to compute protected
/// <c>ncf-stack-*</c> image tags and delegates safe scanning/pruning to <see cref="IContainerStackImageBuilder"/>.
/// </summary>
public sealed class ContainerStackImageMaintenanceService : IContainerStackImageMaintenanceService
{
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskRepository _taskRepository;
    private readonly IContainerEnvironmentFactory _containerEnvironmentFactory;
    private readonly IContainerRuntimeDetector _runtimeDetector;
    private readonly IContainerStackImageBuilder _stackImageBuilder;
    private readonly ExecutionEnvironmentProviderOptions _options;
    private readonly ILogger<ContainerStackImageMaintenanceService> _logger;

    public ContainerStackImageMaintenanceService(
        IWorkspaceRepository workspaceRepository,
        ITaskRepository taskRepository,
        IContainerEnvironmentFactory containerEnvironmentFactory,
        IContainerRuntimeDetector runtimeDetector,
        IContainerStackImageBuilder stackImageBuilder,
        IOptions<ExecutionEnvironmentProviderOptions> options,
        ILogger<ContainerStackImageMaintenanceService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _taskRepository = taskRepository ?? throw new ArgumentNullException(nameof(taskRepository));
        _containerEnvironmentFactory = containerEnvironmentFactory ?? throw new ArgumentNullException(nameof(containerEnvironmentFactory));
        _runtimeDetector = runtimeDetector ?? throw new ArgumentNullException(nameof(runtimeDetector));
        _stackImageBuilder = stackImageBuilder ?? throw new ArgumentNullException(nameof(stackImageBuilder));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value ?? new ExecutionEnvironmentProviderOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal bool? IsWindowsOverride { get; set; }

    /// <summary>
    /// Determines whether a task's computed stack image tag must be protected from pruning.
    /// </summary>
    public static bool IsProtectedTask(ForgeTask task)
    {
        ArgumentNullException.ThrowIfNull(task);
        return task.Status is TaskOverallStatus.Open
                or TaskOverallStatus.Reviewed
                or TaskOverallStatus.Implemented
                or TaskOverallStatus.Ready
            || task.IsWaitingForHuman
            || task.IsDeferredByPause;
    }

    /// <inheritdoc />
    public async Task<StackImagePruneResult> PruneStackImagesAsync(
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var protectedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtimeCache = new Dictionary<(bool UseWsl, string NormalizedDistro), (string? Distro, ContainerRuntimeCapabilities Runtime)>();
        var isWindows = IsWindowsOverride ?? RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        async Task<ContainerRuntimeCapabilities> GetRuntimeAsync(bool useWsl, string? wslDistribution)
        {
            var normalizedDistro = useWsl ? (wslDistribution ?? string.Empty).Trim().ToLowerInvariant() : string.Empty;
            var key = (useWsl, normalizedDistro);
            if (!runtimeCache.TryGetValue(key, out var cached))
            {
                var trimmedDistro = useWsl && !string.IsNullOrWhiteSpace(wslDistribution) ? wslDistribution.Trim() : null;
                var detected = await _runtimeDetector
                    .DetectAsync(useWsl, trimmedDistro, _options.WslExecutable, cancellationToken)
                    .ConfigureAwait(false);
                cached = (trimmedDistro, detected);
                runtimeCache[key] = cached;
            }

            return cached.Runtime;
        }

        foreach (var workspace in workspaces)
        {
            if (!string.IsNullOrWhiteSpace(workspace.ContainerImage))
            {
                var explicitImage = workspace.ContainerImage.Trim();
                if (explicitImage.StartsWith(ContainerStackImageBuilder.StackImagePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    protectedTags.Add(explicitImage);
                }
            }

            if (workspace.ExecutionMode != ExecutionMode.ContainerSandbox)
            {
                continue;
            }

            var wsUseWsl = isWindows;
            var wsDistro = wsUseWsl
                ? (!string.IsNullOrWhiteSpace(workspace.WslDistribution)
                    ? workspace.WslDistribution.Trim()
                    : _containerEnvironmentFactory.DefaultWslDistribution)
                : null;

            var runtime = await GetRuntimeAsync(wsUseWsl, wsDistro).ConfigureAwait(false);

            var workspaceScope = _containerEnvironmentFactory.BuildWorkspaceScope(
                workspace,
                SandboxSecurityTier.Standard,
                effectiveTaskId: null);
            var workspaceSpec = _stackImageBuilder.ResolveStackImage(workspaceScope, runtime);
            if (!string.IsNullOrWhiteSpace(workspaceSpec.ImageTag) &&
                workspaceSpec.ImageTag.StartsWith(ContainerStackImageBuilder.StackImagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                protectedTags.Add(workspaceSpec.ImageTag);
            }

            if (workspace.Id <= 0)
            {
                continue;
            }

            var tasks = await _taskRepository.GetByWorkspaceIdAsync(workspace.Id, cancellationToken).ConfigureAwait(false);
            foreach (var task in tasks)
            {
                if (!IsProtectedTask(task))
                {
                    continue;
                }

                var taskScope = _containerEnvironmentFactory.BuildWorkspaceScope(
                    workspace,
                    SandboxSecurityTier.Standard,
                    task.Id);
                var taskSpec = _stackImageBuilder.ResolveStackImage(taskScope, runtime);
                if (!string.IsNullOrWhiteSpace(taskSpec.ImageTag) &&
                    taskSpec.ImageTag.StartsWith(ContainerStackImageBuilder.StackImagePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    protectedTags.Add(taskSpec.ImageTag);
                }
            }
        }

        // If no container-sandbox workspace was registered, still scan the default host/WSL daemon.
        if (runtimeCache.Count == 0)
        {
            var defaultDistro = isWindows ? _containerEnvironmentFactory.DefaultWslDistribution : null;
            await GetRuntimeAsync(isWindows, defaultDistro).ConfigureAwait(false);
        }

        var totalStackImages = 0;
        var keptCount = 0;
        var candidateCount = 0;
        var removedCount = 0;
        long reclaimableBytes = 0;
        long reclaimedBytes = 0;
        var candidates = new List<StackImageEntry>();
        var kept = new List<StackImageEntry>();
        var removedImageTags = new List<string>();

        foreach (var ((useWsl, _), (distro, runtime)) in runtimeCache)
        {
            var targetResult = await _stackImageBuilder.PruneOrphanedStackImagesAsync(
                protectedTags,
                dryRun,
                useWsl,
                distro,
                _options.WslExecutable,
                runtime.ContainerCliExecutable,
                cancellationToken).ConfigureAwait(false);

            totalStackImages += targetResult.TotalStackImages;
            keptCount += targetResult.KeptCount;
            candidateCount += targetResult.CandidateCount;
            removedCount += targetResult.RemovedCount;
            reclaimableBytes += targetResult.ReclaimableBytes;
            reclaimedBytes += targetResult.ReclaimedBytes;
            candidates.AddRange(targetResult.Candidates);
            kept.AddRange(targetResult.Kept);
            removedImageTags.AddRange(targetResult.RemovedImageTags);
        }

        var result = new StackImagePruneResult(
            DryRun: dryRun,
            TotalStackImages: totalStackImages,
            KeptCount: keptCount,
            CandidateCount: candidateCount,
            RemovedCount: removedCount,
            ReclaimableBytes: reclaimableBytes,
            ReclaimedBytes: reclaimedBytes,
            Candidates: candidates,
            Kept: kept,
            RemovedImageTags: removedImageTags);

        _logger.LogInformation(
            "Stack image prune scan completed across {TargetCount} runtime target(s) (DryRun: {DryRun}, Total: {Total}, Kept: {Kept}, Candidates: {Candidates}, Removed: {Removed}, ReclaimableBytes: {ReclaimableBytes}, ReclaimedBytes: {ReclaimedBytes}).",
            runtimeCache.Count,
            result.DryRun,
            result.TotalStackImages,
            result.KeptCount,
            result.CandidateCount,
            result.RemovedCount,
            result.ReclaimableBytes,
            result.ReclaimedBytes);

        return result;
    }
}
