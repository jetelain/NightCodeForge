using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Services;

/// <summary>
/// Deterministic remediation hint generator for workspace sandbox build and test verification failures.
/// </summary>
public static class WorkspaceVerificationRemediationHelper
{
    public const string WindowsOnlyTfmHint =
        "Windows-only target framework or API failure detected inside the Linux container. Configure a Linux-compatible solution/command (for example via 'ncf init --solution <linux-solution>') or update buildCommand/testCommand in .nightcodeforge/config.json.";

    public const string MissingSubmoduleHint =
        "Possible missing Git submodule content detected. Verify .gitmodules entries are reachable and submodules are initialized in the host repository and ext4 mirror (Step 12.74).";

    public const string SdkMismatchHint =
        ".NET SDK version mismatch detected. Check global.json SDK version and rollForward settings against the SDK installed in the sandbox container image.";

    public const string MissingWorkloadHint =
        "Missing .NET workload detected in the sandbox container. Add the required workload names to 'dotnetWorkloads' in .nightcodeforge/config.json (e.g., maui-android, wasm-tools).";

    public const string ZeroTestsHint =
        "Test command succeeded with 0 tests executed. Add baseline unit tests matching the fast filter, or set \"allowNoTests\": true in .nightcodeforge/config.json if this repository intentionally has no unit tests.";

    public const string TimeoutHint =
        "Verification command timed out. Re-run with a higher '--timeout <seconds>' value or increase buildTimeoutSeconds/testTimeoutSeconds in workspace settings.";

    public const string DockerUnavailableHint =
        "Container runtime is unavailable or unreachable. Verify Docker/Podman is running and execute 'ncf doctor' to inspect runtime health.";

    public const string DoctorFailureHint =
        "Critical sandbox environment checks failed. Run 'ncf doctor --workspace <id>' to inspect mounts, toolchain, and runtime diagnostics.";

