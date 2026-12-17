using System.Runtime.InteropServices;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Services;

/// <summary>
/// Cohesive storage & infrastructure collaborators for <see cref="HandoffWebService"/>.
/// </summary>
public sealed class HandoffWebCollaborators
{
    public HandoffWebCollaborators(
        IHostEnvironment hostEnvironment,
        IHandoffBundleEngine bundleEngine,
        IHandoffPreflightService preflightService,
        ITaildropTransferService taildropService,
        IInstanceOwnershipStore ownershipStore,
        IMachineBindingsStore bindingsStore,
        IWslMetadataService wslMetadataService,
        IGitCliRunner gitCliRunner,
        ITailscaleServeService tailscaleServeService)
    {
        HostEnvironment = hostEnvironment ?? throw new ArgumentNullException(nameof(hostEnvironment));
        BundleEngine = bundleEngine ?? throw new ArgumentNullException(nameof(bundleEngine));
        PreflightService = preflightService ?? throw new ArgumentNullException(nameof(preflightService));
        TaildropService = taildropService ?? throw new ArgumentNullException(nameof(taildropService));
        OwnershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        BindingsStore = bindingsStore ?? throw new ArgumentNullException(nameof(bindingsStore));
        WslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        GitCliRunner = gitCliRunner ?? throw new ArgumentNullException(nameof(gitCliRunner));
        TailscaleServeService = tailscaleServeService ?? throw new ArgumentNullException(nameof(tailscaleServeService));
    }

    public IHostEnvironment HostEnvironment { get; }
    public IHandoffBundleEngine BundleEngine { get; }
    public IHandoffPreflightService PreflightService { get; }
    public ITaildropTransferService TaildropService { get; }
    public IInstanceOwnershipStore OwnershipStore { get; }
    public IMachineBindingsStore BindingsStore { get; }
    public IWslMetadataService WslMetadataService { get; }
    public IGitCliRunner GitCliRunner { get; }
    public ITailscaleServeService TailscaleServeService { get; }
}

public interface IHandoffWebService
{
    bool IsSupervisedByLauncher { get; }

    Task<HandoffExportPageSnapshot> GetExportPageSnapshotAsync(CancellationToken cancellationToken = default);

    Task<HandoffPreflightReport> PauseAndDrainAsync(CancellationToken cancellationToken = default);

    Task<HandoffWebExportResult> ExportAsync(HandoffWebExportRequest request, CancellationToken cancellationToken = default);

    Task<string> SaveUploadedBundleAsync(Stream content, string fileName, CancellationToken cancellationToken = default);

    Task<TaildropAvailability> ProbeTaildropPeersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TaildropReceivedBundle>> ScanTaildropIncomingAsync(CancellationToken cancellationToken = default);

    Task<HandoffImportPlanSnapshot> PlanImportAsync(
        string bundlePath,
        string? defaultRepoRoot,
        bool autoBindUsingDiscovery,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? explicitBindings,
        CancellationToken cancellationToken = default);

    Task<HandoffWebImportExecutionResult> ExecuteImportAsync(
        HandoffWebImportRequest request,
        CancellationToken cancellationToken = default);

    InstanceOwnershipRecord ReclaimOwnership();
}

/// <summary>
/// Application orchestration service backing <c>/handoff</c> Export &amp; Import tabs and global Standby actions.
/// Keeps all manifest inspection, Git dirty checks, Taildrop transfers, and restart staging out of Razor components.
/// </summary>
public sealed class HandoffWebService : IHandoffWebService
{
    private readonly HandoffWebCollaborators _collab;
    private readonly IWorkspaceRepository _workspaceRepository;
    private readonly ITaskAttachmentRepository _attachmentRepository;
    private readonly IOperationsControlService _operationsControl;
    private readonly HandoffDatabaseConnections _databaseConnections;
    private readonly HandoffDownloadRegistry _downloadRegistry;
    private readonly IHandoffHostRestartService _restartService;
    private readonly ILogger<HandoffWebService> _logger;

