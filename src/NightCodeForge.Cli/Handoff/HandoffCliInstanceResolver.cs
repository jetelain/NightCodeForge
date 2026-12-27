using NightCodeForge.Cli.Common;
using NightCodeForge.Core.Lifecycle;

namespace NightCodeForge.Cli.Handoff;

/// <summary>
/// Compatibility facade delegating to <see cref="CliInstanceResolver"/> for handoff CLI workflows.
/// </summary>
public static class HandoffCliInstanceResolver
{
    public const string NightCodeForgeHomeEnvVar = CliInstanceResolver.NightCodeForgeHomeEnvVar;

    public static CliResolvedInstance Resolve(
        string? explicitInstallDir,
        Func<string, string?>? getEnvironmentVariable = null,
        string? currentDirectory = null,
        Func<string?>? registryInstallLocationLookup = null) =>
        CliInstanceResolver.Resolve(explicitInstallDir, getEnvironmentVariable, currentDirectory, registryInstallLocationLookup);

    public static bool IsLiveWebInstanceRunning(
        CliResolvedInstance instance,
        IProcessLivenessChecker livenessChecker,
        out InstanceLifecycleState? liveState) =>
        CliInstanceResolver.IsLiveWebInstanceRunning(instance, livenessChecker, out liveState);

    public static string ResolveInstallRoot(
        string? explicitInstallDir,
        Func<string, string?> getEnvironmentVariable,
        string currentDirectory) =>
        CliInstanceResolver.ResolveInstallRoot(explicitInstallDir, getEnvironmentVariable, currentDirectory);

    public static IReadOnlyList<string> GetStandardInstallCandidates(Func<string, string?> getEnvironmentVariable) =>
        CliInstanceResolver.GetStandardInstallCandidates(getEnvironmentVariable);

    public static bool HasInstallationMarker(string directory) =>
        CliInstanceResolver.HasInstallationMarker(directory);

    public static string NormalizeSqliteConnectionString(string connectionString, string baseDirectory) =>
        CliInstanceResolver.NormalizeSqliteConnectionString(connectionString, baseDirectory);
}
