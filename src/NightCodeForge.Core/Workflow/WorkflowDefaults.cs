namespace NightCodeForge.Core.Workflow;

/// <summary>
/// Default numerical limits, thresholds, and exit codes for workflow execution and tool invocations.
/// </summary>
public static class WorkflowDefaults
{
    public const int DefaultMaxStageRetries = 3;
    public const int DefaultCommandTimeoutSeconds = 60;
    public const int DefaultBuildTimeoutSeconds = 120;
    public const int DefaultTestTimeoutSeconds = 120;
    public const int DefaultFormatTimeoutSeconds = 120;
    public const int DefaultSastTimeoutSeconds = 180;
    public const int DefaultSecurityGuardrailTimeoutSeconds = 300;
    public const int MinimumBashToolTimeoutSeconds = 300;
    public const int MinimumExplicitBashToolTimeoutSeconds = 5;
    public const int ProcessTimeoutExitCode = 124;
    public const int DefaultOutputSummaryTruncationLength = 300;
    public const int MaxToolInlineChars = 50 * 1024;
    public const int MaxStageOutputChars = MaxToolInlineChars;
    public const int MaxBashOutputInlineChars = MaxToolInlineChars;
    public const string DefaultCoverageTestCommand = "dotnet test --no-build --collect:\"XPlat Code Coverage\" --logger trx";
    public const string ModelPreloadKeepAlive = "15m";
    public const string FastTestCategoryFilter = "Category!=Acceptance&Category!=E2E";
    public const string DefaultBaseBranch = "main";
    public const int MaxInlineReviewDiffChars = 20000;
    public const int MaxWebSearchResultInlineChars = 3000;
    public const int MaxWebSearchTotalInlineChars = MaxToolInlineChars;
    public const int MaxReadFileBytes = MaxToolInlineChars;
    public const string CommandCancelledByCallerMessage = "Command execution was canceled by caller.";

    /// <summary>
    /// Tail-truncates stage output if it exceeds <see cref="MaxStageOutputChars"/> to prevent DataBag bloat.
    /// </summary>
    public static string TruncateStageOutput(string? output)
    {
        if (string.IsNullOrEmpty(output)) return string.Empty;
        if (output.Length <= MaxStageOutputChars) return output;

        var marker = $"\n... [Output truncated to last {MaxStageOutputChars} characters] ...\n";
        var keep = MaxStageOutputChars - marker.Length;
        if (keep <= 0) return output[^MaxStageOutputChars..];
        return marker + output[^keep..];
    }
}
