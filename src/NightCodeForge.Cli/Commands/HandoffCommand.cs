using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Cli.Handoff;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Commands;

/// <summary>
/// Implements <c>ncf handoff</c> subcommands: <c>status</c>, <c>export</c>, <c>import</c>, <c>bindings</c>, and <c>reclaim</c>.
/// </summary>
public sealed class HandoffCommand
{
    private const int ExitCodeSuccess = 0;
    private const int ExitCodeFailure = 1;
    private const int ExitCodeUsageOrConfigError = 2;
    private const string ReclaimConfirmationToken = "reclaim";
    private const string LiveWebInstanceBlockerCode = "LiveWebInstance";
    private const string BindingStatusOk = "OK";
    private const string BindingStatusRelativePath = "RELATIVE_PATH";
    private const string BindingStatusMissingDir = "MISSING_DIR";
    private const string BindingStatusNotGitRepo = "NOT_GIT_REPO";

    private readonly IProcessLivenessChecker _livenessChecker;
    private readonly Func<string, string?> _getEnv;
    private readonly string? _workingDirectory;
    private readonly Action<IServiceCollection>? _serviceOverrides;
    private readonly Func<string>? _confirmReader;

    public HandoffCommand(
        IProcessLivenessChecker livenessChecker,
        Func<string, string?> getEnv,
        string? workingDirectory,
        Action<IServiceCollection>? serviceOverrides,
        Func<string>? confirmReader)
    {
        _livenessChecker = livenessChecker ?? throw new ArgumentNullException(nameof(livenessChecker));
        _getEnv = getEnv ?? throw new ArgumentNullException(nameof(getEnv));
        _workingDirectory = workingDirectory;
        _serviceOverrides = serviceOverrides;
        _confirmReader = confirmReader;
    }

    public HandoffCommand()
        : this(
            new SystemProcessLivenessChecker(),
            Environment.GetEnvironmentVariable,
            workingDirectory: null,
            serviceOverrides: null,
            confirmReader: null)
    {
    }

    public async Task<int> ExecuteAsync(
        HandoffOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        HandoffResolvedInstance instance;
        try
        {
            instance = HandoffCliInstanceResolver.Resolve(options.InstallDir, _getEnv, _workingDirectory);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException or NotSupportedException or FormatException)
        {
            writeError($"[ncf] Error: {ex.Message}");
            return ExitCodeUsageOrConfigError;
        }

        using (instance)
        {
            var isWebLive = HandoffCliInstanceResolver.IsLiveWebInstanceRunning(instance, _livenessChecker, out var liveState);

            try
            {
                await using var provider = HandoffCliServiceProviderFactory.Create(instance, _serviceOverrides);
                await using var scope = provider.CreateAsyncScope();

                return options.Subcommand switch
                {
                    HandoffSubcommand.Status => await ExecuteStatusAsync(instance, isWebLive, liveState, scope.ServiceProvider, writeLine, cancellationToken).ConfigureAwait(false),
                    HandoffSubcommand.Bindings => await ExecuteBindingsAsync(instance, scope.ServiceProvider, writeLine, cancellationToken).ConfigureAwait(false),
                    HandoffSubcommand.Export => await ExecuteExportAsync(instance, isWebLive, liveState, options, scope.ServiceProvider, writeLine, writeError, cancellationToken).ConfigureAwait(false),
                    HandoffSubcommand.Import => await ExecuteImportAsync(instance, isWebLive, liveState, options, scope.ServiceProvider, writeLine, writeError, cancellationToken).ConfigureAwait(false),
                    HandoffSubcommand.Reclaim => ExecuteReclaim(instance, isWebLive, liveState, options, scope.ServiceProvider, writeLine, writeError),
                    _ => ExitCodeUsageOrConfigError
                };
            }
            catch (HandoffSchemaIncompatibleException ex)
            {
                writeError($"[ncf] Schema incompatible: {ex.Message}");
                writeError("[ncf] Open the NightCodeForge Installer Maintenance Hub and run 'Upgrade All Components' so both machines are on matching versions.");
                return ExitCodeFailure;
            }
            catch (HandoffOverwriteConfirmationRequiredException ex)
            {
                writeError($"[ncf] {ex.Message}");
                writeError("[ncf] Re-run with '--force-overwrite-active' if you intentionally want to replace this Active non-empty database.");
                return ExitCodeFailure;
            }
            catch (HandoffBindingException ex)
            {
                writeError($"[ncf] Workspace binding error: {ex.Message}");
                writeError("[ncf] Re-run with '--auto-bind --default-repo-root <path>' or configure 'config/machine-bindings.json'.");
                return ExitCodeFailure;
            }
            catch (HandoffException ex)
            {
                writeError($"[ncf] Handoff failed: {ex.Message}");
                return ExitCodeFailure;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or SqliteException)
            {
                writeError($"[ncf] Error: {ex.Message}");
                return ExitCodeFailure;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
            }
        }
    }

