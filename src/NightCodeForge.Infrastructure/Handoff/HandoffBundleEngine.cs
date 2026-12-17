using System.Buffers;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Data;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Cohesive database/snapshot/preflight collaborators for <see cref="HandoffBundleEngine"/>.
/// </summary>
public sealed class HandoffBundleStorageDependencies
{
    public HandoffBundleStorageDependencies(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ITaskAttachmentRepository attachmentRepository,
        ISqliteSnapshotService snapshotService,
        ITargetDatabaseClassifier databaseClassifier,
        IHandoffDatabaseApplier databaseApplier,
        IInstanceOwnershipStore ownershipStore,
        IMachineBindingsStore bindingsStore)
    {
        DbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
        AttachmentRepository = attachmentRepository ?? throw new ArgumentNullException(nameof(attachmentRepository));
        SnapshotService = snapshotService ?? throw new ArgumentNullException(nameof(snapshotService));
        DatabaseClassifier = databaseClassifier ?? throw new ArgumentNullException(nameof(databaseClassifier));
        DatabaseApplier = databaseApplier ?? throw new ArgumentNullException(nameof(databaseApplier));
        OwnershipStore = ownershipStore ?? throw new ArgumentNullException(nameof(ownershipStore));
        BindingsStore = bindingsStore ?? throw new ArgumentNullException(nameof(bindingsStore));
    }

    public IDbContextFactory<AppDbContext> DbContextFactory { get; }
    public ITaskAttachmentRepository AttachmentRepository { get; }
    public ISqliteSnapshotService SnapshotService { get; }
    public ITargetDatabaseClassifier DatabaseClassifier { get; }
    public IHandoffDatabaseApplier DatabaseApplier { get; }
    public IInstanceOwnershipStore OwnershipStore { get; }
    public IMachineBindingsStore BindingsStore { get; }
}