    public static IReadOnlyList<string> BuildHints(
        IReadOnlyList<WorkspaceVerificationPhaseResult> phases,
        WorkspaceVerificationTestSummary? testSummary,
        bool timedOut = false,
        bool dockerUnavailable = false)
    {
        var hints = new List<string>();
        void AddOnce(string hint)
        {
            if (!hints.Contains(hint, StringComparer.Ordinal))
            {
                hints.Add(hint);
            }
        }

        if (dockerUnavailable)
        {
            AddOnce(DockerUnavailableHint);
        }

        if (timedOut)
        {
            AddOnce(TimeoutHint);
        }

        var doctorFailed = phases.Any(p =>
            p.Phase == WorkspaceVerificationPhaseKind.EnvironmentDoctor &&
            p.Status == WorkspaceVerificationPhaseStatus.Failed);
        if (doctorFailed)
        {
            AddOnce(DoctorFailureHint);
        }

        if (testSummary is { Total: 0, AllowNoTests: false })
        {
            var testPhase = phases.FirstOrDefault(p => p.Phase == WorkspaceVerificationPhaseKind.Test);
            if (testPhase is { Status: WorkspaceVerificationPhaseStatus.Failed })
            {
                AddOnce(ZeroTestsHint);
            }
        }

        var combinedText = string.Join(
            '\n',
            phases.SelectMany(p => new[] { p.Summary, p.StdoutTail, p.StderrTail })
                  .Where(s => !string.IsNullOrWhiteSpace(s)));

        if (string.IsNullOrWhiteSpace(combinedText))
        {
            return hints;
        }

        if (ContainsAny(combinedText, "NETSDK1100", "net8.0-windows", "net9.0-windows", "net10.0-windows", "windowsdesktop", "EnableWindowsTargeting", "UseWPF", "UseWindowsForms"))
        {
            AddOnce(WindowsOnlyTfmHint);
        }

        if (ContainsAny(combinedText, "NETSDK1045", "global.json", "specified .NET SDK", "was not found") &&
            ContainsAny(combinedText, "SDK", "global.json", "NETSDK1045"))
        {
            AddOnce(SdkMismatchHint);
        }

        if (ContainsAny(combinedText, "NETSDK1147", "workload install", "installed workloads"))
        {
            AddOnce(MissingWorkloadHint);
        }

        if (ContainsAny(combinedText, ".gitmodules", "submodule", "Could not find project") &&
            ContainsAny(combinedText, "submodule", ".gitmodules"))
        {
            AddOnce(MissingSubmoduleHint);
        }

        if (ContainsAny(combinedText, "timed out") || phases.Any(p => p.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode))
        {
            AddOnce(TimeoutHint);
        }

        if (ContainsAny(combinedText, "Cannot connect to the Docker daemon", "docker daemon is not running", "DockerUnavailable"))
        {
            AddOnce(DockerUnavailableHint);
        }

        return hints;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Non-destructive 4-phase workspace sandbox build and fast-test smoke-check service.
/// Uses a dedicated non-<c>-task-&lt;int&gt;</c> verification identity (<c>verify</c> worktree + <c>-verify</c> container)
/// and guarantees cleanup/cache eviction in <c>finally</c>.
/// </summary>
public sealed partial class WorkspaceVerificationService : IWorkspaceVerificationService
{
    private const string Phase1Name = "Worktree Checkout";
    private const string Phase2Name = "Sandbox Doctor";
    private const string Phase3Name = "Build Gate";
    private const string Phase4Name = "Fast Test Gate";
    private const string CloneSubPath = "clone";
    private const string SkippedTestsSummary = "Skipped (--skip-tests requested).";

    [GeneratedRegex(@"Total tests:[ \t]*(\d+)\.[ \t]*Passed:[ \t]*(\d+)\.[ \t]*Failed:[ \t]*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex VsTestGlobalSummaryRegex();

    [GeneratedRegex(@"(?:Total tests:[ \t]*(\d+)|Total[ \t]*:[ \t]*(\d+)|(\d+)[ \t]+total)", RegexOptions.IgnoreCase)]
    private static partial Regex TotalTestsRegex();

    [GeneratedRegex(@"(?:Failed:[ \t]*(\d+)|échec[ \t]*:[ \t]*(\d+)|(\d+)[ \t]+failed)", RegexOptions.IgnoreCase)]
    private static partial Regex FailedTestsRegex();

    [GeneratedRegex(@"(?:Passed:[ \t]*(\d+)|succeeded[ \t]*:[ \t]*(\d+)|réussite[ \t]*:[ \t]*(\d+)|(\d+)[ \t]+passed)", RegexOptions.IgnoreCase)]
    private static partial Regex PassedTestsRegex();

    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly IWorkspaceLockProvider _workspaceLockProvider;
    private readonly IInstanceOwnershipStore _ownershipStore;
    private readonly IGitMirrorSyncService _mirrorSyncService;
    private readonly IGitWorkspaceManager _gitWorkspaceManager;
    private readonly IExecutionEnvironmentProvider _executionEnvironmentProvider;
    private readonly IContainerEnvironmentFactory _containerEnvironmentFactory;
    private readonly IEnvironmentDiagnosticShellService _diagnosticShellService;
    private readonly ISecretRedactor _secretRedactor;
    private readonly ILogger<WorkspaceVerificationService> _logger;

    public WorkspaceVerificationService(
        IWorkspaceRepository workspaceRepository,
        IWorkspaceLockProvider workspaceLockProvider,
        IInstanceOwnershipStore ownershipStore,
        IGitMirrorSyncService mirrorSyncService,
        IGitWorkspaceManager gitWorkspaceManager,
        IExecutionEnvironmentProvider executionEnvironmentProvider,
        IContainerEnvironmentFactory containerEnvironmentFactory,
        IEnvironmentDiagnosticShellService diagnosticShellService,
        ISecretRedactor secretRedactor,
        ILogger<WorkspaceVerificationService> logger)
    {
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _workspaceLockProvider = workspaceLockProvider ?? throw new ArgumentNullException(nameof(workspaceLockProvider));
        _ownershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        _mirrorSyncService = mirrorSyncService ?? throw new ArgumentNullException(nameof(mirrorSyncService));
        _gitWorkspaceManager = gitWorkspaceManager ?? throw new ArgumentNullException(nameof(gitWorkspaceManager));
        _executionEnvironmentProvider = executionEnvironmentProvider ?? throw new ArgumentNullException(nameof(executionEnvironmentProvider));
        _containerEnvironmentFactory = containerEnvironmentFactory ?? throw new ArgumentNullException(nameof(containerEnvironmentFactory));
        _diagnosticShellService = diagnosticShellService ?? throw new ArgumentNullException(nameof(diagnosticShellService));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<WorkspaceVerificationResult> VerifyWorkspaceAsync(
        int workspaceId,
        WorkspaceVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_ownershipStore.IsStandby)
        {
            var ownership = _ownershipStore.GetCurrent();
            throw new InstanceStandbyException(ownership.TargetPeerLabel, ownership.HandedOffAtUtc);
        }

        if (request.TimeoutSeconds.HasValue &&
            (request.TimeoutSeconds.Value < WorkspaceVerificationConstants.MinTimeoutSeconds ||
             request.TimeoutSeconds.Value > WorkspaceVerificationConstants.MaxTimeoutSeconds))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"timeoutSeconds must be between {WorkspaceVerificationConstants.MinTimeoutSeconds} and {WorkspaceVerificationConstants.MaxTimeoutSeconds}.");
        }

        var workspace = await _workspaceRepository.GetByIdAsync(workspaceId, cancellationToken)
            ?? throw new WorkspaceNotFoundException(workspaceId);

        using var workspaceLock = await _workspaceLockProvider.AcquireLockAsync(workspace.Id, cancellationToken);

        var totalStopwatch = Stopwatch.StartNew();
        var verifiedAtUtc = DateTime.UtcNow;
        var baseBranch = string.IsNullOrWhiteSpace(workspace.DefaultBaseBranch)
            ? WorkflowDefaults.DefaultBaseBranch
            : workspace.DefaultBaseBranch.Trim();
        var phases = new List<WorkspaceVerificationPhaseResult>(4);
        string? verifiedCommitSha = null;
        string? resolvedContainerImage = workspace.ContainerImage;
        string? resolvedContainerName = null;
        SandboxScopeDescriptor? verifyScope = null;
        var worktreeAttempted = false;
        WorkspaceVerificationTestSummary? testSummary = null;
        var timedOut = false;
        var dockerUnavailable = false;
        var hasWarnings = false;

        try
        {
            // ---- Phase 1: Mirror sync & throwaway detached 'verify' worktree ----
            var phase1Sw = Stopwatch.StartNew();
            string verifyWorktreePath;
            try
            {
                if (!string.IsNullOrWhiteSpace(workspace.Ext4MirrorPath))
                {
                    await _mirrorSyncService.PullFromHostAsync(
                        workspace.Ext4MirrorPath,
                        baseBranch,
                        workspace.WslDistribution,
                        cancellationToken);
                }

                worktreeAttempted = true;
                verifyWorktreePath = await _gitWorkspaceManager.CheckoutWorkspaceVerificationWorktreeAsync(
                    workspace,
                    baseBranch,
                    cancellationToken);
                verifiedCommitSha = await _gitWorkspaceManager.GetWorkspaceVerificationWorktreeHeadShaAsync(
                    workspace,
                    cancellationToken);

                phase1Sw.Stop();
                var shaDisplay = !string.IsNullOrWhiteSpace(verifiedCommitSha)
                    ? verifiedCommitSha[..Math.Min(8, verifiedCommitSha.Length)]
                    : "HEAD";
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.WorktreeCheckout,
                    Phase1Name,
                    WorkspaceVerificationPhaseStatus.Passed,
                    ExitCode: 0,
                    DurationMs: phase1Sw.ElapsedMilliseconds,
                    Command: $"git worktree add --detach verify {baseBranch}",
                    Summary: Redact($"Checked out detached verify worktree at {shaDisplay} (branch '{baseBranch}').")));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                phase1Sw.Stop();
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.WorktreeCheckout,
                    Phase1Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase1Sw.ElapsedMilliseconds,
                    Command: $"git worktree add --detach verify {baseBranch}",
                    Summary: Redact($"Failed to prepare detached verification worktree: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            // Build dedicated non-task, non-triage verification scope.
            verifyScope = BuildVerificationScope(workspace, verifyWorktreePath);
            resolvedContainerName = ContainerMountAndDriftBuilder.ResolveContainerName(verifyScope);
            var executionWorkDir = workspace.ExecutionMode == ExecutionMode.ContainerSandbox
                ? SandboxMountTable.WorkspaceVerifyVirtualPath
                : verifyWorktreePath;
            var hostVerifyDir = ResolveHostAccessibleVerifyDirectory(verifyScope, verifyWorktreePath, workspace);
            var configRoot = Directory.Exists(hostVerifyDir) ? hostVerifyDir : workspace.RepositoryPath;
            var projectConfig = CodeStackPresets.ResolveConfig(configRoot, logger: _logger);

            // ---- Phase 2: Container & Environment Doctor ----
            var phase2Sw = Stopwatch.StartNew();
            IExecutionEnvironment verifyEnv;
            try
            {
                verifyEnv = await _executionEnvironmentProvider.GetEnvironmentAsync(verifyScope, cancellationToken)
                    ?? throw new InvalidOperationException($"No execution environment could be resolved for workspace #{workspace.Id} verification scope.");

                if (verifyEnv is NightCodeForgeContainerExecutor containerExecutor)
                {
                    resolvedContainerImage = containerExecutor.Options.ContainerImage ?? resolvedContainerImage;
                    resolvedContainerName = containerExecutor.Options.ContainerNameOrId ?? resolvedContainerName;
                }

                var doctorChecks = await _diagnosticShellService.RunEnvironmentDoctorForScopeAsync(verifyScope, cancellationToken);
                phase2Sw.Stop();

                var failedChecks = doctorChecks.Where(c => c.Status == DoctorCheckStatus.Failed).ToList();
                var warningChecks = doctorChecks.Where(c => c.Status == DoctorCheckStatus.Warning).ToList();
                if (warningChecks.Count > 0)
                {
                    hasWarnings = true;
                }

                if (failedChecks.Count > 0)
                {
                    var failDetails = string.Join("\n", failedChecks.Select(c =>
                        $"[{c.Category}] {c.Name}: {c.Summary}{(string.IsNullOrWhiteSpace(c.DiagnosticOutput) ? string.Empty : $" | {c.DiagnosticOutput}")}"));

                    phases.Add(new WorkspaceVerificationPhaseResult(
                        WorkspaceVerificationPhaseKind.EnvironmentDoctor,
                        Phase2Name,
                        WorkspaceVerificationPhaseStatus.Failed,
                        ExitCode: 1,
                        DurationMs: phase2Sw.ElapsedMilliseconds,
                        Command: "doctor",
                        Summary: Redact($"{failedChecks.Count} critical environment check(s) failed."),
                        StderrTail: RedactTail(failDetails)));

                    return await FinalizeAndPersistAsync(
                        workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                        resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                        phases, testSummary, timedOut, dockerUnavailable);
                }

                var doctorPhaseStatus = warningChecks.Count > 0
                    ? WorkspaceVerificationPhaseStatus.Warning
                    : WorkspaceVerificationPhaseStatus.Passed;
                var doctorSummary = warningChecks.Count > 0
                    ? $"Passed with {warningChecks.Count} warning(s) across {doctorChecks.Count} check(s)."
                    : $"All {doctorChecks.Count} environment check(s) passed.";
                var doctorWarnDetail = warningChecks.Count > 0
                    ? RedactTail(string.Join("\n", warningChecks.Select(c => $"[{c.Category}] {c.Name}: {c.Summary}")))
                    : null;

                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.EnvironmentDoctor,
                    Phase2Name,
                    doctorPhaseStatus,
                    ExitCode: 0,
                    DurationMs: phase2Sw.ElapsedMilliseconds,
                    Command: "doctor",
                    Summary: Redact(doctorSummary),
                    StdoutTail: doctorWarnDetail));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DockerUnavailableException ex)
            {
                phase2Sw.Stop();
                dockerUnavailable = true;
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.EnvironmentDoctor,
                    Phase2Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase2Sw.ElapsedMilliseconds,
                    Command: "doctor",
                    Summary: Redact($"Container runtime unavailable: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }
            catch (Exception ex)
            {
                phase2Sw.Stop();
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.EnvironmentDoctor,
                    Phase2Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase2Sw.ElapsedMilliseconds,
                    Command: "doctor",
                    Summary: Redact($"Environment readiness check failed: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            var dotnetEnv = DotNetCliEnvironmentConstants.CreateHygieneEnvironment();

            // ---- Phase 3: Deterministic Build Gate ----
            var rawBuildCommand = projectConfig.BuildCommand ?? DeterministicStageConstants.DefaultBuildCommand;
            var buildCommand = ApplyBuildHygieneOptions(rawBuildCommand);
            var buildTimeout = request.TimeoutSeconds
                ?? workspace.BuildTimeoutSeconds
                ?? projectConfig.BuildTimeoutSeconds
                ?? WorkflowDefaults.DefaultBuildTimeoutSeconds;

            var phase3Sw = Stopwatch.StartNew();
            CommandResult buildResult;
            try
            {
                buildResult = await verifyEnv.ExecuteAsync(
                    buildCommand,
                    executionWorkDir,
                    timeoutSeconds: buildTimeout,
                    environmentVariables: dotnetEnv,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DockerUnavailableException ex)
            {
                phase3Sw.Stop();
                dockerUnavailable = true;
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Build,
                    Phase3Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase3Sw.ElapsedMilliseconds,
                    Command: buildCommand,
                    Summary: Redact($"Container runtime unavailable during build: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }
            catch (Exception ex)
            {
                phase3Sw.Stop();
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Build,
                    Phase3Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase3Sw.ElapsedMilliseconds,
                    Command: buildCommand,
                    Summary: Redact($"Build execution failed: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }
            phase3Sw.Stop();

            var buildTimedOut = buildResult.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode;
            if (!buildResult.Success)
            {
                timedOut = timedOut || buildTimedOut;
                var buildFailSummary = buildTimedOut
                    ? $"Build timed out after {buildTimeout}s."
                    : $"Build failed with exit code {buildResult.ExitCode}.";

                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Build,
                    Phase3Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: buildResult.ExitCode,
                    DurationMs: phase3Sw.ElapsedMilliseconds,
                    Command: buildCommand,
                    Summary: Redact(buildFailSummary),
                    StdoutTail: RedactTail(buildResult.StandardOutput),
                    StderrTail: RedactTail(buildResult.StandardError)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            phases.Add(new WorkspaceVerificationPhaseResult(
                WorkspaceVerificationPhaseKind.Build,
                Phase3Name,
                WorkspaceVerificationPhaseStatus.Passed,
                ExitCode: buildResult.ExitCode,
                DurationMs: phase3Sw.ElapsedMilliseconds,
                Command: buildCommand,
                Summary: "Build succeeded.",
                StdoutTail: RedactTail(buildResult.StandardOutput),
                StderrTail: RedactTail(buildResult.StandardError)));

            // ---- Phase 4: Deterministic Fast Test Gate ----
            if (request.SkipTests)
            {
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Test,
                    Phase4Name,
                    WorkspaceVerificationPhaseStatus.Skipped,
                    ExitCode: null,
                    DurationMs: 0,
                    Command: null,
                    Summary: SkippedTestsSummary));

                var skipStatus = hasWarnings
                    ? WorkspaceVerificationStatus.PassedWithWarnings
                    : WorkspaceVerificationStatus.Passed;
                return await FinalizeAndPersistAsync(
                    workspace, skipStatus, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            var rawTestCommand = projectConfig.TestCommand ?? DeterministicStageConstants.DefaultTestCommand;
            var (testCommand, usedFastFilter) = ApplyFastTestOptions(rawTestCommand);
            var allowNoTests = projectConfig.AllowNoTests == true;
            var testTimeout = request.TimeoutSeconds
                ?? workspace.TestTimeoutSeconds
                ?? projectConfig.TestTimeoutSeconds
                ?? WorkflowDefaults.DefaultTestTimeoutSeconds;

            var testStartUtc = DateTime.UtcNow;
            var phase4Sw = Stopwatch.StartNew();
            CommandResult testResult;
            try
            {
                testResult = await verifyEnv.ExecuteAsync(
                    testCommand,
                    executionWorkDir,
                    timeoutSeconds: testTimeout,
                    environmentVariables: dotnetEnv,
                    cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DockerUnavailableException ex)
            {
                phase4Sw.Stop();
                dockerUnavailable = true;
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Test,
                    Phase4Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase4Sw.ElapsedMilliseconds,
                    Command: testCommand,
                    Summary: Redact($"Container runtime unavailable during tests: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }
            catch (Exception ex)
            {
                phase4Sw.Stop();
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Test,
                    Phase4Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: 1,
                    DurationMs: phase4Sw.ElapsedMilliseconds,
                    Command: testCommand,
                    Summary: Redact($"Test execution failed: {ex.Message}"),
                    StderrTail: RedactTail(ex.Message)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }
            phase4Sw.Stop();

            var combinedTestOutput = string.IsNullOrWhiteSpace(testResult.StandardError)
                ? testResult.StandardOutput
                : $"{testResult.StandardOutput}\n{testResult.StandardError}";

            var (totalTests, passedTests, failedTests) = ParseTestMetrics(hostVerifyDir, testStartUtc, combinedTestOutput);
            testSummary = new WorkspaceVerificationTestSummary(totalTests, passedTests, failedTests, allowNoTests, usedFastFilter);

            var testTimedOut = testResult.ExitCode == WorkflowDefaults.ProcessTimeoutExitCode;
            if (testTimedOut)
            {
                timedOut = true;
                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Test,
                    Phase4Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: testResult.ExitCode,
                    DurationMs: phase4Sw.ElapsedMilliseconds,
                    Command: testCommand,
                    Summary: Redact($"Fast tests timed out after {testTimeout}s."),
                    StdoutTail: RedactTail(testResult.StandardOutput),
                    StderrTail: RedactTail(testResult.StandardError)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            if (!testResult.Success || failedTests > 0)
            {
                var failSummary = failedTests > 0
                    ? $"Tests failed: {failedTests} failed out of {totalTests} executed."
                    : $"Test command failed with exit code {testResult.ExitCode}.";

                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Test,
                    Phase4Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: testResult.ExitCode,
                    DurationMs: phase4Sw.ElapsedMilliseconds,
                    Command: testCommand,
                    Summary: Redact(failSummary),
                    StdoutTail: RedactTail(testResult.StandardOutput),
                    StderrTail: RedactTail(testResult.StandardError)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            if (totalTests == 0)
            {
                if (allowNoTests)
                {
                    hasWarnings = true;
                    phases.Add(new WorkspaceVerificationPhaseResult(
                        WorkspaceVerificationPhaseKind.Test,
                        Phase4Name,
                        WorkspaceVerificationPhaseStatus.Warning,
                        ExitCode: testResult.ExitCode,
                        DurationMs: phase4Sw.ElapsedMilliseconds,
                        Command: testCommand,
                        Summary: "0 tests executed (allowed by allowNoTests: true).",
                        StdoutTail: RedactTail(testResult.StandardOutput),
                        StderrTail: RedactTail(testResult.StandardError)));

                    return await FinalizeAndPersistAsync(
                        workspace, WorkspaceVerificationStatus.PassedWithWarnings, verifiedAtUtc, baseBranch, verifiedCommitSha,
                        resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                        phases, testSummary, timedOut, dockerUnavailable);
                }

                phases.Add(new WorkspaceVerificationPhaseResult(
                    WorkspaceVerificationPhaseKind.Test,
                    Phase4Name,
                    WorkspaceVerificationPhaseStatus.Failed,
                    ExitCode: testResult.ExitCode,
                    DurationMs: phase4Sw.ElapsedMilliseconds,
                    Command: testCommand,
                    Summary: "0 tests executed and allowNoTests is false.",
                    StdoutTail: RedactTail(testResult.StandardOutput),
                    StderrTail: RedactTail(testResult.StandardError)));

                return await FinalizeAndPersistAsync(
                    workspace, WorkspaceVerificationStatus.Failed, verifiedAtUtc, baseBranch, verifiedCommitSha,
                    resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                    phases, testSummary, timedOut, dockerUnavailable);
            }

            phases.Add(new WorkspaceVerificationPhaseResult(
                WorkspaceVerificationPhaseKind.Test,
                Phase4Name,
                WorkspaceVerificationPhaseStatus.Passed,
                ExitCode: testResult.ExitCode,
                DurationMs: phase4Sw.ElapsedMilliseconds,
                Command: testCommand,
                Summary: $"{passedTests}/{totalTests} test(s) passed.",
                StdoutTail: RedactTail(testResult.StandardOutput),
                StderrTail: RedactTail(testResult.StandardError)));

            var finalStatus = hasWarnings
                ? WorkspaceVerificationStatus.PassedWithWarnings
                : WorkspaceVerificationStatus.Passed;

            return await FinalizeAndPersistAsync(
                workspace, finalStatus, verifiedAtUtc, baseBranch, verifiedCommitSha,
                resolvedContainerImage, resolvedContainerName, request.SkipTests, totalStopwatch,
                phases, testSummary, timedOut, dockerUnavailable);
        }
        finally
        {
            if (verifyScope != null)
            {
                try
                {
                    await _executionEnvironmentProvider.CleanupScopeEnvironmentAsync(verifyScope, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to clean up verification sandbox scope '{ScopeKey}' for Workspace #{WorkspaceId}.",
                        verifyScope.ScopeCacheKey,
                        workspace.Id);
                }
            }

            if (worktreeAttempted)
            {
                try
                {
                    await _gitWorkspaceManager.RemoveWorkspaceVerificationWorktreeAsync(workspace, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to remove verification worktree for Workspace #{WorkspaceId}.",
                        workspace.Id);
                }
            }
        }
    }

    internal static string ApplyBuildHygieneOptions(string buildCommand)
    {
        if (!DotNetCliCommandHelper.IsSingleDotNetSubcommand(buildCommand, "build"))
        {
            return buildCommand;
        }

        var optionsToInsert = new List<string>(2);
        if (!DotNetCliCommandHelper.ContainsOptionBeforeSeparator(buildCommand, "--no-incremental"))
        {
            optionsToInsert.Add("--no-incremental");
        }

        if (!DotNetCliCommandHelper.ContainsOptionBeforeSeparator(buildCommand, "--nologo"))
        {
            optionsToInsert.Add("--nologo");
        }

        return optionsToInsert.Count > 0
            ? DotNetCliCommandHelper.InsertOptionsBeforeSeparator(buildCommand, optionsToInsert)
            : buildCommand;
    }

    internal static (string Command, bool UsedFastCategoryFilter) ApplyFastTestOptions(string testCommand)
    {
        if (!DotNetCliCommandHelper.IsSingleDotNetSubcommand(testCommand, "test") ||
            DotNetCliCommandHelper.IsDotNetMtpTestCommand(testCommand))
        {
            return (testCommand, false);
        }

        var optionsToInsert = new List<string>(2);
        var appliedFilter = false;
        if (!DotNetCliCommandHelper.ContainsOptionBeforeSeparator(testCommand, "--filter"))
        {
            optionsToInsert.Add($"--filter \"{WorkflowDefaults.FastTestCategoryFilter}\"");
            appliedFilter = true;
        }
        else if (testCommand.Contains(WorkflowDefaults.FastTestCategoryFilter, StringComparison.OrdinalIgnoreCase))
        {
            appliedFilter = true;
        }

        if (!DotNetCliCommandHelper.ContainsOptionBeforeSeparator(testCommand, "--nologo"))
        {
            optionsToInsert.Add("--nologo");
        }

        var finalCommand = optionsToInsert.Count > 0
            ? DotNetCliCommandHelper.InsertOptionsBeforeSeparator(testCommand, optionsToInsert)
            : testCommand;
        return (finalCommand, appliedFilter);
    }

    private SandboxScopeDescriptor BuildVerificationScope(Workspace workspace, string verifyWorktreePath)
    {
        var baseScope = _containerEnvironmentFactory.BuildWorkspaceScope(workspace, SandboxSecurityTier.Standard, effectiveTaskId: null);
        var rawBaseName = !string.IsNullOrWhiteSpace(workspace.ContainerName)
            ? workspace.ContainerName.Trim()
            : (!string.IsNullOrWhiteSpace(baseScope.ContainerName)
                ? baseScope.ContainerName.Trim()
                : $"{SandboxScopeDescriptor.DefaultContainerNamePrefix}{workspace.Id}");
        var verifyContainerName = SandboxScopeDescriptor.BuildVerifyContainerBaseName(rawBaseName);
        var verifyCacheKey = SandboxScopeDescriptor.BuildVerifyCacheKey(workspace.Id, SandboxSecurityTier.Standard);

        var cloneEntry = baseScope.MountTable.Entries.FirstOrDefault(e =>
            string.Equals(e.VirtualSubPath, CloneSubPath, StringComparison.OrdinalIgnoreCase));
        var skillsEntry = baseScope.MountTable.Entries.FirstOrDefault(e =>
            string.Equals(VirtualMountEntry.NormalizeVirtualPath(e.VirtualMountPath), SandboxMountTable.GlobalSkillsVirtualPath, StringComparison.OrdinalIgnoreCase));
        var attachmentsEntry = baseScope.MountTable.Entries.FirstOrDefault(e =>
            string.Equals(VirtualMountEntry.NormalizeVirtualPath(e.VirtualMountPath), AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase));

        var hostVerifyDir = ResolveSiblingVerifyHostPath(cloneEntry?.HostDirectoryPath, verifyWorktreePath);
        var wslVerifyDir = !string.IsNullOrWhiteSpace(verifyWorktreePath)
            ? VirtualMountEntry.ToDefaultWslPath(verifyWorktreePath)
            : ResolveSiblingVerifyWslPath(cloneEntry?.WslTargetDirectoryPath);

        var additionalEntries = baseScope.MountTable.Entries
            .Where(e =>
                !string.IsNullOrWhiteSpace(e.VirtualSubPath) &&
                !string.Equals(e.VirtualSubPath, CloneSubPath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(e.VirtualSubPath, SandboxScopeDescriptor.VerifyWorktreeDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(VirtualMountEntry.NormalizeVirtualPath(e.VirtualMountPath), SandboxMountTable.GlobalSkillsVirtualPath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(VirtualMountEntry.NormalizeVirtualPath(e.VirtualMountPath), AttachmentConstants.VirtualAttachmentsMountPath, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var verifyMountTable = SandboxMountTable.ForWorkspaceVerification(
            hostVerifyDirectory: hostVerifyDir,
            wslVerifyDirectory: wslVerifyDir,
            hostCloneDirectory: cloneEntry?.HostDirectoryPath ?? baseScope.CanonicalClonePath,
            wslCloneDirectory: cloneEntry?.WslTargetDirectoryPath,
            hostTmpDirectory: baseScope.MountTable.SandboxTmpMount?.HostDirectoryPath,
            wslTmpDirectory: baseScope.MountTable.SandboxTmpMount?.WslTargetDirectoryPath,
            hostSkillsDirectory: skillsEntry?.HostDirectoryPath,
            wslSkillsDirectory: skillsEntry?.WslTargetDirectoryPath,
            hostAttachmentsDirectory: attachmentsEntry?.HostDirectoryPath,
            wslAttachmentsDirectory: attachmentsEntry?.WslTargetDirectoryPath,
            additionalEntries: additionalEntries);

        return baseScope with
        {
            ScopeKind = SandboxScopeKind.WorkspaceClone,
            TaskId = null,
            SecurityTier = SandboxSecurityTier.Standard,
            ContainerName = verifyContainerName,
            ScopeCacheKey = verifyCacheKey,
            DefaultWorkingDirectory = SandboxMountTable.WorkspaceVerifyVirtualPath,
            MountTable = verifyMountTable,
            ProtectCloneWorkingTree = true
        };
    }

    private static string ResolveHostAccessibleVerifyDirectory(
        SandboxScopeDescriptor verifyScope,
        string verifyWorktreePath,
        Workspace workspace)
    {
        if (verifyScope.MountTable.TryMatchLongestPrefix(SandboxMountTable.WorkspaceVerifyVirtualPath, out var entry, out _) &&
            entry != null &&
            !string.IsNullOrWhiteSpace(entry.HostDirectoryPath) &&
            Directory.Exists(entry.HostDirectoryPath))
        {
            return entry.HostDirectoryPath;
        }

        if (!string.IsNullOrWhiteSpace(verifyWorktreePath) && Directory.Exists(verifyWorktreePath))
        {
            return verifyWorktreePath;
        }

        return workspace.RepositoryPath;
    }

    private static string ResolveSiblingVerifyHostPath(string? cloneHostPath, string fallbackVerifyPath)
    {
        if (!string.IsNullOrWhiteSpace(cloneHostPath))
        {
            var trimmed = cloneHostPath.TrimEnd('/', '\\');
            var parent = Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                var combined = Path.Combine(parent, SandboxScopeDescriptor.VerifyWorktreeDirectoryName);
                return cloneHostPath.Contains('/') && !cloneHostPath.Contains('\\')
                    ? combined.Replace('\\', '/')
                    : combined;
            }
        }

        return fallbackVerifyPath;
    }

    private static string? ResolveSiblingVerifyWslPath(string? cloneWslPath)
    {
        if (string.IsNullOrWhiteSpace(cloneWslPath))
        {
            return null;
        }

        var normalized = cloneWslPath.Replace('\\', '/').TrimEnd('/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash > 0
            ? $"{normalized[..lastSlash]}/{SandboxScopeDescriptor.VerifyWorktreeDirectoryName}"
            : null;
    }

    private (int Total, int Passed, int Failed) ParseTestMetrics(
        string hostArtifactsDir,
        DateTime testStartUtc,
        string combinedOutput)
    {
        var trxMetrics = TestDiagnosticsParser.ParseFreshTrxFiles(hostArtifactsDir, testStartUtc, _logger);
        if (trxMetrics != null && trxMetrics.Total > 0)
        {
            return (trxMetrics.Total, trxMetrics.Passed, trxMetrics.Failed);
        }

        var total = 0;
        var passed = 0;
        var failed = 0;

        var summaryMatches = VsTestGlobalSummaryRegex().Matches(combinedOutput);
        if (summaryMatches.Count > 0)
        {
            foreach (Match m in summaryMatches)
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
                    total += t;
                if (int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
                    passed += p;
                if (int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f))
                    failed += f;
            }

            return (total, passed, failed);
        }

        foreach (Match match in TotalTestsRegex().Matches(combinedOutput))
        {
            var val = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(g => !string.IsNullOrEmpty(g.Value))?.Value;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t))
                total += t;
        }

        foreach (Match match in PassedTestsRegex().Matches(combinedOutput))
        {
            var val = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(g => !string.IsNullOrEmpty(g.Value))?.Value;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
                passed += p;
        }

        foreach (Match match in FailedTestsRegex().Matches(combinedOutput))
        {
            var val = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(g => !string.IsNullOrEmpty(g.Value))?.Value;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f))
                failed += f;
        }

        if (total == 0 && (passed > 0 || failed > 0))
        {
            total = passed + failed;
        }

        return (total, passed, failed);
    }

    private async Task<WorkspaceVerificationResult> FinalizeAndPersistAsync(
        Workspace workspace,
        WorkspaceVerificationStatus status,
        DateTime verifiedAtUtc,
        string baseBranch,
        string? verifiedCommitSha,
        string? containerImage,
        string? containerName,
        bool skipTests,
        Stopwatch totalStopwatch,
        List<WorkspaceVerificationPhaseResult> phases,
        WorkspaceVerificationTestSummary? testSummary,
        bool timedOut,
        bool dockerUnavailable)
    {
        totalStopwatch.Stop();
        var hints = WorkspaceVerificationRemediationHelper.BuildHints(phases, testSummary, timedOut, dockerUnavailable)
            .Select(Redact)
            .ToList();

        var summary = BuildSummaryText(status, phases, testSummary, skipTests);
        var boundedSummary = BoundLength(Redact(summary), WorkspaceVerificationConstants.MaxVerificationSummaryLength);
        var boundedSha = !string.IsNullOrWhiteSpace(verifiedCommitSha)
            ? BoundLength(verifiedCommitSha.Trim(), WorkspaceVerificationConstants.MaxVerifiedCommitShaLength)
            : null;

        workspace.LastVerifiedAtUtc = verifiedAtUtc;
        workspace.LastVerifiedCommitSha = boundedSha;
        workspace.LastVerificationStatus = status;
        workspace.LastVerificationSummary = boundedSummary;

        try
        {
            await _workspaceRepository.UpdateAsync(workspace, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist verification result for Workspace #{WorkspaceId}.", workspace.Id);
        }

        return new WorkspaceVerificationResult(
            WorkspaceId: workspace.Id,
            WorkspaceName: Redact(workspace.Name),
            Status: status,
            VerifiedAtUtc: verifiedAtUtc,
            BaseBranch: baseBranch,
            VerifiedCommitSha: boundedSha,
            ContainerImage: containerImage,
            ContainerName: containerName,
            ExecutionMode: workspace.ExecutionMode.ToString(),
            SkipTests: skipTests,
            TotalDurationMs: totalStopwatch.ElapsedMilliseconds,
            Summary: boundedSummary,
            Phases: phases,
            TestSummary: testSummary,
            RemediationHints: hints);
    }

    private static string BuildSummaryText(
        WorkspaceVerificationStatus status,
        IReadOnlyList<WorkspaceVerificationPhaseResult> phases,
        WorkspaceVerificationTestSummary? testSummary,
        bool skipTests)
    {
        var failed = phases.FirstOrDefault(p => p.Status == WorkspaceVerificationPhaseStatus.Failed);
        if (failed != null)
        {
            return $"{failed.Name} failed: {failed.Summary}";
        }

        if (status == WorkspaceVerificationStatus.PassedWithWarnings)
        {
            var warning = phases.FirstOrDefault(p => p.Status == WorkspaceVerificationPhaseStatus.Warning);
            return warning != null
                ? $"Passed with warnings ({warning.Name}: {warning.Summary})"
                : "Passed with warnings.";
        }

        if (skipTests)
        {
            return "Build verified (tests skipped).";
        }

        return testSummary is { Total: > 0 }
            ? $"Build and fast tests passed ({testSummary.Passed}/{testSummary.Total} tests)."
            : "Build and fast tests passed.";
    }

    private string Redact(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : (_secretRedactor.Redact(text) ?? string.Empty);

    private string? RedactTail(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var redacted = _secretRedactor.Redact(text.Trim()) ?? string.Empty;
        if (redacted.Length <= WorkspaceVerificationConstants.MaxOutputTailLength)
        {
            return redacted;
        }

        return redacted[^WorkspaceVerificationConstants.MaxOutputTailLength..];
    }

    private static string BoundLength(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];
}