    private static async Task<int> ExecuteStatusAsync(
        HandoffResolvedInstance instance,
        bool isWebLive,
        InstanceLifecycleState? liveState,
        IServiceProvider sp,
        Action<string> writeLine,
        CancellationToken cancellationToken)
    {
        var ownershipStore = sp.GetRequiredService<IInstanceOwnershipStore>();
        var bindingsStore = sp.GetRequiredService<IMachineBindingsStore>();
        var classifier = sp.GetRequiredService<ITargetDatabaseClassifier>();
        var pauseProbe = sp.GetRequiredService<IOperationsPauseProbe>();
        var preflightService = sp.GetRequiredService<IHandoffPreflightService>();

        var ownership = ownershipStore.GetCurrent();
        var bindings = bindingsStore.Load();
        var dbClassification = await classifier.ClassifyAsync(instance.DefaultConnectionString, cancellationToken).ConfigureAwait(false);
        var pendingMarker = HandoffStartupCoordinator.TryReadPendingMarker(instance.InstallRoot);

        writeLine($"Install Root:      {instance.InstallRoot}");
        writeLine($"Web Instance:      {(isWebLive && liveState != null ? $"Running (PID {liveState.ProcessId}, Session {liveState.SessionId})" : "Stopped")}");
        writeLine($"Ownership State:   {ownership.State}");
        if (ownership.State == InstanceOwnershipState.Standby)
        {
            writeLine($"Handed Off To:     {ownership.TargetPeerLabel ?? "(unspecified)"} at {ownership.HandedOffAtUtc?.ToString("O") ?? "unknown"}");
        }
        writeLine($"Database State:    {dbClassification.State} ({dbClassification.WorkspaceCount} workspace(s), {dbClassification.TaskCount} task(s))");
        writeLine($"Pending Swap:      {(pendingMarker != null ? $"Yes (Bundle {pendingMarker.BundleId})" : "None")}");
        writeLine($"Machine Bindings:  {bindings.Workspaces.Count} workspace(s), DefaultRoot={bindings.DefaultRepositoryRoot ?? "(unset)"}, RoutingOverride={bindings.RoutingTargetOverride}");

        if (dbClassification.State != TargetDatabaseState.NoDatabase)
        {
            try
            {
                var isPaused = await pauseProbe.IsPausedAsync(cancellationToken).ConfigureAwait(false);
                writeLine($"Operations Paused: {isPaused}");
            }
            catch (SqliteException)
            {
                writeLine("Operations Paused: unknown (uninitialized or unmigrated database)");
            }
        }

        if (isWebLive)
        {
            writeLine("Export Ready:      False");
            writeLine("Blockers:");
            writeLine($"  - [{LiveWebInstanceBlockerCode}] {BuildLiveInstanceBlockedMessage("ncf handoff export", liveState, "Live worker/Hangfire/Ideation state must be verified and exported from /handoff in the Web UI.")}");
        }
        else if (dbClassification.State != TargetDatabaseState.NoDatabase)
        {
            try
            {
                var preflight = await preflightService.VerifyExportReadinessAsync(cancellationToken).ConfigureAwait(false);
                writeLine($"Export Ready:      {preflight.IsReady}");
                if (preflight.Blockers.Count > 0)
                {
                    writeLine("Blockers:");
                    foreach (var blocker in preflight.Blockers)
                    {
                        writeLine($"  - [{blocker.Code}] {blocker.Message}");
                    }
                }
            }
            catch (SqliteException ex)
            {
                writeLine("Export Ready:      False");
                writeLine("Blockers:");
                writeLine($"  - [UninitializedDatabase] Database schema is not initialized ({ex.Message}).");
            }
        }

        return ExitCodeSuccess;
    }