/// <summary>
/// Packages, verifies, plans, and imports <c>.ncf-handoff</c> ZIP archives over the
/// transport-agnostic snapshot, Git workspace, binding, and security engines.
/// </summary>
public sealed class HandoffBundleEngine : IHandoffBundleEngine
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IHandoffPreflightService _preflightService;
    private readonly IHandoffWslPreflightVerifier _wslPreflightVerifier;
    private readonly IHandoffBindingResolver _bindingResolver;
    private readonly HandoffGitWorkspaceEngine _workspaceEngine;
    private readonly HandoffBundleStorageDependencies _storage;
    private readonly ISecretRedactor _secretRedactor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<HandoffBundleEngine> _logger;

    public HandoffBundleEngine(
        IHandoffPreflightService preflightService,
        IHandoffWslPreflightVerifier wslPreflightVerifier,
        IHandoffBindingResolver bindingResolver,
        HandoffGitWorkspaceEngine workspaceEngine,
        HandoffBundleStorageDependencies storage,
        ISecretRedactor secretRedactor,
        TimeProvider timeProvider,
        ILogger<HandoffBundleEngine> logger)
    {
        _preflightService = preflightService ?? throw new ArgumentNullException(nameof(preflightService));
        _wslPreflightVerifier = wslPreflightVerifier ?? throw new ArgumentNullException(nameof(wslPreflightVerifier));
        _bindingResolver = bindingResolver ?? throw new ArgumentNullException(nameof(bindingResolver));
        _workspaceEngine = workspaceEngine ?? throw new ArgumentNullException(nameof(workspaceEngine));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _secretRedactor = secretRedactor ?? throw new ArgumentNullException(nameof(secretRedactor));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<HandoffExportResult> ExportBundleAsync(
        HandoffExportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.OutputBundlePath))
        {
            throw new ArgumentException("Output bundle path cannot be empty.", nameof(request));
        }

        var preflight = await _preflightService.VerifyExportReadinessAsync(cancellationToken).ConfigureAwait(false);
        if (!preflight.IsReady)
        {
            throw new HandoffPreflightFailedException(preflight);
        }

        var bundleId = Guid.NewGuid();
        var createdAtUtc = _timeProvider.GetUtcNow();
        var previousOwnership = _storage.OwnershipStore.GetCurrent();
        var transitionedToTransferring = false;

        if (!request.IsBackupOnly)
        {
            _storage.OwnershipStore.TransitionToTransferring(bundleId, request.TargetPeerLabel, Environment.MachineName);
            transitionedToTransferring = true;
        }

        var outputFullPath = Path.GetFullPath(request.OutputBundlePath);
        var stagingRoot = Path.Combine(Path.GetTempPath(), $"ncf-handoff-export-{bundleId:N}");
        var tempArchivePath = $"{outputFullPath}.{bundleId:N}.tmp";

        try
        {
            Directory.CreateDirectory(stagingRoot);

            // 1. Atomic WAL-consolidated SQLite snapshot
            var stagedDbPath = Path.Combine(stagingRoot, HandoffConstants.DatabaseDirectoryEntry, "nightcodeforge.db");
            string sourceConnStr;
            List<Core.Domain.Workspace> workspaces;
            await using (var dbContext = await _storage.DbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                sourceConnStr = dbContext.Database.GetConnectionString()
                    ?? throw new InvalidOperationException("AppDbContext connection string is unavailable.");
                workspaces = await dbContext.Workspaces
                    .AsNoTracking()
                    .OrderBy(w => w.Id)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            await _storage.SnapshotService.CreateSnapshotAsync(sourceConnStr, stagedDbPath, cancellationToken).ConfigureAwait(false);
            var redactedDbRows = await HandoffSecurityGuards
                .SanitizeStagedDatabaseAsync(stagedDbPath, _secretRedactor, cancellationToken)
                .ConfigureAwait(false);
            if (redactedDbRows > 0)
            {
                _logger.LogInformation(
                    "Redacted secrets across {RowCount} SQLite snapshot row(s) prior to handoff bundle packaging.",
                    redactedDbRows);
            }
            var dbInspection = await _storage.SnapshotService.InspectSnapshotAsync(stagedDbPath, cancellationToken).ConfigureAwait(false);

            // 2. Package every workspace
            var workspaceManifests = new List<HandoffWorkspaceManifest>(workspaces.Count);
            foreach (var workspace in workspaces)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var policy = request.PerWorkspaceDirtyTreePolicies != null &&
                             request.PerWorkspaceDirtyTreePolicies.TryGetValue(workspace.Uid, out var perWsPolicy)
                    ? perWsPolicy
                    : request.DefaultDirtyTreePolicy;

                var attachments = await _storage.AttachmentRepository
                    .GetByWorkspaceIdAsync(workspace.Id, cancellationToken)
                    .ConfigureAwait(false);

                var wsStagingDir = Path.Combine(stagingRoot, HandoffConstants.WorkspacesDirectoryEntry, workspace.Uid.ToString("D"));
                var wsManifest = await _workspaceEngine.ExportWorkspacePayloadAsync(
                    workspace,
                    attachments,
                    policy,
                    wsStagingDir,
                    request.DeltaFilter,
                    cancellationToken).ConfigureAwait(false);

                workspaceManifests.Add(wsManifest);
            }

            // 3. Collect all payload entries, run zero-secret audit & sanitize text artifacts BEFORE SHA-256 hashing
            var stagedFiles = Directory.EnumerateFiles(stagingRoot, "*", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            var manifestEntries = new List<HandoffManifestEntry>(stagedFiles.Count);
            var archiveRelativePaths = new List<string>(stagedFiles.Count);

            foreach (var file in stagedFiles)
            {
                var relPath = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(
                    Path.GetRelativePath(stagingRoot, file).Replace('\\', '/'));
                archiveRelativePaths.Add(relPath);
            }

            HandoffSecurityGuards.AssertZeroSecrets(archiveRelativePaths);

            var redactedArtifactPaths = await HandoffSecurityGuards
                .SanitizeStagedTextArtifactsAsync(stagingRoot, archiveRelativePaths, _secretRedactor, cancellationToken)
                .ConfigureAwait(false);
            if (redactedArtifactPaths.Count > 0)
            {
                _logger.LogInformation(
                    "Redacted secrets in {FileCount} staged text artifact(s) prior to handoff manifest digest computation.",
                    redactedArtifactPaths.Count);
            }

            for (int i = 0; i < stagedFiles.Count; i++)
            {
                var file = stagedFiles[i];
                var relPath = archiveRelativePaths[i];
                var fileInfo = new FileInfo(file);
                var sha256 = await HandoffSecurityGuards.ComputeSha256HexAsync(file, cancellationToken).ConfigureAwait(false);
                manifestEntries.Add(new HandoffManifestEntry(relPath, fileInfo.Length, sha256));
            }

            var manifest = new HandoffManifest
            {
                FormatVersion = HandoffConstants.CurrentFormatVersion,
                BundleId = bundleId,
                CreatedAtUtc = createdAtUtc,
                SourceMachineName = Environment.MachineName,
                SourceOsDescription = RuntimeInformation.OSDescription,
                ApplicationVersion = ResolveApplicationVersion(),
                LatestEfMigrationId = dbInspection.LatestEfMigrationId,
                IsBackupOnly = request.IsBackupOnly,
                SourcePaused = preflight.IsPaused,
                HasLocalRoutingProfiles = dbInspection.HasLocalRoutingProfiles,
                Workspaces = workspaceManifests,
                Entries = manifestEntries
            };

            // 4. Write ZIP archive with root manifest.json first for O(1) inspection
            var outputDir = Path.GetDirectoryName(outputFullPath);
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            await WriteArchiveAtomicallyAsync(tempArchivePath, outputFullPath, stagingRoot, manifestEntries, manifest, cancellationToken)
                .ConfigureAwait(false);

            // 5. Self-verify generated archive integrity before transitioning ownership
            await InspectBundleAsync(outputFullPath, verifyChecksums: true, cancellationToken).ConfigureAwait(false);

            var bundleSha256 = await HandoffSecurityGuards.ComputeSha256HexAsync(outputFullPath, cancellationToken).ConfigureAwait(false);
            var bundleSize = new FileInfo(outputFullPath).Length;

            var enteredStandby = false;
            if (!request.IsBackupOnly)
            {
                _storage.OwnershipStore.TransitionToStandby(
                    bundleId,
                    createdAtUtc,
                    request.TargetPeerLabel,
                    Environment.MachineName);
                enteredStandby = true;
            }

            _logger.LogInformation(
                "Exported handoff bundle '{BundlePath}' (BundleId={BundleId}, Size={SizeBytes}, Workspaces={WorkspaceCount}, Standby={Standby}).",
                outputFullPath, bundleId, bundleSize, workspaceManifests.Count, enteredStandby);

            return new HandoffExportResult(
                BundlePath: outputFullPath,
                BundleId: bundleId,
                BundleSha256: bundleSha256,
                BundleSizeBytes: bundleSize,
                Manifest: manifest,
                EnteredStandby: enteredStandby);
        }
        catch
        {
            if (transitionedToTransferring)
            {
                _storage.OwnershipStore.Save(previousOwnership);
            }

            if (File.Exists(tempArchivePath))
            {
                TryDeleteFile(tempArchivePath);
            }

            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    public async Task<HandoffManifest> InspectBundleAsync(
        string bundlePath,
        bool verifyChecksums = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(bundlePath))
        {
            throw new ArgumentException("Bundle path cannot be empty.", nameof(bundlePath));
        }

        var fullPath = Path.GetFullPath(bundlePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Handoff bundle '{fullPath}' does not exist.", fullPath);
        }

        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        var entryByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        ZipArchiveEntry? manifestEntry = null;

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Skip pure directory markers if any, or validate file entries
            if (entry.FullName.EndsWith('/') && entry.Length == 0)
            {
                HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(entry.FullName.TrimEnd('/'));
                continue;
            }

            var normalized = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(entry.FullName);
            if (!entryByPath.TryAdd(normalized, entry))
            {
                throw new HandoffSecurityException($"Duplicate archive entry '{normalized}' detected.");
            }

            if (string.Equals(normalized, HandoffConstants.ManifestEntryName, StringComparison.OrdinalIgnoreCase))
            {
                manifestEntry = entry;
            }
            else
            {
                HandoffSecurityGuards.AssertZeroSecrets([normalized]);
            }
        }

        if (manifestEntry == null)
        {
            throw new HandoffIntegrityException($"Archive '{fullPath}' is missing root '{HandoffConstants.ManifestEntryName}'.");
        }

        HandoffManifest? manifest;
        try
        {
            await using var manifestStream = await manifestEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
            manifest = await JsonSerializer.DeserializeAsync<HandoffManifest>(manifestStream, ManifestJsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new HandoffIntegrityException($"Invalid '{HandoffConstants.ManifestEntryName}' in handoff bundle '{fullPath}': {ex.Message}", ex);
        }

        if (manifest == null)
        {
            throw new HandoffIntegrityException($"Could not deserialize '{HandoffConstants.ManifestEntryName}' in '{fullPath}'.");
        }

        if (manifest.FormatVersion != HandoffConstants.CurrentFormatVersion)
        {
            throw new HandoffIntegrityException(
                $"Unsupported handoff bundle formatVersion {manifest.FormatVersion} (expected {HandoffConstants.CurrentFormatVersion}).");
        }

        var expectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.Entries)
        {
            var normalizedItemPath = HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(item.Path);
            HandoffSecurityGuards.AssertZeroSecrets([normalizedItemPath]);

            if (item.SizeBytes < 0)
            {
                throw new HandoffIntegrityException(
                    $"Entry '{normalizedItemPath}' has negative size {item.SizeBytes} in manifest.");
            }

            if (!expectedPaths.Add(normalizedItemPath))
            {
                throw new HandoffIntegrityException($"Manifest lists duplicate entry '{normalizedItemPath}'.");
            }

            if (!entryByPath.TryGetValue(normalizedItemPath, out var zipEntry))
            {
                throw new HandoffIntegrityException($"Manifest entry '{normalizedItemPath}' is missing from archive '{fullPath}'.");
            }

            if (zipEntry.Length != item.SizeBytes)
            {
                throw new HandoffIntegrityException(
                    $"Entry '{normalizedItemPath}' size mismatch: expected {item.SizeBytes} bytes, found {zipEntry.Length} bytes.");
            }

            if (verifyChecksums)
            {
                await using var entryStream = await zipEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                long actualBytesRead = 0;
                try
                {
                    int bytesRead;
                    while ((bytesRead = await entryStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        actualBytesRead += bytesRead;
                        hasher.AppendData(buffer.AsSpan(0, bytesRead));
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (actualBytesRead != item.SizeBytes)
                {
                    throw new HandoffIntegrityException(
                        $"Entry '{normalizedItemPath}' actual stream length mismatch: expected {item.SizeBytes} bytes, read {actualBytesRead} bytes.");
                }

                var actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                if (!string.Equals(actualSha, item.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new HandoffIntegrityException(
                        $"Entry '{normalizedItemPath}' SHA-256 mismatch: expected '{item.Sha256}', actual '{actualSha}'.");
                }
            }
        }

        foreach (var presentPath in entryByPath.Keys)
        {
            if (string.Equals(presentPath, HandoffConstants.ManifestEntryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!expectedPaths.Contains(presentPath))
            {
                throw new HandoffIntegrityException($"Archive contains unlisted entry '{presentPath}' absent from '{HandoffConstants.ManifestEntryName}'.");
            }
        }

        if (!manifest.IsBackupOnly && !manifest.SourcePaused)
        {
            throw new HandoffIntegrityException(
                $"Handoff bundle '{fullPath}' is not marked as backup-only and reports sourcePaused=false.");
        }

        return manifest;
    }

    public async Task<HandoffImportPlan> PlanImportAsync(
        string bundlePath,
        string targetDbConnectionString,
        string? defaultRepositoryRootOverride = null,
        bool autoBindUsingDiscovery = false,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? explicitBindings = null,
        CancellationToken cancellationToken = default)
    {
        var manifest = await InspectBundleAsync(bundlePath, verifyChecksums: false, cancellationToken).ConfigureAwait(false);
        var (isCompatible, compatibilityError, _) = CheckSchemaCompatibility(manifest.LatestEfMigrationId);
        var classification = await _storage.DatabaseClassifier.ClassifyAsync(targetDbConnectionString, cancellationToken).ConfigureAwait(false);
        var plans = await _bindingResolver.ResolveBindingsAsync(
            manifest,
            defaultRepositoryRootOverride,
            autoBindUsingDiscovery,
            explicitBindings,
            cancellationToken).ConfigureAwait(false);

        return new HandoffImportPlan(
            Manifest: manifest,
            DatabaseClassification: classification,
            WorkspacePlans: plans,
            IsSchemaCompatible: isCompatible,
            SchemaCompatibilityError: compatibilityError);
    }

    public async Task<HandoffImportResult> ImportBundleAsync(
        HandoffImportRequest request,
        string targetDbConnectionString,
        string? hangfireDbConnectionString = null,
        string? stagingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // 1. Validate integrity & Zip-Slip safety of entire bundle before touching disk state
        var manifest = await InspectBundleAsync(request.BundlePath, verifyChecksums: true, cancellationToken).ConfigureAwait(false);

        // 2. Schema compatibility guard
        var (isCompatible, _, latestLocalMigrationId) = CheckSchemaCompatibility(manifest.LatestEfMigrationId);
        if (!isCompatible)
        {
            throw new HandoffSchemaIncompatibleException(manifest.LatestEfMigrationId, latestLocalMigrationId);
        }

        // 3. Target database classification & Active collision guard
        var dbClassification = await _storage.DatabaseClassifier.ClassifyAsync(targetDbConnectionString, cancellationToken).ConfigureAwait(false);
        if (dbClassification.RequiresOverwriteConfirmation && !request.AllowOverwriteActiveNonEmpty)
        {
            throw new HandoffOverwriteConfirmationRequiredException(dbClassification.WorkspaceCount, dbClassification.TaskCount);
        }

        // 4. Resolve & validate every workspace binding (fail fast on missing/unrelated repo)
        var plans = await _bindingResolver.ResolveBindingsAsync(
            manifest,
            request.DefaultRepositoryRootOverride,
            request.AutoBindUsingDiscovery,
            request.WorkspaceBindingsOverride,
            cancellationToken).ConfigureAwait(false);

        var unresolved = plans
            .Where(p => p.ResolutionKind == HandoffWorkspaceBindingResolutionKind.Unresolved ||
                        p.ResolvedBinding == null ||
                        !string.IsNullOrWhiteSpace(p.ErrorMessage))
            .ToList();

        if (unresolved.Count > 0)
        {
            foreach (var badPlan in unresolved.Where(p => p.ResolvedBinding != null))
            {
                var wsManifest = manifest.Workspaces.First(w => w.Uid == badPlan.WorkspaceUid);
                await _bindingResolver.ValidateBindingAsync(wsManifest, badPlan.ResolvedBinding!, cancellationToken)
                    .ConfigureAwait(false);
            }

            var firstError = unresolved.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u.ErrorMessage))?.ErrorMessage
                ?? $"Missing local workspace bindings for {unresolved.Count} workspace(s).";
            throw new HandoffBindingException(firstError, unresolved.Select(u => u.WorkspaceUid).ToList());
        }

        var resolvedBindings = plans.ToDictionary(p => p.WorkspaceUid, p => p.ResolvedBinding!);

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenRepoPaths = new Dictionary<string, Guid>(pathComparer);
        foreach (var (uid, binding) in resolvedBindings)
        {
            var fullRepoPath = Path.GetFullPath(binding.RepositoryPath);
            if (seenRepoPaths.TryGetValue(fullRepoPath, out var existingUid))
            {
                throw new HandoffBindingException(
                    $"Multiple workspaces in the handoff bundle resolve to the same local repository path '{fullRepoPath}' ({existingUid} and {uid}).",
                    [existingUid, uid]);
            }

            seenRepoPaths[fullRepoPath] = uid;
        }

        // 5. Verify WSL2 distribution reachability before extracting or mutating anything
        var distinctDistros = manifest.Workspaces
            .Select(ws => (Workspace: ws, Binding: resolvedBindings[ws.Uid]))
            .Where(x => x.Workspace.ExecutionMode != ExecutionMode.BareHost ||
                        !string.IsNullOrWhiteSpace(x.Binding.WslDistribution))
            .Select(x => x.Binding.WslDistribution)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctDistros.Count == 0 && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && resolvedBindings.Count > 0)
        {
            await _wslPreflightVerifier.VerifyWslDistributionAsync(null, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            foreach (var distro in distinctDistros)
            {
                await _wslPreflightVerifier.VerifyWslDistributionAsync(distro, cancellationToken).ConfigureAwait(false);
            }
        }

        // 6. Extract validated bundle to temp directory and restore workspaces
        var extractRoot = Path.Combine(Path.GetTempPath(), $"ncf-handoff-import-{manifest.BundleId:N}-{Guid.NewGuid():N}");
        try
        {
            ExtractValidatedArchive(request.BundlePath, extractRoot, cancellationToken);

            var extractedDbPath = Path.Combine(extractRoot, HandoffConstants.DatabaseEntryPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(extractedDbPath))
            {
                throw new HandoffIntegrityException($"Bundle '{request.BundlePath}' is missing '{HandoffConstants.DatabaseEntryPath}'.");
            }

            var workspaceIdsByUid = await ReadWorkspaceIdsByUidAsync(extractedDbPath, cancellationToken).ConfigureAwait(false);

            foreach (var wsManifest in manifest.Workspaces)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!workspaceIdsByUid.TryGetValue(wsManifest.Uid, out var workspaceId))
                {
                    throw new HandoffIntegrityException(
                        $"Imported SQLite snapshot does not contain Workspace row with Uid '{wsManifest.Uid}'.");
                }

                var binding = resolvedBindings[wsManifest.Uid];
                var extractedWsDir = Path.Combine(extractRoot, HandoffConstants.WorkspacesDirectoryEntry, wsManifest.Uid.ToString("D"));
                if (!Directory.Exists(extractedWsDir))
                {
                    Directory.CreateDirectory(extractedWsDir);
                }

                await _workspaceEngine.RestoreWorkspacePayloadAsync(
                    wsManifest,
                    binding,
                    workspaceId,
                    extractedWsDir,
                    request.AllowDirtyTargetOverwrite,
                    cancellationToken).ConfigureAwait(false);
            }

            // Persist resolved machine bindings locally
            var bindingsDoc = _storage.BindingsStore.Load();
            if (!string.IsNullOrWhiteSpace(request.DefaultRepositoryRootOverride))
            {
                bindingsDoc = bindingsDoc with { DefaultRepositoryRoot = request.DefaultRepositoryRootOverride.Trim() };
            }

            var now = _timeProvider.GetUtcNow();
            foreach (var (uid, binding) in resolvedBindings)
            {
                bindingsDoc.Workspaces[uid] = binding with { LastBoundAtUtc = now };
            }

            _storage.BindingsStore.Save(bindingsDoc);

            if (request.StageOnly)
            {
                var targetStagingDir = !string.IsNullOrWhiteSpace(stagingDirectory)
                    ? Path.GetFullPath(stagingDirectory)
                    : Path.Combine(Path.GetTempPath(), $"ncf-handoff-staged-{manifest.BundleId:N}");
                Directory.CreateDirectory(targetStagingDir);
                var stagedSnapshotPath = Path.Combine(targetStagingDir, "nightcodeforge.db");
                File.Copy(extractedDbPath, stagedSnapshotPath, overwrite: true);

                return new HandoffImportResult(
                    BundleId: manifest.BundleId,
                    Manifest: manifest,
                    DatabaseClassification: dbClassification,
                    AppliedBindings: resolvedBindings,
                    DatabaseSwapped: false,
                    StagedDatabasePath: stagedSnapshotPath,
                    BackupDatabasePath: null);
            }

            var backupPath = await _storage.DatabaseApplier.ApplyDatabaseFileSwapAsync(
                extractedDbPath,
                targetDbConnectionString,
                hangfireDbConnectionString,
                cancellationToken).ConfigureAwait(false);

            await _storage.DatabaseApplier.FinalizeImportedDatabaseAsync(
                targetDbConnectionString,
                resolvedBindings,
                request.KeepPausedAfterImport,
                cancellationToken).ConfigureAwait(false);

            return new HandoffImportResult(
                BundleId: manifest.BundleId,
                Manifest: manifest,
                DatabaseClassification: dbClassification,
                AppliedBindings: resolvedBindings,
                DatabaseSwapped: true,
                StagedDatabasePath: null,
                BackupDatabasePath: backupPath);
        }
        finally
        {
            TryDeleteDirectory(extractRoot);
        }
    }

    private (bool IsCompatible, string? Error, string? LatestLocalMigrationId) CheckSchemaCompatibility(string bundleMigrationId)
    {
        var knownMigrations = _storage.SnapshotService.GetKnownEfMigrationIds();
        var latestLocal = knownMigrations.OrderByDescending(id => id, StringComparer.Ordinal).FirstOrDefault();

        if (string.IsNullOrWhiteSpace(bundleMigrationId) || !knownMigrations.Contains(bundleMigrationId))
        {
            var ex = new HandoffSchemaIncompatibleException(bundleMigrationId ?? string.Empty, latestLocal);
            return (false, ex.Message, latestLocal);
        }

        return (true, null, latestLocal);
    }

    private static async Task WriteArchiveAtomicallyAsync(
        string tempArchivePath,
        string outputFullPath,
        string stagingRoot,
        IReadOnlyList<HandoffManifestEntry> entries,
        HandoffManifest manifest,
        CancellationToken cancellationToken)
    {
        await using (var fileStream = new FileStream(tempArchivePath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false))
        {
            var manifestEntry = archive.CreateEntry(HandoffConstants.ManifestEntryName, CompressionLevel.Optimal);
            await using (var manifestStream = await manifestEntry.OpenAsync(cancellationToken).ConfigureAwait(false))
            {
                var manifestJson = JsonSerializer.Serialize(manifest, ManifestJsonOptions);
                await manifestStream.WriteAsync(Utf8NoBom.GetBytes(manifestJson), cancellationToken).ConfigureAwait(false);
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceFile = Path.Combine(stagingRoot, entry.Path.Replace('/', Path.DirectorySeparatorChar));
                var zipEntry = archive.CreateEntry(entry.Path, CompressionLevel.Optimal);
                await using var entryStream = await zipEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var sourceStream = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                await sourceStream.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
            }
        }

        File.Move(tempArchivePath, outputFullPath, overwrite: true);
    }

    private static void ExtractValidatedArchive(string bundlePath, string extractRoot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(extractRoot);
        using var stream = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/') && entry.Length == 0)
            {
                HandoffSecurityGuards.ValidateAndNormalizeArchiveEntryPath(entry.FullName.TrimEnd('/'));
                continue;
            }

            var destPath = HandoffSecurityGuards.ResolveSafeExtractionPath(extractRoot, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private static async Task<Dictionary<Guid, int>> ReadWorkspaceIdsByUidAsync(string sqliteDbPath, CancellationToken cancellationToken)
    {
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = sqliteDbPath,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        var result = new Dictionary<Guid, int>();
        try
        {
            await using var conn = new Microsoft.Data.Sqlite.SqliteConnection(builder.ConnectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, Uid FROM Workspaces;";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = reader.GetInt32(0);
                var uidRaw = reader.GetValue(1)?.ToString();
                if (Guid.TryParse(uidRaw, out var uid))
                {
                    result[uid] = id;
                }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }

        return result;
    }

    private static string ResolveApplicationVersion()
    {
        var assembly = typeof(HandoffBundleEngine).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.1.0";
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Best-effort cleanup failed for file '{Path}'.", path);
        }
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Best-effort cleanup failed for directory '{Path}'.", path);
        }
    }
}
