namespace NightCodeForge.Showcase.Cli.Cli;

/// <summary>
/// Parsed options for the <c>snapshot</c> subcommand.
/// </summary>
public sealed record SnapshotCommandOptions(
    string SourceDbPath,
    string OutputDirectory,
    string? RecipePath,
    string? AttachmentsDirectory,
    string? GatewayUrl,
    DateTime? ReferenceNowUtc);

/// <summary>
/// Parsed options for the <c>capture</c> subcommand.
/// </summary>
public sealed record CaptureCommandOptions(
    string BundleDirectory,
    string OutputDirectory,
    string? ShotsManifestPath,
    string? WebDllPath,
    string? WebProjectPath,
    int? Port,
    bool Headed,
    int TimeoutSeconds);

/// <summary>
/// Parsed options for the <c>serve</c> subcommand.
/// </summary>
public sealed record ServeCommandOptions(
    string BundleDirectory,
    string? WebDllPath,
    string? WebProjectPath,
    int? Port);

/// <summary>
/// Parsed options for the <c>run</c> end-to-end subcommand.
/// </summary>
public sealed record RunCommandOptions(
    string SourceDbPath,
    string OutputDirectory,
    string? RecipePath,
    string? AttachmentsDirectory,
    string? GatewayUrl,
    DateTime? ReferenceNowUtc,
    string? BundleDirectory,
    string? ShotsManifestPath,
    string? WebDllPath,
    string? WebProjectPath,
    int? Port,
    bool Headed,
    int TimeoutSeconds,
    bool KeepBundle);