    private static async Task<int> ExecuteBindingsAsync(
        HandoffResolvedInstance instance,
        IServiceProvider sp,
        Action<string> writeLine,
        CancellationToken cancellationToken)
    {
        var bindingsStore = sp.GetRequiredService<IMachineBindingsStore>();
        var classifier = sp.GetRequiredService<ITargetDatabaseClassifier>();
        var doc = bindingsStore.Load();
        var dbInfo = await classifier.ClassifyAsync(instance.DefaultConnectionString, cancellationToken).ConfigureAwait(false);

        writeLine($"Bindings File:     {bindingsStore.FilePath}");
        writeLine($"Default Repo Root: {doc.DefaultRepositoryRoot ?? "(unset)"}");
        writeLine($"Routing Override:  {doc.RoutingTargetOverride}");

        var knownWorkspaces = new Dictionary<Guid, string>();
        if (dbInfo.WorkspaceCount > 0)
        {
            var repo = sp.GetRequiredService<IWorkspaceRepository>();
            var allWs = await repo.GetAllAsync(cancellationToken).ConfigureAwait(false);
            foreach (var ws in allWs)
            {
                knownWorkspaces[ws.Uid] = ws.Name;
            }
        }

        if (doc.Workspaces.Count == 0 && knownWorkspaces.Count == 0)
        {
            writeLine("No workspace bindings recorded yet.");
            return ExitCodeSuccess;
        }

        var allUids = doc.Workspaces.Keys.Union(knownWorkspaces.Keys).Distinct().ToList();
        var hasValidationIssue = false;

        foreach (var uid in allUids)
        {
            var name = knownWorkspaces.TryGetValue(uid, out var wsName) ? wsName : "(not in local DB)";
            if (!doc.Workspaces.TryGetValue(uid, out var binding))
            {
                hasValidationIssue = true;
                writeLine($"  [MISSING] {uid} ({name}): no local machine binding.");
                continue;
            }

            var isRooted = !string.IsNullOrWhiteSpace(binding.RepositoryPath) && Path.IsPathRooted(binding.RepositoryPath);
            var pathExists = isRooted && Directory.Exists(binding.RepositoryPath);
            var hasGit = pathExists && (Directory.Exists(Path.Combine(binding.RepositoryPath, ".git")) || File.Exists(Path.Combine(binding.RepositoryPath, ".git")));
            var status = !isRooted
                ? BindingStatusRelativePath
                : (!pathExists ? BindingStatusMissingDir : (!hasGit ? BindingStatusNotGitRepo : BindingStatusOk));
            if (status != BindingStatusOk)
            {
                hasValidationIssue = true;
            }

            writeLine($"  [{status}] {uid} ({name}) -> {binding.RepositoryPath} (WSL={binding.UseWslForContainers}, Distro={binding.WslDistribution ?? "default"})");
        }

        return hasValidationIssue ? ExitCodeFailure : ExitCodeSuccess;
    }

