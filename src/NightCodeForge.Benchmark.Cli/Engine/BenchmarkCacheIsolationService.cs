using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Git;

namespace NightCodeForge.Benchmark.Cli.Engine;

/// <summary>
/// Manages isolated benchmark package cache roots (<c>~/.nightcodeforge/benchmarks/cache/*</c>) and
/// scrubs target-repository packages that are not required transitive dependencies at <c>BaseCommit</c>.
/// </summary>
public sealed partial class BenchmarkCacheIsolationService : IBenchmarkCacheIsolationService
{
    private const string WslExecutableName = "wsl.exe";
    private const int WslCleanupTimeoutSeconds = 60;
    private const int MinimumSafeWslCleanupSegments = 5;
    private const string ProjectAssetsFileName = "project.assets.json";
    private const string CargoLockFileName = "Cargo.lock";
    private const string CargoRegistrySourcePrefix = "registry+";
    private const string NuGetLibrariesProperty = "libraries";
    private const string NuGetLibraryTypeProperty = "type";
    private const string NuGetLibraryTypePackage = "package";

    private static readonly HashSet<string> SkippedWorkspaceScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        ".venv",
        "target",
        "TestResults",
        BenchmarkPaths.BenchmarkResultDirRelative
    };

    private static readonly string[] UvCacheContainerPrefixes =
    [
        "wheels-v",
        "archive-v",
        "sdists-v",
        "simple-v",
        "built-wheels-v"
    ];

    [GeneratedRegex(@"^(?<crate>[A-Za-z0-9][A-Za-z0-9_-]*?)-(?<ver>\d+\.\d+(?:\.\d+)?(?:[-+][A-Za-z0-9._-]+)?)(?:\.crate)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CargoArchiveOrDirRegex();

    [GeneratedRegex(@"^(?<pkg>[A-Za-z0-9][A-Za-z0-9._-]*)-(?<ver>\d+(?:\.\d+)*(?:(?:a|b|rc|\.dev|\.post|\+)[A-Za-z0-9._]*)?)(?:-(?:\d[A-Za-z0-9_]*)?-[A-Za-z0-9_.]+-[A-Za-z0-9_.]+-[A-Za-z0-9_.]+|-[A-Za-z0-9_.]+-[A-Za-z0-9_.]+-[A-Za-z0-9_.]+)?\.whl$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UvWheelRegex();

    [GeneratedRegex(@"^(?<pkg>[A-Za-z0-9][A-Za-z0-9._-]*)-(?<ver>\d[A-Za-z0-9._+!]*)(?:\.tar\.gz|\.zip)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UvSdistOrDirRegex();

    [GeneratedRegex(@"^\s*(?<key>name|version|source)\s*=\s*(?:""(?<dq>[^""]+)""|'(?<sq>[^']+)')", RegexOptions.CultureInvariant)]
    private static partial Regex CargoLockFieldRegex();

    private readonly string _rootDirectory;
    private readonly bool _isDefaultRoot;
    private readonly IWorkspacePathResolver _pathResolver;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<BenchmarkCacheIsolationService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _cacheRootLocks = new(StringComparer.OrdinalIgnoreCase);

    public BenchmarkCacheIsolationService(
        IOptions<BenchmarkWorkspaceOptions> options,
        IWorkspacePathResolver pathResolver,
        IProcessRunner processRunner,
        ILogger<BenchmarkCacheIsolationService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        var opts = options.Value ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(opts.RootDirectory))
        {
            throw new BenchmarkWorkspaceException("BenchmarkWorkspaceOptions.RootDirectory cannot be empty.");
        }

        _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _rootDirectory = Path.GetFullPath(opts.RootDirectory);
        var defaultRoot = Path.GetFullPath(BenchmarkPaths.GetDefaultBenchmarkRoot());
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        _isDefaultRoot = string.Equals(
            Path.TrimEndingDirectorySeparator(_rootDirectory),
            Path.TrimEndingDirectorySeparator(defaultRoot),
            comparison);
    }

    public PackageCacheOverrides ResolvePackageCacheOverrides()
    {
        if (_isDefaultRoot)
        {
            return new PackageCacheOverrides(
                NugetPackageCachePath: $"{BenchmarkPaths.DefaultWslCacheRootTilde}/{BenchmarkPaths.NuGetCacheSubdir}",
                NpmCachePath: $"{BenchmarkPaths.DefaultWslCacheRootTilde}/{BenchmarkPaths.NpmCacheSubdir}",
                PnpmCachePath: $"{BenchmarkPaths.DefaultWslCacheRootTilde}/{BenchmarkPaths.PnpmCacheSubdir}",
                UvCachePath: $"{BenchmarkPaths.DefaultWslCacheRootTilde}/{BenchmarkPaths.UvCacheSubdir}",
                CargoCachePath: $"{BenchmarkPaths.DefaultWslCacheRootTilde}/{BenchmarkPaths.CargoCacheSubdir}");
        }

        var cacheRoot = Path.Combine(_rootDirectory, BenchmarkPaths.CacheSubdir);
        return new PackageCacheOverrides(
            NugetPackageCachePath: Path.Combine(cacheRoot, BenchmarkPaths.NuGetCacheSubdir),
            NpmCachePath: Path.Combine(cacheRoot, BenchmarkPaths.NpmCacheSubdir),
            PnpmCachePath: Path.Combine(cacheRoot, BenchmarkPaths.PnpmCacheSubdir),
            UvCachePath: Path.Combine(cacheRoot, BenchmarkPaths.UvCacheSubdir),
            CargoCachePath: Path.Combine(cacheRoot, BenchmarkPaths.CargoCacheSubdir));
    }

    public bool HasPrewarmedCargoCache()
    {
        var cargoHostDir = ResolveHostCacheDirectory(ResolvePackageCacheOverrides().CargoCachePath);
        if (string.IsNullOrWhiteSpace(cargoHostDir))
        {
            return false;
        }

        return File.Exists(Path.Combine(cargoHostDir, ".package-cache"));
    }

    public async Task<BenchmarkCacheScrubResult> ScrubTargetPackagesAsync(
        BenchmarkInstance instance,
        string workspacePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var targetPackages = BenchmarkAntiCheatAuditor.ResolveTargetPackages(instance.Repo, workspacePath);
        if (targetPackages.Count == 0)
        {
            return new BenchmarkCacheScrubResult(0, 0, Array.Empty<string>());
        }

        var overrides = ResolvePackageCacheOverrides();
        var nugetHostDir = ResolveHostCacheDirectory(overrides.NugetPackageCachePath);
        var cargoHostDir = ResolveHostCacheDirectory(overrides.CargoCachePath);
        var uvHostDir = ResolveHostCacheDirectory(overrides.UvCachePath);

        var lockKey = ResolveHostCacheDirectory(_isDefaultRoot
            ? BenchmarkPaths.DefaultWslCacheRootTilde
            : Path.Combine(_rootDirectory, BenchmarkPaths.CacheSubdir));
        var cacheLock = _cacheRootLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));

        await cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var removedEntries = new List<string>();
            int preservedRequired = 0;

            if (!string.IsNullOrWhiteSpace(nugetHostDir) && Directory.Exists(nugetHostDir))
            {
                var requiredNuGet = CollectRequiredNuGetPackages(workspacePath);
                preservedRequired += ScrubNuGetCache(nugetHostDir, targetPackages, requiredNuGet, removedEntries);
            }

            if (!string.IsNullOrWhiteSpace(cargoHostDir) && Directory.Exists(cargoHostDir))
            {
                var requiredCargo = CollectRequiredCargoPackages(workspacePath);
                preservedRequired += ScrubCargoCache(cargoHostDir, targetPackages, requiredCargo, removedEntries);
            }

            if (!string.IsNullOrWhiteSpace(uvHostDir) && Directory.Exists(uvHostDir))
            {
                var pep503Targets = targetPackages
                    .Select(NormalizePep503Name)
                    .Where(n => n.Length > 0)
                    .ToHashSet(StringComparer.Ordinal);
                ScrubUvCache(uvHostDir, pep503Targets, removedEntries);
            }

            if (removedEntries.Count > 0)
            {
                _logger.LogInformation(
                    "Scrubbed {RemovedCount} target-package cache entry(ies) for '{InstanceId}' (preserved {PreservedCount} required transitive dep(s)).",
                    removedEntries.Count,
                    instance.InstanceId,
                    preservedRequired);
            }

            return new BenchmarkCacheScrubResult(removedEntries.Count, preservedRequired, removedEntries);
        }
        finally
        {
            cacheLock.Release();
        }
    }

    internal static HashSet<(string NormalizedId, string LowerVersion)> CollectRequiredNuGetPackages(string? workspacePath)
    {
        var required = new HashSet<(string, string)>();
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return required;
        }

        foreach (var assetsFile in EnumerateFilesNamed(workspacePath, ProjectAssetsFileName, skipObj: false))
        {
            var parentName = Path.GetFileName(Path.GetDirectoryName(assetsFile));
            if (!string.Equals(parentName, "obj", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var stream = File.OpenRead(assetsFile);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty(NuGetLibrariesProperty, out var libs) ||
                    libs.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var prop in libs.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object ||
                        !prop.Value.TryGetProperty(NuGetLibraryTypeProperty, out var typeProp) ||
                        typeProp.ValueKind != JsonValueKind.String ||
                        !string.Equals(typeProp.GetString(), NuGetLibraryTypePackage, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var slashIdx = prop.Name.IndexOf('/');
                    if (slashIdx <= 0 || slashIdx >= prop.Name.Length - 1)
                    {
                        continue;
                    }

                    var pkgId = BenchmarkAntiCheatAuditor.NormalizePackageIdentifier(prop.Name[..slashIdx]);
                    var version = prop.Name[(slashIdx + 1)..].Trim().ToLowerInvariant();
                    if (pkgId.Length > 0 && version.Length > 0)
                    {
                        required.Add((pkgId, version));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Justification: best-effort parse of project.assets.json skips corrupt or unreadable files.
            }
        }

        return required;
    }

    internal static HashSet<(string NormalizedName, string Version)> CollectRequiredCargoPackages(string? workspacePath)
    {
        var required = new HashSet<(string, string)>();
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
        {
            return required;
        }

        foreach (var lockFile in EnumerateFilesNamed(workspacePath, CargoLockFileName, skipObj: true))
        {
            try
            {
                bool inPackage = false;
                string? name = null;
                string? version = null;
                string? source = null;

                void FlushPackage()
                {
                    if (inPackage &&
                        !string.IsNullOrWhiteSpace(name) &&
                        !string.IsNullOrWhiteSpace(version) &&
                        !string.IsNullOrWhiteSpace(source) &&
                        source.StartsWith(CargoRegistrySourcePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        required.Add((BenchmarkAntiCheatAuditor.NormalizePackageIdentifier(name), version.Trim()));
                    }
                    name = null;
                    version = null;
                    source = null;
                }

                foreach (var rawLine in File.ReadLines(lockFile))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#'))
                    {
                        continue;
                    }

                    if (line.StartsWith("[[", StringComparison.Ordinal))
                    {
                        FlushPackage();
                        inPackage = string.Equals(line, "[[package]]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }

                    if (line.StartsWith('['))
                    {
                        FlushPackage();
                        inPackage = false;
                        continue;
                    }

                    if (!inPackage)
                    {
                        continue;
                    }

                    var match = CargoLockFieldRegex().Match(line);
                    if (!match.Success)
                    {
                        continue;
                    }

                    var key = match.Groups["key"].Value;
                    var value = match.Groups["dq"].Success ? match.Groups["dq"].Value : match.Groups["sq"].Value;
                    if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                    {
                        name = value;
                    }
                    else if (string.Equals(key, "version", StringComparison.OrdinalIgnoreCase))
                    {
                        version = value;
                    }
                    else if (string.Equals(key, "source", StringComparison.OrdinalIgnoreCase))
                    {
                        source = value;
                    }
                }

                FlushPackage();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Justification: best-effort parse of Cargo.lock skips unreadable files.
            }
        }

        return required;
    }

    internal static bool IsSafeCacheCleanupTarget(string? targetPath, string? cacheRootPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(cacheRootPath))
        {
            return false;
        }

        if (targetPath.Contains('\0') || cacheRootPath.Contains('\0'))
        {
            return false;
        }

        var normTarget = targetPath.Trim().Replace('\\', '/').TrimEnd('/');
        var normRoot = cacheRootPath.Trim().Replace('\\', '/').TrimEnd('/');
        if (normTarget.Length == 0 || normRoot.Length == 0)
        {
            return false;
        }

        if (normTarget.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(seg => seg is "." or ".."))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normTarget, normRoot, comparison))
        {
            return false;
        }

        if (!normTarget.StartsWith(normRoot + "/", comparison))
        {
            return false;
        }

        if (normTarget.StartsWith('/') && !normTarget.StartsWith("//", StringComparison.Ordinal))
        {
            var segments = normTarget.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < MinimumSafeWslCleanupSegments)
            {
                return false;
            }
        }

        return true;
    }

    private int ScrubNuGetCache(
        string nugetCacheDir,
        IReadOnlySet<string> targetPackages,
        HashSet<(string NormalizedId, string LowerVersion)> requiredNuGet,
        List<string> removedEntries)
    {
        int preservedCount = 0;
        IEnumerable<string> pkgDirs;
        try
        {
            pkgDirs = Directory.EnumerateDirectories(nugetCacheDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Skipping NuGet cache scrub at '{CacheDir}' due to I/O error.", nugetCacheDir);
            return 0;
        }

        foreach (var pkgDir in pkgDirs)
        {
            var dirName = Path.GetFileName(pkgDir);
            var normalizedId = BenchmarkAntiCheatAuditor.NormalizePackageIdentifier(dirName);
            if (!targetPackages.Contains(normalizedId))
            {
                continue;
            }

            bool allRemoved = true;
            IEnumerable<string> versionDirs;
            try
            {
                versionDirs = Directory.EnumerateDirectories(pkgDir).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Failed to enumerate NuGet package versions in '{PkgDir}'.", pkgDir);
                continue;
            }

            foreach (var versionDir in versionDirs)
            {
                var versionName = Path.GetFileName(versionDir).Trim().ToLowerInvariant();
                if (requiredNuGet.Contains((normalizedId, versionName)))
                {
                    preservedCount++;
                    allRemoved = false;
                    continue;
                }

                if (DeleteEntrySafely(versionDir, nugetCacheDir))
                {
                    removedEntries.Add($"nuget:{normalizedId}/{versionName}");
                }
                else
                {
                    allRemoved = false;
                }
            }

            if (allRemoved)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(pkgDir).Any())
                    {
                        DeleteEntrySafely(pkgDir, nugetCacheDir);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Failed to check emptiness of NuGet package dir '{PkgDir}'.", pkgDir);
                }
            }
        }

        return preservedCount;
    }

    private int ScrubCargoCache(
        string cargoCacheDir,
        IReadOnlySet<string> targetPackages,
        HashSet<(string NormalizedName, string Version)> requiredCargo,
        List<string> removedEntries)
    {
        int preservedCount = 0;
        var registryRoot = Path.Combine(cargoCacheDir, "registry");
        if (!Directory.Exists(registryRoot))
        {
            return 0;
        }

        preservedCount += ScrubCargoRegistrySubdir(Path.Combine(registryRoot, "src"), isDirectory: true, cargoCacheDir, targetPackages, requiredCargo, removedEntries);
        preservedCount += ScrubCargoRegistrySubdir(Path.Combine(registryRoot, "cache"), isDirectory: false, cargoCacheDir, targetPackages, requiredCargo, removedEntries);
        return preservedCount;
    }

    private int ScrubCargoRegistrySubdir(
        string registrySubdir,
        bool isDirectory,
        string cargoCacheDir,
        IReadOnlySet<string> targetPackages,
        HashSet<(string NormalizedName, string Version)> requiredCargo,
        List<string> removedEntries)
    {
        if (!Directory.Exists(registrySubdir))
        {
            return 0;
        }

        int preservedCount = 0;
        IEnumerable<string> indexDirs;
        try
        {
            indexDirs = Directory.EnumerateDirectories(registrySubdir).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Failed to enumerate Cargo registry index dirs in '{Dir}'.", registrySubdir);
            return 0;
        }

        foreach (var indexDir in indexDirs)
        {
            IEnumerable<string> entries;
            try
            {
                entries = (isDirectory ? Directory.EnumerateDirectories(indexDir) : Directory.EnumerateFiles(indexDir, "*.crate")).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Failed to enumerate Cargo entries in '{Dir}'.", indexDir);
                continue;
            }

            foreach (var entryPath in entries)
            {
                var entryName = Path.GetFileName(entryPath);
                var match = CargoArchiveOrDirRegex().Match(entryName);
                if (!match.Success)
                {
                    continue;
                }

                var normalizedCrate = BenchmarkAntiCheatAuditor.NormalizePackageIdentifier(match.Groups["crate"].Value);
                var version = match.Groups["ver"].Value;
                if (!targetPackages.Contains(normalizedCrate))
                {
                    continue;
                }

                if (requiredCargo.Contains((normalizedCrate, version)))
                {
                    preservedCount++;
                    continue;
                }

                if (DeleteEntrySafely(entryPath, cargoCacheDir))
                {
                    var kind = isDirectory ? "cargo-src" : "cargo-cache";
                    removedEntries.Add($"{kind}:{entryName}");
                }
            }
        }

        return preservedCount;
    }

    private void ScrubUvCache(
        string uvCacheDir,
        HashSet<string> pep503Targets,
        List<string> removedEntries)
    {
        IEnumerable<string> topDirs;
        try
        {
            topDirs = Directory.EnumerateDirectories(uvCacheDir).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Failed to enumerate uv cache directory '{Dir}'.", uvCacheDir);
            return;
        }

        foreach (var topDir in topDirs)
        {
            var topName = Path.GetFileName(topDir);
            if (!UvCacheContainerPrefixes.Any(prefix => topName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            ScrubUvContainerRecursive(topDir, uvCacheDir, pep503Targets, removedEntries, depth: 0);
        }
    }

    private void ScrubUvContainerRecursive(
        string currentDir,
        string uvCacheDir,
        HashSet<string> pep503Targets,
        List<string> removedEntries,
        int depth)
    {
        if (depth > 4)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir).ToList())
            {
                var fileName = Path.GetFileName(file);
                if (MatchesUvTargetName(fileName, pep503Targets) && DeleteEntrySafely(file, uvCacheDir))
                {
                    removedEntries.Add($"uv:{fileName}");
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(currentDir).ToList())
            {
                var dirName = Path.GetFileName(subDir);
                if (MatchesUvTargetName(dirName, pep503Targets))
                {
                    if (DeleteEntrySafely(subDir, uvCacheDir))
                    {
                        removedEntries.Add($"uv:{dirName}");
                    }
                    continue;
                }

                ScrubUvContainerRecursive(subDir, uvCacheDir, pep503Targets, removedEntries, depth + 1);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Failed to scrub uv cache subdirectory '{Dir}'.", currentDir);
        }
    }

    internal static bool MatchesUvTargetName(string entryName, HashSet<string> pep503Targets)
    {
        if (pep503Targets.Contains(NormalizePep503Name(entryName)))
        {
            return true;
        }

        if (entryName.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
        {
            var wheelMatch = UvWheelRegex().Match(entryName);
            return wheelMatch.Success && pep503Targets.Contains(NormalizePep503Name(wheelMatch.Groups["pkg"].Value));
        }

        var sdistMatch = UvSdistOrDirRegex().Match(entryName);
        return sdistMatch.Success && pep503Targets.Contains(NormalizePep503Name(sdistMatch.Groups["pkg"].Value));
    }

    private static string NormalizePep503Name(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? string.Empty
            : name.Trim().ToLowerInvariant().Replace('_', '-').Replace('.', '-');

    private string ResolveHostCacheDirectory(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return string.Empty;
        }

        var trimmed = configuredPath.Trim();
        var resolved = _pathResolver.ToHostPath(trimmed);
        if (!string.IsNullOrWhiteSpace(resolved) && !resolved.StartsWith('~'))
        {
            return resolved;
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile))
            {
                var rel = trimmed[2..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                return Path.Combine(profile, rel);
            }
        }

        return resolved ?? trimmed;
    }

    internal static bool HasIntermediateReparsePoint(string targetPath, string cacheRootPath) =>
        HasIntermediateReparsePoint(targetPath, cacheRootPath, IsSegmentReparsePoint, logger: null);

    internal static bool HasIntermediateReparsePoint(string targetPath, string cacheRootPath, ILogger? logger) =>
        HasIntermediateReparsePoint(targetPath, cacheRootPath, IsSegmentReparsePoint, logger);

    internal static bool HasIntermediateReparsePoint(
        string targetPath,
        string cacheRootPath,
        Func<string, bool> inspectSegment,
        ILogger? logger)
    {
        var normTarget = targetPath.Trim().TrimEnd('/', '\\');
        var normRoot = cacheRootPath.Trim().TrimEnd('/', '\\');
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        string? current = normTarget;
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if (inspectSegment(current))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                logger?.LogWarning(
                    ex,
                    "Failed to inspect cache path segment '{Segment}' under root '{Root}' for reparse points; failing closed.",
                    current,
                    normRoot);
                return true;
            }

            if (string.Equals(current.TrimEnd('/', '\\'), normRoot, comparison))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, comparison))
            {
                break;
            }

            current = parent;
        }

        return false;
    }

    private static bool IsSegmentReparsePoint(string segmentPath)
    {
        if (!Directory.Exists(segmentPath) && !File.Exists(segmentPath))
        {
            return false;
        }

        var attrs = File.GetAttributes(segmentPath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            return true;
        }

        var info = Directory.Exists(segmentPath)
            ? (FileSystemInfo)new DirectoryInfo(segmentPath)
            : new FileInfo(segmentPath);
        return info.LinkTarget != null;
    }

    private bool DeleteEntrySafely(string targetPath, string cacheRootPath)
    {
        if (!IsSafeCacheCleanupTarget(targetPath, cacheRootPath))
        {
            _logger.LogWarning("Refused unsafe cache cleanup target '{Target}' outside root '{Root}'.", targetPath, cacheRootPath);
            return false;
        }

        if (HasIntermediateReparsePoint(targetPath, cacheRootPath, _logger))
        {
            _logger.LogWarning("Refused cache cleanup target '{Target}' because it or an ancestor under '{Root}' is a symlink/reparse point.", targetPath, cacheRootPath);
            return false;
        }

        if (OperatingSystem.IsWindows() &&
            WslPathConverter.TryExtractWslUnc(targetPath, out var distro, out var linuxTarget) &&
            WslPathConverter.TryExtractWslUnc(cacheRootPath, out _, out var linuxRoot) &&
            IsSafeCacheCleanupTarget(linuxTarget, linuxRoot))
        {
            try
            {
                var wslArgs = new List<string>();
                if (!string.IsNullOrWhiteSpace(distro))
                {
                    wslArgs.AddRange(["-d", distro]);
                }
                wslArgs.AddRange(["--", "rm", "-rf", "--", linuxTarget]);

                var result = _processRunner.Run(new ProcessStartSpec
                {
                    FileName = WslExecutableName,
                    ArgumentList = wslArgs,
                    TimeoutSeconds = WslCleanupTimeoutSeconds
                });

                if (result.ExitCode == 0 && !Directory.Exists(targetPath) && !File.Exists(targetPath))
                {
                    return true;
                }

                _logger.LogDebug(
                    "WSL rm -rf for cache entry '{Target}' exited with {ExitCode}: {StdErr}",
                    targetPath, result.ExitCode, result.StandardError);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "WSL rm -rf failed for cache entry '{Target}'; falling back to managed delete.", targetPath);
            }
        }

        try
        {
            if (File.Exists(targetPath))
            {
                var attrs = File.GetAttributes(targetPath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(targetPath, attrs & ~FileAttributes.ReadOnly);
                }
                File.Delete(targetPath);
                return true;
            }

            if (Directory.Exists(targetPath))
            {
                ClearReadOnlyAttributesRecursive(targetPath);
                Directory.Delete(targetPath, recursive: true);
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to delete scrubbed cache entry '{Target}'.", targetPath);
            return false;
        }
    }

    private static void ClearReadOnlyAttributesRecursive(string directoryPath)
    {
        var pending = new Stack<string>();
        pending.Push(directoryPath);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                var dirAttrs = File.GetAttributes(current);
                if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
                if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(current, dirAttrs & ~FileAttributes.ReadOnly);
                }

                foreach (var file in Directory.EnumerateFiles(current))
                {
                    var fileAttrs = File.GetAttributes(file);
                    if ((fileAttrs & FileAttributes.ReparsePoint) == 0 && (fileAttrs & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, fileAttrs & ~FileAttributes.ReadOnly);
                    }
                }

                foreach (var subDir in Directory.EnumerateDirectories(current))
                {
                    pending.Push(subDir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Justification: best-effort attribute clearing continues before Directory.Delete reports any remaining failure.
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesNamed(string workspacePath, string fileName, bool skipObj)
    {
        var pending = new Stack<string>();
        pending.Push(workspacePath);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var name = Path.GetFileName(subDir);
                if (SkippedWorkspaceScanDirs.Contains(name))
                {
                    continue;
                }
                if (skipObj && (string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                pending.Push(subDir);
            }
        }
    }
}