    public HandoffWebService(
        HandoffWebCollaborators collab,
        IWorkspaceRepository workspaceRepository,
        ITaskAttachmentRepository attachmentRepository,
        IOperationsControlService operationsControl,
        HandoffDatabaseConnections databaseConnections,
        HandoffDownloadRegistry downloadRegistry,
        IHandoffHostRestartService restartService,
        ILogger<HandoffWebService> logger)
    {
        _collab = collab ?? throw new ArgumentNullException(nameof(collab));
        _workspaceRepository = workspaceRepository ?? throw new ArgumentNullException(nameof(workspaceRepository));
        _attachmentRepository = attachmentRepository ?? throw new ArgumentNullException(nameof(attachmentRepository));
        _operationsControl = operationsControl ?? throw new ArgumentNullException(nameof(operationsControl));
        _databaseConnections = databaseConnections ?? throw new ArgumentNullException(nameof(databaseConnections));
        _downloadRegistry = downloadRegistry ?? throw new ArgumentNullException(nameof(downloadRegistry));
        _restartService = restartService ?? throw new ArgumentNullException(nameof(restartService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool IsSupervisedByLauncher => _restartService.IsSupervisedByLauncher;

    public async Task<HandoffExportPageSnapshot> GetExportPageSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var ownership = _collab.OwnershipStore.GetCurrent();
        var preflight = await _collab.PreflightService.VerifyExportReadinessAsync(cancellationToken).ConfigureAwait(false);
        var workspaces = await _workspaceRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);

        var items = new List<HandoffExportWorkspaceItem>(workspaces.Count);
        foreach (var ws in workspaces)
        {
            var attachments = await _attachmentRepository.GetByWorkspaceIdAsync(ws.Id, cancellationToken).ConfigureAwait(false);
            var (health, dirtyCount, diagError) = await InspectGitDirtinessAsync(ws.RepositoryPath, cancellationToken).ConfigureAwait(false);

            items.Add(new HandoffExportWorkspaceItem(
                WorkspaceId: ws.Id,
                WorkspaceUid: ws.Uid,
                Name: ws.Name,
                RepositoryPath: ws.RepositoryPath,
                GitHealth: health,
                UncommittedFileCount: dirtyCount,
                AttachmentCount: attachments.Count,
                DiagnosticError: diagError));
        }

        var taildrop = await _collab.TaildropService.ProbePeersAsync(cancellationToken).ConfigureAwait(false);

        return new HandoffExportPageSnapshot(
            Ownership: ownership,
            Preflight: preflight,
            Workspaces: items,
            Taildrop: taildrop);
    }

    public async Task<HandoffPreflightReport> PauseAndDrainAsync(CancellationToken cancellationToken = default)
    {
        await _operationsControl.PauseOperationsAsync("Paused for Sovereign Handoff export", cancellationToken).ConfigureAwait(false);
        return await _collab.PreflightService.VerifyExportReadinessAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HandoffWebExportResult> ExportAsync(
        HandoffWebExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? validatedPeer = null;
        if (request.DeliveryMode == HandoffExportDeliveryMode.TaildropPeer)
        {
            validatedPeer = _collab.TaildropService.ValidatePeerTarget(request.TaildropPeerTarget ?? string.Empty);
        }

        var exportsDir = Path.Combine(_collab.HostEnvironment.ContentRootPath, HandoffConstants.ExportsDirectoryName);
        Directory.CreateDirectory(exportsDir);

        var fileName = $"handoff-{SanitizeSegment(Environment.MachineName)}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}{HandoffConstants.BundleFileExtension}";
        var outputPath = Path.Combine(exportsDir, fileName);

        var previousOwnership = _collab.OwnershipStore.GetCurrent();
        var tailscaleAutoServeEnabled = _collab.TailscaleServeService.GetCurrentOptions().AutoServe;
        var exportResult = await _collab.BundleEngine.ExportBundleAsync(
            new HandoffExportRequest(
                OutputBundlePath: outputPath,
                DefaultDirtyTreePolicy: request.DefaultDirtyTreePolicy,
                PerWorkspaceDirtyTreePolicies: request.PerWorkspacePolicies,
                IsBackupOnly: request.IsBackupOnly,
                TargetPeerLabel: validatedPeer),
            cancellationToken).ConfigureAwait(false);

        if (request.DeliveryMode == HandoffExportDeliveryMode.TaildropPeer && !string.IsNullOrWhiteSpace(validatedPeer))
        {
            try
            {
                await _collab.TaildropService.SendBundleAsync(exportResult.BundlePath, validatedPeer, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                if (exportResult.EnteredStandby)
                {
                    _collab.OwnershipStore.Save(previousOwnership);
                }

                throw;
            }
        }

        _downloadRegistry.Register(exportResult.BundleId, exportResult.BundlePath, fileName);
        var downloadUrl = $"{HandoffEndpoints.RoutePrefix}/bundles/{exportResult.BundleId:D}";

        return new HandoffWebExportResult(
            ExportResult: exportResult,
            DownloadUrl: downloadUrl,
            TaildropTargetPeer: validatedPeer,
            TailscaleRouteReleased: exportResult.EnteredStandby && tailscaleAutoServeEnabled);
    }

    public async Task<string> SaveUploadedBundleAsync(
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        var uploadsDir = Path.Combine(
            HandoffStartupCoordinator.GetStagingDirectoryPath(_collab.HostEnvironment.ContentRootPath),
            HandoffConstants.UploadsDirectoryName);
        Directory.CreateDirectory(uploadsDir);

        var safeName = SanitizeSegment(Path.GetFileNameWithoutExtension(fileName));
        var destPath = Path.Combine(uploadsDir, $"{safeName}-{Guid.NewGuid():N}{HandoffConstants.BundleFileExtension}");

        try
        {
            await using (var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await content.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
            }

            return destPath;
        }
        catch
        {
            TryDeletePartialUpload(destPath);
            throw;
        }
    }

    public Task<TaildropAvailability> ProbeTaildropPeersAsync(CancellationToken cancellationToken = default) =>
        _collab.TaildropService.ProbePeersAsync(cancellationToken);

    public Task<IReadOnlyList<TaildropReceivedBundle>> ScanTaildropIncomingAsync(CancellationToken cancellationToken = default)
    {
        var incomingDir = Path.Combine(
            HandoffStartupCoordinator.GetStagingDirectoryPath(_collab.HostEnvironment.ContentRootPath),
            HandoffConstants.TaildropIncomingDirectoryName);
        return _collab.TaildropService.ReceiveBundlesAsync(incomingDir, cancellationToken);
    }

    public async Task<HandoffImportPlanSnapshot> PlanImportAsync(
        string bundlePath,
        string? defaultRepoRoot,
        bool autoBindUsingDiscovery,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? explicitBindings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(bundlePath))
        {
            throw new ArgumentException("Bundle path cannot be empty.", nameof(bundlePath));
        }

        var fullBundlePath = Path.GetFullPath(bundlePath.Trim());
        var targetConnStr = _databaseConnections.DefaultConnectionString;
        var plan = await _collab.BundleEngine.PlanImportAsync(
            fullBundlePath,
            targetConnStr,
            defaultRepoRoot,
            autoBindUsingDiscovery,
            explicitBindings,
            cancellationToken).ConfigureAwait(false);

        var currentBindings = _collab.BindingsStore.Load();
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var defaultDistro = isWindows
            ? _collab.WslMetadataService.GetDefaultDistributionName()
            : null;

        var rows = new List<HandoffImportWorkspaceRow>(plan.WorkspacePlans.Count);
        foreach (var wsPlan in plan.WorkspacePlans)
        {
            var wsManifest = plan.Manifest.Workspaces.First(w => w.Uid == wsPlan.WorkspaceUid);
            var repoPath = wsPlan.ResolvedBinding?.RepositoryPath ?? string.Empty;
            var requiresWsl = isWindows && wsManifest.ExecutionMode != Core.Domain.ExecutionMode.BareHost;
            var distro = requiresWsl ? (wsPlan.ResolvedBinding?.WslDistribution ?? defaultDistro) : null;

            var dirExists = !string.IsNullOrWhiteSpace(repoPath) && Directory.Exists(repoPath);
            var isGit = dirExists && (Directory.Exists(Path.Combine(repoPath, ".git")) || File.Exists(Path.Combine(repoPath, ".git")));
            var hasDirty = false;
            var dirtyCount = 0;

            if (isGit)
            {
                var (health, count, _) = await InspectGitDirtinessAsync(repoPath, cancellationToken).ConfigureAwait(false);
                hasDirty = health == HandoffWorkspaceGitHealth.Dirty;
                dirtyCount = count;
            }

            rows.Add(new HandoffImportWorkspaceRow(
                ManifestWorkspace: wsManifest,
                BindingPlan: wsPlan,
                RepositoryPathInput: repoPath,
                RequiresWsl: requiresWsl,
                WslDistribution: distro,
                TargetDirectoryExists: dirExists,
                TargetIsGitRepo: isGit,
                TargetHasDirtyChanges: hasDirty,
                TargetUncommittedCount: dirtyCount));
        }

        return new HandoffImportPlanSnapshot(
            BundlePath: fullBundlePath,
            Plan: plan,
            WorkspaceRows: rows,
            CurrentBindings: currentBindings,
            DefaultWslDistribution: defaultDistro);
    }

    public async Task<HandoffWebImportExecutionResult> ExecuteImportAsync(
        HandoffWebImportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var targetConnStr = _databaseConnections.DefaultConnectionString;
        var hangfireConnStr = _databaseConnections.HangfireConnectionString;
        var stagingRoot = Path.Combine(
            HandoffStartupCoordinator.GetStagingDirectoryPath(_collab.HostEnvironment.ContentRootPath),
            $"run-{Guid.NewGuid():N}");

        var importResult = await _collab.BundleEngine.ImportBundleAsync(
            new HandoffImportRequest(
                BundlePath: Path.GetFullPath(request.BundlePath),
                WorkspaceBindingsOverride: request.WorkspaceBindings,
                DefaultRepositoryRootOverride: request.DefaultRepositoryRoot,
                AutoBindUsingDiscovery: request.AutoBindUsingDiscovery,
                AllowOverwriteActiveNonEmpty: request.AllowOverwriteActiveNonEmpty,
                AllowDirtyTargetOverwrite: request.AllowDirtyTargetOverwrite,
                KeepPausedAfterImport: request.KeepPausedAfterImport,
                StageOnly: true),
            targetConnStr,
            hangfireConnStr,
            stagingRoot,
            cancellationToken).ConfigureAwait(false);

        if (request.RequestedRoutingTargetOverride.HasValue)
        {
            _collab.BindingsStore.SetRoutingTargetOverride(request.RequestedRoutingTargetOverride.Value);
        }

        var marker = new HandoffPendingApplyMarker
        {
            BundleId = importResult.BundleId,
            StagedDatabasePath = importResult.StagedDatabasePath ?? throw new InvalidOperationException("Staged database path missing."),
            KeepPaused = request.KeepPausedAfterImport,
            SourceMachineName = importResult.Manifest.SourceMachineName,
            BundleCreatedAtUtc = importResult.Manifest.CreatedAtUtc,
            StagedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = importResult.Manifest.Workspaces.Count,
            HasLocalRoutingProfiles = importResult.Manifest.HasLocalRoutingProfiles
        };

        HandoffStartupCoordinator.WritePendingMarker(_collab.HostEnvironment.ContentRootPath, marker);
        var markerPath = HandoffStartupCoordinator.GetPendingMarkerPath(_collab.HostEnvironment.ContentRootPath);

        if (_restartService.IsSupervisedByLauncher)
        {
            _restartService.RequestRestartSwap();
            return new HandoffWebImportExecutionResult(
                importResult,
                HandoffImportRestartOutcome.SupervisedAutoRestart,
                markerPath,
                HandoffEndpoints.CurrentBootId);
        }

        _logger.LogInformation("Staged handoff import for bundle {BundleId}; awaiting manual restart because Web host is unsupervised.", importResult.BundleId);
        return new HandoffWebImportExecutionResult(
            importResult,
            HandoffImportRestartOutcome.ManualRestartRequired,
            markerPath,
            HandoffEndpoints.CurrentBootId);
    }

    public InstanceOwnershipRecord ReclaimOwnership() => _collab.OwnershipStore.ReclaimOwnership();

    private void TryDeletePartialUpload(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Best-effort cleanup failed for partial uploaded bundle '{Path}'.", path);
        }
    }

    private async Task<(HandoffWorkspaceGitHealth Health, int DirtyCount, string? Diagnostic)> InspectGitDirtinessAsync(
        string? repoPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return (HandoffWorkspaceGitHealth.MissingOrInvalid, 0, "Directory does not exist.");
        }

        try
        {
            var result = await _collab.GitCliRunner.ExecuteAsync(
                repoPath,
                ["status", "--porcelain"],
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var lines = result.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length > 0
                ? (HandoffWorkspaceGitHealth.Dirty, lines.Length, null)
                : (HandoffWorkspaceGitHealth.Clean, 0, null);
        }
        catch (GitCommandException ex)
        {
            return (HandoffWorkspaceGitHealth.MissingOrInvalid, 0, ex.Message);
        }
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(cleaned) ? "bundle" : cleaned;
    }
}