    private async Task<int> ExecuteExportAsync(
        HandoffResolvedInstance instance,
        bool isWebLive,
        InstanceLifecycleState? liveState,
        HandoffOptions options,
        IServiceProvider sp,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        if (isWebLive)
        {
            writeError(BuildLiveInstanceBlockedMessage("ncf handoff export", liveState, "Stop NightCodeForge Web first or export from /handoff in the Web UI."));
            return ExitCodeFailure;
        }

        var classifier = sp.GetRequiredService<ITargetDatabaseClassifier>();
        var dbClassification = await classifier.ClassifyAsync(instance.DefaultConnectionString, cancellationToken).ConfigureAwait(false);
        if (dbClassification.State == TargetDatabaseState.NoDatabase)
        {
            writeError($"[ncf] No database found at '{dbClassification.DatabasePath}'. Nothing to export.");
            return ExitCodeFailure;
        }

        var taildropService = sp.GetRequiredService<ITaildropTransferService>();
        string? validatedPeer = null;
        if (!string.IsNullOrWhiteSpace(options.SendToPeer))
        {
            validatedPeer = taildropService.ValidatePeerTarget(options.SendToPeer);
        }

        var outputPath = !string.IsNullOrWhiteSpace(options.OutputPath)
            ? ResolveCliPath(options.OutputPath)
            : Path.Combine(
                instance.InstallRoot,
                HandoffConstants.ExportsDirectoryName,
                $"handoff-{SanitizeFileSegment(Environment.MachineName)}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}{HandoffConstants.BundleFileExtension}");

        var bundleEngine = sp.GetRequiredService<IHandoffBundleEngine>();
        var ownershipStore = sp.GetRequiredService<IInstanceOwnershipStore>();
        var previousOwnership = ownershipStore.GetCurrent();

        var result = await bundleEngine.ExportBundleAsync(
            new HandoffExportRequest(
                OutputBundlePath: outputPath,
                DefaultDirtyTreePolicy: options.DirtyPolicy,
                IsBackupOnly: options.BackupOnly,
                TargetPeerLabel: validatedPeer),
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(validatedPeer))
        {
            try
            {
                await taildropService.SendBundleAsync(result.BundlePath, validatedPeer, cancellationToken).ConfigureAwait(false);
                writeLine($"Taildrop Send:     Sent to '{validatedPeer}'");
            }
            catch
            {
                if (result.EnteredStandby)
                {
                    ownershipStore.Save(previousOwnership);
                }

                throw;
            }
        }

        writeLine($"Bundle Exported:   {result.BundlePath}");
        writeLine($"Bundle ID:         {result.BundleId}");
        writeLine($"SHA-256:           {result.BundleSha256}");
        writeLine($"Size (bytes):      {result.BundleSizeBytes}");
        writeLine($"Workspaces:        {result.Manifest.Workspaces.Count}");
        writeLine($"Ownership State:   {(result.EnteredStandby ? nameof(InstanceOwnershipState.Standby) : previousOwnership.State.ToString())}");
        return ExitCodeSuccess;
    }

