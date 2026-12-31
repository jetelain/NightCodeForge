namespace NightCodeForge.Core.Workflow.Stages;

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow.Configuration;

/// <summary>
/// Executes a sequence of deterministic sub-stages (e.g. build, test, coverage, sast, ratchet)
/// resolved via IWorkflowStageRegistry and verified to be deterministic.
/// </summary>
public class CompositeDeterministicStage : IWorkflowStage
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public string StageId { get; }
    public string DisplayName { get; }
    public WorkflowStageKind Kind => WorkflowStageKind.Deterministic;
    public StageQueueTier QueueTier { get; set; } = StageQueueTier.Implementation;
    public DeterministicStageConfig Config { get; }
    public string? LoopBackStageId => Config.LoopBackStageId;

    private readonly IServiceProvider _serviceProvider;
    private readonly IWorkflowStageRegistry _registry;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IAgentActivityStreamer _streamer;
    private readonly ITaskRepository _taskRepository;
    private readonly ILogger<CompositeDeterministicStage> _logger;

    public CompositeDeterministicStage(
        StageDefinition definition,
        IServiceProvider serviceProvider,
        IWorkflowStageRegistry registry,
        IWorkspacePathResolver pathResolver)
    {
        ArgumentNullException.ThrowIfNull(definition);
        StageId = definition.StageId;
        DisplayName = definition.DisplayName;
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _streamer = serviceProvider.GetRequiredService<IAgentActivityStreamer>();
        _taskRepository = serviceProvider.GetRequiredService<ITaskRepository>();
        _logger = serviceProvider.GetRequiredService<ILogger<CompositeDeterministicStage>>();

        Config = !string.IsNullOrWhiteSpace(definition.ConfigurationJson)
            ? JsonSerializer.Deserialize<DeterministicStageConfig>(definition.ConfigurationJson, JsonOptions) ?? new DeterministicStageConfig()
            : new DeterministicStageConfig();
    }

    public CompositeDeterministicStage(
        string stageId,
        string displayName,
        DeterministicStageConfig config,
        IServiceProvider serviceProvider,
        IWorkflowStageRegistry registry,
        IWorkspacePathResolver pathResolver)
    {
        StageId = stageId;
        DisplayName = displayName;
        Config = config ?? throw new ArgumentNullException(nameof(config));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _streamer = serviceProvider.GetRequiredService<IAgentActivityStreamer>();
        _taskRepository = serviceProvider.GetRequiredService<ITaskRepository>();
        _logger = serviceProvider.GetRequiredService<ILogger<CompositeDeterministicStage>>();
    }

    public async Task<StageExecutionResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken = default)
    {
        var stagesCsv = Config.ExtraParameters.TryGetValue("Stages", out var s) ? s : "build,test";
        var stageKeys = stagesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var commandList = new List<StageCommandExecution>();

        if (Config.IgnoreFormatFailures.HasValue)
        {
            context.DataBag.Set(PipelineDataBagKeys.IgnoreFormatFailures, Config.IgnoreFormatFailures.Value);
        }
        else if (Config.ExtraParameters.TryGetValue("IgnoreFormatFailures", out var ignoreFormatStr) &&
                 bool.TryParse(ignoreFormatStr, out var ignoreFormatBool))
        {
            context.DataBag.Set(PipelineDataBagKeys.IgnoreFormatFailures, ignoreFormatBool);
        }

        context.DataBag.Remove(PipelineDataBagKeys.StageCommands(StageId));

        var convId = context.CurrentConversation?.Id;
        var buildFailed = false;

        foreach (var key in stageKeys)
        {
            var normalizedKey = key.Trim().ToLowerInvariant();
            if (!Config.FailOnError && buildFailed &&
                (normalizedKey == DeterministicStageConstants.TestSubStage ||
                 normalizedKey == DeterministicStageConstants.TestWithCoverageSubStage))
            {
                var skippedMessage = DeterministicStageConstants.SkippedDueToBuildFailureMessage;
                commandList.Add(new StageCommandExecution(skippedMessage, skippedMessage, key, false, 0));
                context.DataBag.Set(PipelineDataBagKeys.TestFailureReason, skippedMessage);

                if (convId.HasValue)
                {
                    try
                    {
                        await _taskRepository.AddConversationTurnAsync(
                            convId.Value,
                            StageTurnRole.ToolResult,
                            content: skippedMessage,
                            toolName: $"{StageId}-{key}",
                            toolArguments: skippedMessage,
                            toolResult: skippedMessage,
                            durationMs: 0,
                            isError: true,
                            cancellationToken: cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed recording skipped ToolResult turn for {SubStage} in conversation #{ConvId}", key, convId.Value);
                    }
                }

                try
                {
                    await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                    {
                        TaskId = context.ForgeTask.Id,
                        Level = LogLevel.Warning,
                        Message = $"[Deterministic] Sub-stage '{key}': {skippedMessage}",
                        Timestamp = DateTime.UtcNow
                    }, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed recording skipped execution log for {SubStage} in task #{TaskId}", key, context.ForgeTask.Id);
                }

                continue;
            }

            var subStage = ResolveSubStage(key);
            var toolStageName = !string.IsNullOrWhiteSpace(key) ? $"{StageId}-{key}" : StageId;
            var initialCmd = ResolveInitialCommand(subStage, key, context);

            try
            {
                await _streamer.BroadcastAsync(new AgentActivityEvent(
                    Guid.NewGuid().ToString("N"),
                    context.ForgeTask.Id,
                    StageId,
                    AgentActivityKind.ToolStarted,
                    $"{toolStageName}: {initialCmd}",
                    DateTime.UtcNow,
                    new Dictionary<string, object?>
                    {
                        [AgentActivityMetadataKeys.ToolName] = toolStageName
                    }), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed broadcasting ToolStarted for {ToolName} in task #{TaskId}", toolStageName, context.ForgeTask.Id);
            }

            if (convId.HasValue)
            {
                try
                {
                    await _taskRepository.AddConversationTurnAsync(
                        convId.Value,
                        StageTurnRole.Tool,
                        content: $"Execute {initialCmd}",
                        toolName: toolStageName,
                        toolArguments: initialCmd,
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed recording Tool turn for {ToolName} in conversation #{ConvId}", toolStageName, convId.Value);
                }
            }

            try
            {
                await _taskRepository.AddExecutionLogAsync(new ExecutionLog
                {
                    TaskId = context.ForgeTask.Id,
                    Level = LogLevel.Information,
                    Message = $"[Deterministic] Running sub-stage '{key}' ({initialCmd})",
                    Timestamp = DateTime.UtcNow
                }, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed recording execution log for {SubStage} in task #{TaskId}", key, context.ForgeTask.Id);
            }

            var subMetadataKey = PipelineDataBagKeys.StageToolResultMetadata(subStage.StageId);
            context.DataBag.Remove(subMetadataKey);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            StageExecutionResult result;
            try
            {
                result = await subStage.ExecuteAsync(context, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sw.Stop();
                if (convId.HasValue)
                {
                    try
                    {
                        await _taskRepository.AddConversationTurnAsync(
                            convId.Value,
                            StageTurnRole.ToolResult,
                            content: ex.Message,
                            toolName: toolStageName,
                            toolArguments: initialCmd,
                            toolResult: ex.Message,
                            durationMs: (int)sw.ElapsedMilliseconds,
                            isError: true,
                            cancellationToken: CancellationToken.None);
                    }
                    catch (Exception logEx)
                    {
                        _logger.LogWarning(logEx, "Failed recording error ToolResult turn for {ToolName} in conversation #{ConvId}", toolStageName, convId.Value);
                    }
                }

                throw;
            }
            sw.Stop();

            var actualCmd = context.DataBag.Get<string>(PipelineDataBagKeys.StageCommand(subStage.StageId)) ?? initialCmd;
            var subOut = context.DataBag.Get<string>(PipelineDataBagKeys.StageOutput(subStage.StageId))
                         ?? (result.IsSuccess ? "Verification completed successfully." : result.ErrorMessage ?? "Deterministic step failed.");
            var subMetadataJson = context.DataBag.Get<string>(subMetadataKey);

            commandList.Add(new StageCommandExecution(actualCmd, subOut, key, result.IsSuccess, sw.ElapsedMilliseconds));

            if (convId.HasValue)
            {
                try
                {
                    await _taskRepository.AddConversationTurnAsync(
                        convId.Value,
                        StageTurnRole.ToolResult,
                        content: subOut,
                        toolName: toolStageName,
                        toolArguments: actualCmd,
                        toolResult: subOut,
                        durationMs: (int)sw.ElapsedMilliseconds,
                        isError: !result.IsSuccess,
                        metadataJson: subMetadataJson,
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed recording ToolResult turn for {ToolName} in conversation #{ConvId}", toolStageName, convId.Value);
                }
            }

            try
            {
                await _streamer.BroadcastAsync(new AgentActivityEvent(
                    Guid.NewGuid().ToString("N"),
                    context.ForgeTask.Id,
                    StageId,
                    AgentActivityKind.ToolCompleted,
                    $"{toolStageName}: {subOut}",
                    DateTime.UtcNow,
                    new Dictionary<string, object?>
                    {
                        [AgentActivityMetadataKeys.ToolName] = toolStageName,
                        [AgentActivityMetadataKeys.DurationMs] = (int)sw.ElapsedMilliseconds
                    }), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed broadcasting ToolCompleted for {ToolName} in task #{TaskId}", toolStageName, context.ForgeTask.Id);
            }

            if (!result.IsSuccess && normalizedKey == DeterministicStageConstants.BuildSubStage)
            {
                buildFailed = true;
            }

            if (!result.IsSuccess && Config.FailOnError)
            {
                context.DataBag.Set(PipelineDataBagKeys.StageCommands(StageId), commandList);
                var failCmds = string.Join(DeterministicStageConstants.CommandChainSeparator, commandList.Select(c => c.Command));
                var failOutputs = string.Join("\n---\n", commandList.Select(c => $"[{c.StageName}] {c.Output}"));
                context.DataBag.Set(PipelineDataBagKeys.StageCommand(StageId), failCmds);
                context.DataBag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(failOutputs));

                return StageExecutionResult.Failure(
                    result.ErrorMessage ?? $"Composite sub-stage '{key}' failed.",
                    loopBackStageId: result.TargetRoutingStageId ?? Config.LoopBackStageId,
                    record: result.ExecutionRecord);
            }
        }

        context.DataBag.Set(PipelineDataBagKeys.StageCommands(StageId), commandList);
        var combinedCmds = string.Join(DeterministicStageConstants.CommandChainSeparator, commandList.Select(c => c.Command));
        var combinedOutputs = string.Join("\n---\n", commandList.Select(c => $"[{c.StageName}] {c.Output}"));
        context.DataBag.Set(PipelineDataBagKeys.StageCommand(StageId), combinedCmds);
        context.DataBag.Set(PipelineDataBagKeys.StageOutput(StageId), WorkflowDefaults.TruncateStageOutput(combinedOutputs));

        return StageExecutionResult.Success();
    }

    private string ResolveInitialCommand(IWorkflowStage subStage, string key, PipelineContext context)
    {
        var workspace = context.Workspace;
        var bag = context.DataBag;
        string? configRoot = null;
        if (workspace != null)
        {
            var workDir = DeterministicStagePathHelper.ResolveExecutionWorkDir(context);
            var hostWorkDir = DeterministicStagePathHelper.ResolveHostPath(workDir, workspace, _pathResolver);
            var hostRepoPath = DeterministicStagePathHelper.ResolveHostPath(workspace.RepositoryPath, workspace, _pathResolver);
            configRoot = DeterministicStagePathHelper.ResolveConfigRoot(hostWorkDir, hostRepoPath);
        }

        var config = !string.IsNullOrWhiteSpace(configRoot)
            ? CodeStackPresets.ResolveConfig(configRoot, bag, _logger)
            : CodeStackPresets.ResolveConfig(null, bag, _logger);

        return key.Trim().ToLowerInvariant() switch
        {
            DeterministicStageConstants.BuildSubStage => config.BuildCommand ?? DeterministicStageConstants.DefaultBuildCommand,
            DeterministicStageConstants.TestSubStage => config.TestCommand ?? DeterministicStageConstants.DefaultTestCommand,
            DeterministicStageConstants.TestWithCoverageSubStage => bag.Get<string>(PipelineDataBagKeys.CoverageCommand) ?? config.CoverageCommand ?? WorkflowDefaults.DefaultCoverageTestCommand,
            DeterministicStageConstants.FormatSubStage => config.FormatCommand ?? DeterministicStageConstants.DefaultFormatCommand,
            DeterministicStageConstants.SastSubStage => config.SastCommand ?? DeterministicStageConstants.DefaultSastCommand,
            DeterministicStageConstants.SecurityGuardrailSubStage => DeterministicStageConstants.DefaultSecurityGuardrailCommand,
            DeterministicStageConstants.PathScopeSubStage => DeterministicStageConstants.DefaultPathScopeCommand,
            _ => bag.Get<string>(PipelineDataBagKeys.StageCommand(subStage.StageId)) ?? subStage.DisplayName
        };
    }

    private IWorkflowStage ResolveSubStage(string stageName)
    {
        var normalized = stageName.Trim();
        var implementationType = normalized.StartsWith("deterministic-", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"deterministic-{normalized}";

        if (!_registry.TryGetFactory(implementationType, out var factory) || factory == null)
        {
            // Also try resolving directly by name if custom non-prefixed key was registered
            if (!_registry.TryGetFactory(normalized, out factory) || factory == null)
            {
                throw new InvalidOperationException(
                    $"Unknown deterministic sub-stage '{stageName}' in composite stage '{StageId}'. Available types: [{string.Join(", ", _registry.RegisteredTypes)}]");
            }
            implementationType = normalized;
        }

        // Propagate parent ExtraParameters and gate configuration without leaking a parent Command override.
        var propagatedConfig = new DeterministicStageConfig
        {
            Action = Config.Action,
            Command = null,
            LoopBackStageId = Config.LoopBackStageId,
            FailOnError = Config.FailOnError,
            TimeoutSeconds = Config.TimeoutSeconds,
            IgnoreFormatFailures = Config.IgnoreFormatFailures,
            ExtraParameters = new Dictionary<string, string>(Config.ExtraParameters, StringComparer.OrdinalIgnoreCase)
        };

        var subDef = new StageDefinition
        {
            StageId = $"{StageId}-{stageName}",
            DisplayName = $"{DisplayName} ({stageName})",
            Kind = WorkflowStageKind.Deterministic,
            CsharpImplementationType = implementationType,
            ConfigurationJson = JsonSerializer.Serialize(propagatedConfig, JsonOptions)
        };

        var stage = factory(_serviceProvider, subDef);

        if (stage.Kind != WorkflowStageKind.Deterministic)
        {
            throw new InvalidOperationException(
                $"Composite stage '{StageId}' can only execute deterministic sub-stages, but '{stageName}' resolved to a stage of kind '{stage.Kind}'.");
        }

        return stage;
    }
}
