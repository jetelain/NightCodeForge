using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Core.Workflow.Stages;

/// <summary>
/// Deterministic workflow stage executing diff-scoped Microsoft DevSkim CLI SAST scanning
/// or a configured custom SAST command without consuming LLM tokens.
/// </summary>
public class DeterministicSastStage : IWorkflowStage
{
    public const string DefaultStageId = StageImplementationTypes.DeterministicSast;
    public const string DefaultDisplayName = "Deterministic SAST & Security Scan Gate";
    public const string FallbackLoopBackStageId = StandardStageIds.Implementation;

    private readonly IExecutionEnvironmentProvider _envProvider;
    private readonly IDevSkimSastRunner _devSkimRunner;
    private readonly ISecuritySettingsService _securitySettingsService;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IAgentActivityStreamer _activityStreamer;
    private readonly ILogger<DeterministicSastStage> _logger;
    private readonly DeterministicStageConfig _stageConfig;

    public string StageId { get; }
    public string DisplayName { get; }
    public WorkflowStageKind Kind => WorkflowStageKind.Deterministic;
    public StageQueueTier QueueTier { get; set; } = StageQueueTier.Implementation;
    public string LoopBackStageId { get; set; }

    [ActivatorUtilitiesConstructor]
    public DeterministicSastStage(
        IExecutionEnvironmentProvider envProvider,
        IDevSkimSastRunner devSkimRunner,
        ISecuritySettingsService securitySettingsService,
        IWorkspacePathResolver pathResolver,
        IAgentActivityStreamer activityStreamer,
        ILogger<DeterministicSastStage> logger)
        : this(
            envProvider,
            devSkimRunner,
            securitySettingsService,
            pathResolver,
            activityStreamer,
            logger,
            new DeterministicStageConfig(),
            DefaultStageId,
            DefaultDisplayName)
    {
    }

    public DeterministicSastStage(
        IExecutionEnvironmentProvider envProvider,
        IDevSkimSastRunner devSkimRunner,
        ISecuritySettingsService securitySettingsService,
        IWorkspacePathResolver pathResolver,
        IAgentActivityStreamer activityStreamer,
        ILogger<DeterministicSastStage> logger,
        DeterministicStageConfig stageConfig,
        string stageId,
        string displayName)
    {
        _envProvider = envProvider ?? throw new ArgumentNullException(nameof(envProvider));
        _devSkimRunner = devSkimRunner ?? throw new ArgumentNullException(nameof(devSkimRunner));
        _securitySettingsService = securitySettingsService ?? throw new ArgumentNullException(nameof(securitySettingsService));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _activityStreamer = activityStreamer ?? throw new ArgumentNullException(nameof(activityStreamer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stageConfig = stageConfig ?? throw new ArgumentNullException(nameof(stageConfig));

        StageId = !string.IsNullOrWhiteSpace(stageId) ? stageId : DefaultStageId;
        DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : DefaultDisplayName;
        LoopBackStageId = !string.IsNullOrWhiteSpace(_stageConfig.LoopBackStageId)
            ? _stageConfig.LoopBackStageId
            : FallbackLoopBackStageId;
    }

    public async Task<StageExecutionResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var workspace = context.Workspace ?? throw new InvalidOperationException("Workspace is required to resolve SAST execution environment.");
        var task = context.ForgeTask ?? throw new InvalidOperationException("ForgeTask is required to run SAST.");

        var bag = context.DataBag;
        bag.Remove(PipelineDataBagKeys.SastFailureReason);
        bag.Remove(PipelineDataBagKeys.StageToolResultMetadata(StageId));

        var repoPath = workspace.RepositoryPath;
        var workDir = !string.IsNullOrWhiteSpace(context.WorkingDirectory)
            ? context.WorkingDirectory
            : (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath)
                ? workspace.Ext4MirrorPath
                : repoPath);

        var hostWorkDir = !string.IsNullOrWhiteSpace(workDir) ? _pathResolver.ToHostPath(workDir, workspace.WslDistribution) : workDir;
        var hostRepoPath = !string.IsNullOrWhiteSpace(repoPath) ? _pathResolver.ToHostPath(repoPath, workspace.WslDistribution) : repoPath;
        var configRoot = !string.IsNullOrWhiteSpace(hostWorkDir) && Directory.Exists(hostWorkDir) ? hostWorkDir : hostRepoPath;
        var repoConfig = CodeStackPresets.ResolveConfig(configRoot, dataBag: null, logger: _logger);
        var effectiveOptions = _securitySettingsService.ResolveEffectiveSastOptions(
            workspace.Id,
            repoConfig,
            _stageConfig,
            bag);

        if (!effectiveOptions.Enabled)
        {
            return await HandleDisabledAsync(task.Id, bag, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(effectiveOptions.CustomCommand))
        {
            return await ExecuteCustomCommandAsync(workspace, task.Id, workDir, effectiveOptions, bag, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteDevSkimAsync(workspace, task, workDir, effectiveOptions, bag, cancellationToken).ConfigureAwait(false);
    }

    private async Task<StageExecutionResult> HandleDisabledAsync(
        int taskId,
        PipelineDataBag bag,
        CancellationToken cancellationToken)
    {
        const string disabledNotice = "Deterministic SAST gate disabled by security configuration.";
        _logger.LogInformation("{Message} (task #{TaskId})", disabledNotice, taskId);

        var summary = SecurityReportFormatter.FormatFindingsSummary(SecurityScanStatus.Disabled, 0, 0, 0);
        var report = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = SecurityScanStatus.Disabled,
            StageId = StageId,
            BlockingCount = 0,
            AdvisoryCount = 0,
            ScannedFilesCount = 0,
            DurationMs = 0,
            Findings = new List<SecurityFinding>(),
            MarkdownSummary = disabledNotice,
            Notice = disabledNotice
        };

        bag.Set(PipelineDataBagKeys.StageCommand(StageId), $"{DeterministicStageConstants.SastSubStage}{DeterministicStageConstants.SkippedCommandSuffix}");
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), disabledNotice);
        bag.Set(PipelineDataBagKeys.SastGateStatus, SecurityConstants.SastGateStatusDisabled);
        bag.Set(PipelineDataBagKeys.SastFindingsSummary, summary);
        bag.Set(PipelineDataBagKeys.SastReport, report);
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata(StageId), SecurityTurnMetadataSerializer.Serialize(report));
        bag.Remove(PipelineDataBagKeys.SastFailureReason);