    private async Task<int> ExecuteImportAsync(
        HandoffResolvedInstance instance,
        bool isWebLive,
        InstanceLifecycleState? liveState,
        HandoffOptions options,
        IServiceProvider sp,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        if (isWebLive && !options.Stage)
        {
            writeError(BuildLiveInstanceBlockedMessage(
                "ncf handoff import",
                liveState,
                "Stop NightCodeForge Web first, pass '--stage' to stage the swap for next boot, or use /handoff?tab=import in the Web UI."));
            return ExitCodeFailure;
        }

        string? isolatedTaildropDir = null;
        try
        {
            string bundlePath;
            if (options.FromTaildrop)
            {
                var taildropService = sp.GetRequiredService<ITaildropTransferService>();
                isolatedTaildropDir = Path.Combine(
                    HandoffStartupCoordinator.GetStagingDirectoryPath(instance.InstallRoot),
                    HandoffConstants.TaildropIncomingDirectoryName,
                    $"run-{Guid.NewGuid():N}");
                var received = await taildropService.ReceiveBundlesAsync(isolatedTaildropDir, cancellationToken).ConfigureAwait(false);
                if (received.Count == 0)
                {
                    writeError($"[ncf] No '{HandoffConstants.BundleFileExtension}' bundles were found in Taildrop incoming queue.");
                    return ExitCodeFailure;
                }

                var newestBundle = received[0];
                if (newestBundle.Manifest == null)
                {
                    writeError($"[ncf] Received Taildrop bundle '{newestBundle.FileName}' failed inspection: {newestBundle.InspectionError}");
                    return ExitCodeFailure;
                }

                bundlePath = newestBundle.FilePath;
                writeLine($"Taildrop Bundle:   {bundlePath} (from {newestBundle.Manifest.SourceMachineName})");
            }
            else
            {
                bundlePath = ResolveCliPath(options.BundlePath!);
            }

            var normalizedDefaultRepoRoot = string.IsNullOrWhiteSpace(options.DefaultRepoRoot)
                ? null
                : ResolveCliPath(options.DefaultRepoRoot);

            var bundleEngine = sp.GetRequiredService<IHandoffBundleEngine>();
            var plan = await bundleEngine.PlanImportAsync(
                bundlePath,
                instance.DefaultConnectionString,
                defaultRepositoryRootOverride: normalizedDefaultRepoRoot,
                autoBindUsingDiscovery: options.AutoBind,
                explicitBindings: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            writeLine($"Source Machine:    {plan.Manifest.SourceMachineName} (Version {plan.Manifest.ApplicationVersion})");
            writeLine($"Target DB State:   {plan.DatabaseClassification.State} (Ownership: {plan.DatabaseClassification.OwnershipState})");

            if (!plan.IsSchemaCompatible)
            {
                var snapshotService = sp.GetRequiredService<ISqliteSnapshotService>();
                var latestLocal = snapshotService.GetKnownEfMigrationIds()
                    .OrderByDescending(id => id, StringComparer.Ordinal)
                    .FirstOrDefault();
                throw new HandoffSchemaIncompatibleException(plan.Manifest.LatestEfMigrationId, latestLocal);
            }

            var resolvedBindings = plan.WorkspacePlans
                .Where(p => p.ResolvedBinding != null)
                .ToDictionary(p => p.WorkspaceUid, p => p.ResolvedBinding!);

            var stagingDir = options.Stage
                ? Path.Combine(HandoffStartupCoordinator.GetStagingDirectoryPath(instance.InstallRoot), $"run-{plan.Manifest.BundleId:N}")
                : null;

            var result = await bundleEngine.ImportBundleAsync(
                new HandoffImportRequest(
                    BundlePath: bundlePath,
                    WorkspaceBindingsOverride: resolvedBindings,
                    DefaultRepositoryRootOverride: normalizedDefaultRepoRoot,
                    AutoBindUsingDiscovery: false,
                    AllowOverwriteActiveNonEmpty: options.ForceOverwriteActive,
                    KeepPausedAfterImport: !options.Resume,
                    StageOnly: options.Stage),
                instance.DefaultConnectionString,
                instance.HangfireConnectionString,
                stagingDir,
                cancellationToken).ConfigureAwait(false);

            if (options.Stage)
            {
                HandoffStartupCoordinator.WritePendingMarker(
                    instance.InstallRoot,
                    new HandoffPendingApplyMarker
                    {
                        BundleId = result.BundleId,
                        StagedDatabasePath = result.StagedDatabasePath ?? throw new InvalidOperationException("Staged database path missing."),
                        KeepPaused = !options.Resume,
                        SourceMachineName = result.Manifest.SourceMachineName,
                        BundleCreatedAtUtc = result.Manifest.CreatedAtUtc,
                        StagedAtUtc = DateTimeOffset.UtcNow,
                        WorkspaceCount = result.Manifest.Workspaces.Count,
                        HasLocalRoutingProfiles = result.Manifest.HasLocalRoutingProfiles
                    });

                writeLine($"Staged Swap:       {result.StagedDatabasePath}");
                writeLine($"Bindings Saved:    {result.AppliedBindings.Count} workspace(s)");
                writeLine("Next Step:         Restart NightCodeForge Web to apply the staged handoff database automatically.");
                return ExitCodeSuccess;
            }

            HandoffStartupCoordinator.ClearPendingApplyIfPresent(instance.InstallRoot, NullLogger.Instance);

            HandoffStartupCoordinator.WritePostImportBanner(
                instance.InstallRoot,
                new HandoffPostImportBannerState
                {
                    BundleId = result.BundleId,
                    SourceMachineName = result.Manifest.SourceMachineName,
                    ImportedAtUtc = DateTimeOffset.UtcNow,
                    WorkspaceCount = result.Manifest.Workspaces.Count,
                    HasLocalRoutingProfiles = result.Manifest.HasLocalRoutingProfiles,
                    KeptPaused = !options.Resume
                });

            writeLine($"Import Complete:   Bundle {result.BundleId} applied ({result.AppliedBindings.Count} workspace(s) bound).");
            if (!string.IsNullOrWhiteSpace(result.BackupDatabasePath))
            {
                writeLine($"Previous DB Bak:   {result.BackupDatabasePath}");
            }
            writeLine($"Operations Paused: {!options.Resume}");
            writeLine($"Ownership State:   {nameof(InstanceOwnershipState.Active)}");
            return ExitCodeSuccess;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(isolatedTaildropDir) && Directory.Exists(isolatedTaildropDir))
            {
                try
                {
                    Directory.Delete(isolatedTaildropDir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    writeError($"[ncf] Warning: Could not clean temporary Taildrop staging directory '{isolatedTaildropDir}': {ex.Message}");
                }
            }
        }
    }

    private int ExecuteReclaim(
        HandoffResolvedInstance instance,
        bool isWebLive,
        InstanceLifecycleState? liveState,
        HandoffOptions options,
        IServiceProvider sp,
        Action<string> writeLine,
        Action<string> writeError)
    {
        if (isWebLive)
        {
            writeError(BuildLiveInstanceBlockedMessage(
                "ncf handoff reclaim",
                liveState,
                "Stop NightCodeForge Web first or reclaim ownership from the Standby banner in the Web UI."));
            return ExitCodeFailure;
        }

        var ownershipStore = sp.GetRequiredService<IInstanceOwnershipStore>();
        var current = ownershipStore.GetCurrent();
        if (current.State == InstanceOwnershipState.Active)
        {
            writeLine("Instance ownership is already Active.");
            return ExitCodeSuccess;
        }

        var handedOffTimestamp = current.HandedOffAtUtc?.ToString("O") ?? "unknown";
        writeLine($"WARNING: Reclaiming ownership locally discards {current.State} ownership (currently handed off to '{current.TargetPeerLabel ?? "peer"}' at {handedOffTimestamp}).");
        writeLine("If that peer has un-exported work, resuming here may cause split-brain divergence.");

        if (!options.Force)
        {
            string? answer = null;
            if (_confirmReader != null)
            {
                answer = _confirmReader();
            }
            else if (!Console.IsInputRedirected)
            {
                Console.Write($"Type '{ReclaimConfirmationToken}' to confirm (or pass --force): ");
                answer = Console.ReadLine();
            }

            if (!string.Equals(answer?.Trim(), ReclaimConfirmationToken, StringComparison.OrdinalIgnoreCase))
            {
                writeError("[ncf] Reclaim aborted. Pass '--force' to confirm non-interactively.");
                return ExitCodeFailure;
            }
        }

        ownershipStore.ReclaimOwnership();
        writeLine($"Ownership reclaimed locally in '{instance.InstallRoot}'. State is now Active.");
        return ExitCodeSuccess;
    }

    private static string BuildLiveInstanceBlockedMessage(
        string commandName,
        InstanceLifecycleState? liveState,
        string guidance)
    {
        var pidDetail = liveState != null ? $" (PID {liveState.ProcessId})" : string.Empty;
        return $"[ncf] Refusing '{commandName}' because a live NightCodeForge Web instance{pidDetail} is running. {guidance}";
    }

    private string ResolveCliPath(string path)
    {
        var trimmed = path.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }

        var baseDir = !string.IsNullOrWhiteSpace(_workingDirectory)
            ? _workingDirectory
            : Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(baseDir, trimmed));
    }

    private static string SanitizeFileSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "machine" : cleaned;
    }
}
