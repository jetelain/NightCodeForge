namespace NightCodeForge.Core.Handoff;

/// <summary>
/// Reads global pause status either from a live <see cref="Interfaces.IOperationsControlService"/>
/// or directly from SQLite in offline CLI contexts.
/// </summary>
public interface IOperationsPauseProbe
{
    Task<bool> IsPausedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Reports active Hangfire inference jobs currently in Processing state on inference queues.
/// </summary>
public interface IHangfireInferenceActivityProbe
{
    Task<IReadOnlyList<string>> GetProcessingInferenceJobIdsAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Exact processing and enqueued job counts across Hangfire inference queues.
/// </summary>
public sealed record HangfireInferenceQueueCounts(int ProcessingJobCount, int EnqueuedJobCount);

/// <summary>
/// Queries exact processing and enqueued job counts across Hangfire inference queues.
/// </summary>
public interface IHangfireInferenceQueueCountsProbe
{
    HangfireInferenceQueueCounts GetInferenceQueueCounts();
}

/// <summary>
/// Reports whether an interactive Ideation turn is currently streaming.
/// </summary>
public interface IIdeationActivityProbe
{
    bool HasActiveTurn { get; }
}

/// <summary>
/// Verifies Effective Paused State and clean ephemeral worktrees before exporting a handoff bundle.
/// </summary>
public interface IHandoffPreflightService
{
    Task<HandoffPreflightReport> VerifyExportReadinessAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Verifies that the target WSL2 distribution is reachable, has git installed, and can write ~/.nightcodeforge/wks/.
/// </summary>
public interface IHandoffWslPreflightVerifier
{
    Task VerifyWslDistributionAsync(string? distributionName, CancellationToken cancellationToken = default);
}

public sealed record SqliteSnapshotInspection(
    string LatestEfMigrationId,
    bool HasLocalRoutingProfiles,
    bool IsOperationsPaused,
    int WorkspaceCount,
    int TaskCount);

/// <summary>
/// Creates atomic WAL-consolidated SQLite snapshots via <c>VACUUM INTO</c> and inspects snapshot metadata.
/// </summary>
public interface ISqliteSnapshotService
{
    Task CreateSnapshotAsync(string sourceConnectionString, string destinationPath, CancellationToken cancellationToken = default);

    Task<SqliteSnapshotInspection> InspectSnapshotAsync(string snapshotPath, CancellationToken cancellationToken = default);

    IReadOnlySet<string> GetKnownEfMigrationIds();
}

/// <summary>
/// Classifies the target machine's database state deterministically into NoDatabase, FreshEmptyDatabase, or NonEmptyDatabase.
/// </summary>
public interface ITargetDatabaseClassifier
{
    Task<TargetDatabaseClassification> ClassifyAsync(string sqliteConnectionString, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves and validates local workspace bindings against <c>config/machine-bindings.json</c>,
/// <c>LocalRepositoryDiscoveryService</c> root-commit matching, and <c>DefaultRepositoryRoot</c>.
/// </summary>
public interface IHandoffBindingResolver
{
    Task<IReadOnlyList<HandoffWorkspaceBindingPlan>> ResolveBindingsAsync(
        HandoffManifest manifest,
        string? defaultRepositoryRootOverride = null,
        bool autoBindUsingDiscovery = false,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? explicitBindings = null,
        CancellationToken cancellationToken = default);

    Task ValidateBindingAsync(
        HandoffWorkspaceManifest workspaceManifest,
        WorkspaceMachineBinding binding,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Transport-agnostic coordinator for exporting, inspecting, planning, and importing <c>.ncf-handoff</c> bundles.
/// </summary>
public interface IHandoffBundleEngine
{
    Task<HandoffExportResult> ExportBundleAsync(HandoffExportRequest request, CancellationToken cancellationToken = default);

    Task<HandoffManifest> InspectBundleAsync(string bundlePath, bool verifyChecksums = true, CancellationToken cancellationToken = default);

    Task<HandoffImportPlan> PlanImportAsync(
        string bundlePath,
        string targetDbConnectionString,
        string? defaultRepositoryRootOverride = null,
        bool autoBindUsingDiscovery = false,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding>? explicitBindings = null,
        CancellationToken cancellationToken = default);

    Task<HandoffImportResult> ImportBundleAsync(
        HandoffImportRequest request,
        string targetDbConnectionString,
        string? hangfireDbConnectionString = null,
        string? stagingDirectory = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Applies staged or extracted SQLite database swaps and finalizes workspace bindings / runtime state.
/// </summary>
public interface IHandoffDatabaseApplier
{
    Task<string?> ApplyDatabaseFileSwapAsync(
        string stagedSnapshotPath,
        string targetDbConnectionString,
        string? hangfireDbConnectionString,
        CancellationToken cancellationToken = default);

    Task FinalizeImportedDatabaseAsync(
        string targetDbConnectionString,
        IReadOnlyDictionary<Guid, WorkspaceMachineBinding> bindings,
        bool keepPaused,
        CancellationToken cancellationToken = default);
}