        await EmitGateResultTelemetryAsync(taskId, passed: true, summary, cancellationToken).ConfigureAwait(false);
        return StageExecutionResult.Success();
    }

    private async Task<StageExecutionResult> ExecuteCustomCommandAsync(
        Workspace workspace,
        int taskId,
        string workDir,
        SecuritySastOptions options,
        PipelineDataBag bag,
        CancellationToken cancellationToken)
    {
        var command = options.CustomCommand!;
        var effectiveEnv = await _envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No execution environment could be resolved for workspace #{workspace.Id}.");

        var sw = Stopwatch.StartNew();
        var res = await effectiveEnv.ExecuteAsync(command, workDir, timeoutSeconds: options.TimeoutSeconds, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        sw.Stop();

        var fullOutput = string.IsNullOrWhiteSpace(res.StandardError)
            ? res.StandardOutput
            : $"{res.StandardOutput}\n{res.StandardError}".Trim();

        var status = res.Success ? SecurityScanStatus.Passed : SecurityScanStatus.Failed;
        var blockingCount = res.Success ? 0 : 1;
        var summary = res.Success
            ? $"Custom SAST passed ({sw.Elapsed.TotalMilliseconds:F0} ms)"
            : $"Custom SAST failed (exit code {res.ExitCode})";

        var report = new SecurityScannerReport
        {
            Source = SecurityFindingSource.CustomSast,
            ScannerName = SecurityConstants.CustomSastScannerName,
            Status = status,
            StageId = StageId,
            BlockingCount = blockingCount,
            AdvisoryCount = 0,
            ScannedFilesCount = 0,
            DurationMs = sw.Elapsed.TotalMilliseconds,
            Findings = new List<SecurityFinding>(),
            MarkdownSummary = WorkflowDefaults.TruncateStageOutput(fullOutput)
        };

        bag.Set(PipelineDataBagKeys.StageCommand(StageId), command);
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(fullOutput));
        bag.Set(PipelineDataBagKeys.SastGateStatus, res.Success ? SecurityConstants.SastGateStatusPassed : SecurityConstants.SastGateStatusFailed);
        bag.Set(PipelineDataBagKeys.SastFindingsSummary, summary);
        bag.Set(PipelineDataBagKeys.SastReport, report);
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata(StageId), SecurityTurnMetadataSerializer.Serialize(report));

        await EmitGateResultTelemetryAsync(taskId, res.Success, summary, cancellationToken).ConfigureAwait(false);

        if (!res.Success)
        {
            var errorDetail = !string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardError : res.StandardOutput;
            var errorMsg = WorkflowDefaults.TruncateStageOutput($"SAST analyzer failed with exit code {res.ExitCode}: {errorDetail}".Trim());
            bag.Set(PipelineDataBagKeys.SastFailureReason, errorMsg);
            var targetStage = ResolveLoopBackStageId(bag);
            return StageExecutionResult.Failure(errorMsg, targetStage);
        }

        bag.Remove(PipelineDataBagKeys.SastFailureReason);
        return StageExecutionResult.Success();
    }

    private async Task<StageExecutionResult> ExecuteDevSkimAsync(
        Workspace workspace,
        ForgeTask task,
        string workDir,
        SecuritySastOptions options,
        PipelineDataBag bag,
        CancellationToken cancellationToken)
    {
        var scanResult = await _devSkimRunner
            .RunAsync(new DevSkimScanRequest(workspace, task, workDir, options, StageId), cancellationToken)
            .ConfigureAwait(false);

        var totalCount = scanResult.TotalBlockingCount + scanResult.TotalAdvisoryCount;
        var markdownReport = WorkflowDefaults.TruncateStageOutput(SecurityReportFormatter.FormatDevSkimMarkdown(
            scanResult.Status,
            scanResult.Findings,
            scanResult.TotalBlockingCount,
            scanResult.TotalAdvisoryCount,
            scanResult.ScannedFilesCount,
            scanResult.DurationMs,
            options.FailSeverity,
            totalCount,
            scanResult.Notice));

        var report = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DevSkimSast,
            ScannerName = SecurityConstants.DevSkimScannerName,
            Status = scanResult.Status,
            StageId = StageId,
            BlockingCount = scanResult.TotalBlockingCount,
            AdvisoryCount = scanResult.TotalAdvisoryCount,
            ScannedFilesCount = scanResult.ScannedFilesCount,
            DurationMs = scanResult.DurationMs,
            Findings = scanResult.Findings.ToList(),
            MarkdownSummary = markdownReport,
            Notice = scanResult.Notice
        };

        var summary = SecurityReportFormatter.FormatFindingsSummary(
            scanResult.Status,
            scanResult.TotalBlockingCount,
            scanResult.TotalAdvisoryCount,
            scanResult.ScannedFilesCount);

        var gateStatus = scanResult.Status switch
        {
            SecurityScanStatus.Failed => SecurityConstants.SastGateStatusFailed,
            SecurityScanStatus.Warning => SecurityConstants.SastGateStatusWarning,
            SecurityScanStatus.Skipped => SecurityConstants.SastGateStatusSkipped,
            SecurityScanStatus.Disabled => SecurityConstants.SastGateStatusDisabled,
            _ => SecurityConstants.SastGateStatusPassed
        };

        var stageOutput = scanResult.Status == SecurityScanStatus.Skipped && !string.IsNullOrWhiteSpace(scanResult.Notice)
            ? scanResult.Notice!
            : markdownReport;

        bag.Set(PipelineDataBagKeys.StageCommand(StageId), scanResult.ExecutedCommand);
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(stageOutput));
        bag.Set(PipelineDataBagKeys.SastGateStatus, gateStatus);
        bag.Set(PipelineDataBagKeys.SastFindingsSummary, summary);
        bag.Set(PipelineDataBagKeys.SastReport, report);
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata(StageId), SecurityTurnMetadataSerializer.Serialize(report));

        var isFailed = scanResult.TotalBlockingCount > 0 || scanResult.Status == SecurityScanStatus.Failed;
        await EmitGateResultTelemetryAsync(task.Id, !isFailed, summary, cancellationToken).ConfigureAwait(false);

        if (isFailed)
        {
            bag.Set(PipelineDataBagKeys.SastFailureReason, markdownReport);
            var targetStage = ResolveLoopBackStageId(bag);
            return StageExecutionResult.Failure(markdownReport, loopBackStageId: targetStage);
        }

        bag.Remove(PipelineDataBagKeys.SastFailureReason);
        return StageExecutionResult.Success();
    }

    private string ResolveLoopBackStageId(PipelineDataBag bag) =>
        bag.Get<string>(PipelineDataBagKeys.LoopBackId) ?? LoopBackStageId;

    private async Task EmitGateResultTelemetryAsync(
        int taskId,
        bool passed,
        string metricsSummary,
        CancellationToken cancellationToken)
    {
        try
        {
            await _activityStreamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                taskId,
                StageId,
                AgentActivityKind.DeterministicGateResult,
                metricsSummary,
                DateTime.UtcNow,
                new Dictionary<string, object?>
                {
                    [AgentActivityMetadataKeys.GateName] = SecurityConstants.SastGateName,
                    [AgentActivityMetadataKeys.GatePassed] = passed,
                    [AgentActivityMetadataKeys.MetricsSummary] = metricsSummary
                }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed broadcasting DeterministicGateResult for task #{TaskId}, stage '{StageId}'.", taskId, StageId);
        }
    }
}
