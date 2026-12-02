using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow.Configuration;

namespace NightCodeForge.Core.Workflow.Stages;

/// <summary>
/// Deterministic post-review security guardrail stage executing <c>diffguard</c> (<c>Pmad.DiffGuard</c>).
/// Unlike DevSkim SAST, blocking DiffGuard findings never loop back to the coding LLM; instead they advance
/// to the Review Room and trigger automatic downgrade from <see cref="MergeMode.Automatic"/> to
/// <see cref="MergeMode.ManualReviewRequired"/>.
/// </summary>
public class DeterministicSecurityGuardrailStage : IWorkflowStage
{
    public const string DefaultStageId = StageImplementationTypes.DeterministicSecurityGuardrail;
    public const string DefaultDisplayName = "Post-Review Security Guardrail (DiffGuard)";

    private readonly IDiffRiskScanner _diffRiskScanner;
    private readonly ISecuritySettingsService _securitySettingsService;
    private readonly IAgentActivityStreamer _activityStreamer;
    private readonly ILogger<DeterministicSecurityGuardrailStage> _logger;
    private readonly DeterministicStageConfig _stageConfig;

    public string StageId { get; }
    public string DisplayName { get; }
    public WorkflowStageKind Kind => WorkflowStageKind.Deterministic;
    public StageQueueTier QueueTier { get; set; } = StageQueueTier.CodeReview;
    public string? LoopBackStageId => null;

    [ActivatorUtilitiesConstructor]
    public DeterministicSecurityGuardrailStage(
        IDiffRiskScanner diffRiskScanner,
        ISecuritySettingsService securitySettingsService,
        IAgentActivityStreamer activityStreamer,
        ILogger<DeterministicSecurityGuardrailStage> logger)
        : this(
            diffRiskScanner,
            securitySettingsService,
            activityStreamer,
            logger,
            new DeterministicStageConfig(),
            DefaultStageId,
            DefaultDisplayName)
    {
    }

    public DeterministicSecurityGuardrailStage(
        IDiffRiskScanner diffRiskScanner,
        ISecuritySettingsService securitySettingsService,
        IAgentActivityStreamer activityStreamer,
        ILogger<DeterministicSecurityGuardrailStage> logger,
        DeterministicStageConfig stageConfig,
        string stageId,
        string displayName)
    {
        _diffRiskScanner = diffRiskScanner ?? throw new ArgumentNullException(nameof(diffRiskScanner));
        _securitySettingsService = securitySettingsService ?? throw new ArgumentNullException(nameof(securitySettingsService));
        _activityStreamer = activityStreamer ?? throw new ArgumentNullException(nameof(activityStreamer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _stageConfig = stageConfig ?? throw new ArgumentNullException(nameof(stageConfig));

        StageId = !string.IsNullOrWhiteSpace(stageId) ? stageId : DefaultStageId;
        DisplayName = !string.IsNullOrWhiteSpace(displayName) ? displayName : DefaultDisplayName;
    }

    public async Task<StageExecutionResult> ExecuteAsync(
        PipelineContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var workspace = context.Workspace ?? throw new InvalidOperationException("Workspace is required to run security guardrail.");
        var task = context.ForgeTask ?? throw new InvalidOperationException("ForgeTask is required to run security guardrail.");

        var bag = context.DataBag;
        bag.Remove(PipelineDataBagKeys.SecurityGuardrailReport);
        bag.Remove(PipelineDataBagKeys.StageToolResultMetadata(StageId));

        var settings = _securitySettingsService.GetSettings(workspace.Id);
        var effectiveOptions = SecurityGuardrailOptionsResolver.Resolve(settings.Guardrail, _stageConfig);

        if (!effectiveOptions.Enabled)
        {
            return await HandleDisabledAsync(task.Id, bag, cancellationToken).ConfigureAwait(false);
        }

        var workDir = !string.IsNullOrWhiteSpace(context.WorkingDirectory)
            ? context.WorkingDirectory
            : (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath)
                ? workspace.Ext4MirrorPath
                : workspace.RepositoryPath);

        var streamTasks = new ConcurrentQueue<Task>();
        void OnOutputLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            streamTasks.Enqueue(StreamOutputLineAsync(task.Id, line, cancellationToken));
        }

        DiffGuardScanResult scanResult;
        try
        {
            scanResult = await _diffRiskScanner
                .ScanAsync(
                    new DiffGuardScanRequest(workspace, task, workDir, effectiveOptions, StageId, OnOutputLine),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (!streamTasks.IsEmpty)
            {
                await Task.WhenAll(streamTasks.ToArray()).ConfigureAwait(false);
            }
        }

        var report = scanResult.Report;
        var summary = SecurityReportFormatter.FormatGuardrailSummary(report);
        var stageOutput = string.IsNullOrWhiteSpace(report.MarkdownSummary) ? summary : report.MarkdownSummary;

        bag.Set(PipelineDataBagKeys.StageCommand(StageId), scanResult.ExecutedCommand);
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(stageOutput));
        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, report);
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata(StageId), SecurityTurnMetadataSerializer.Serialize(report));

        var gatePassed = report.BlockingCount == 0 && report.Status != SecurityScanStatus.Failed;
        await EmitGateResultTelemetryAsync(task.Id, gatePassed, summary, cancellationToken).ConfigureAwait(false);

        // Blocking DiffGuard findings NEVER loop back to the coding agent; they advance to Ready for human review.
        return StageExecutionResult.Success();
    }

    private async Task<StageExecutionResult> HandleDisabledAsync(
        int taskId,
        PipelineDataBag bag,
        CancellationToken cancellationToken)
    {
        const string disabledNotice = "Post-review DiffGuard security guardrail disabled by security configuration.";
        _logger.LogInformation("{Message} (task #{TaskId})", disabledNotice, taskId);

        var report = new SecurityScannerReport
        {
            Source = SecurityFindingSource.DiffGuardStatic,
            ScannerName = SecurityConstants.DiffGuardScannerName,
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

        var summary = SecurityReportFormatter.FormatGuardrailSummary(report);

        bag.Set(
            PipelineDataBagKeys.StageCommand(StageId),
            $"{DeterministicStageConstants.SecurityGuardrailSubStage}{DeterministicStageConstants.SkippedCommandSuffix}");
        bag.Set(PipelineDataBagKeys.StageOutput(StageId), disabledNotice);
        bag.Set(PipelineDataBagKeys.SecurityGuardrailReport, report);
        bag.Set(PipelineDataBagKeys.StageToolResultMetadata(StageId), SecurityTurnMetadataSerializer.Serialize(report));

        await EmitGateResultTelemetryAsync(taskId, passed: true, summary, cancellationToken).ConfigureAwait(false);
        return StageExecutionResult.Success();
    }

    private async Task StreamOutputLineAsync(int taskId, string line, CancellationToken cancellationToken)
    {
        try
        {
            await _activityStreamer.BroadcastAsync(new AgentActivityEvent(
                Guid.NewGuid().ToString("N"),
                taskId,
                StageId,
                AgentActivityKind.MessageDelta,
                line + Environment.NewLine,
                DateTime.UtcNow,
                new Dictionary<string, object?>
                {
                    [AgentActivityMetadataKeys.ToolName] = SecurityConstants.SecurityGuardrailGateName
                }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed streaming DiffGuard console line for task #{TaskId}.", taskId);
        }
    }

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
                    [AgentActivityMetadataKeys.GateName] = SecurityConstants.SecurityGuardrailGateName,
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
