using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Benchmark.Cli.Engine;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Benchmark.Cli.Tests.Engine;

public sealed class BenchmarkCacheIsolationServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public BenchmarkCacheIsolationServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cache-iso-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ResolvePackageCacheOverrides_UsesTildePathsForDefaultRoot_AndScopedPathsForCustomRoot()
    {
        var pathResolver = new Mock<IWorkspacePathResolver>();
        var processRunner = new Mock<IProcessRunner>();

        var defaultService = new BenchmarkCacheIsolationService(
            Options.Create(new BenchmarkWorkspaceOptions()),
            pathResolver.Object,
            processRunner.Object,
            NullLogger<BenchmarkCacheIsolationService>.Instance);
        var defaultOverrides = defaultService.ResolvePackageCacheOverrides();
        Assert.Equal("~/.nightcodeforge/benchmarks/cache/nuget", defaultOverrides.NugetPackageCachePath);
        Assert.Equal("~/.nightcodeforge/benchmarks/cache/npm", defaultOverrides.NpmCachePath);
        Assert.Equal("~/.nightcodeforge/benchmarks/cache/pnpm", defaultOverrides.PnpmCachePath);
        Assert.Equal("~/.nightcodeforge/benchmarks/cache/uv", defaultOverrides.UvCachePath);
        Assert.Equal("~/.nightcodeforge/benchmarks/cache/cargo", defaultOverrides.CargoCachePath);

        var customService = new BenchmarkCacheIsolationService(
            Options.Create(new BenchmarkWorkspaceOptions { RootDirectory = _tempRoot }),
            pathResolver.Object,
            processRunner.Object,
            NullLogger<BenchmarkCacheIsolationService>.Instance);
        var customOverrides = customService.ResolvePackageCacheOverrides();
        Assert.Equal(Path.Combine(_tempRoot, "cache", "nuget"), customOverrides.NugetPackageCachePath);
        Assert.Equal(Path.Combine(_tempRoot, "cache", "cargo"), customOverrides.CargoCachePath);
        Assert.Equal(Path.Combine(_tempRoot, "cache", "uv"), customOverrides.UvCachePath);
    }

    [Fact]
    public async Task ScrubTargetPackagesAsync_NuGet_PreservesRequiredTransitiveVersionAndRemovesOtherVersions()
    {
        var workspaceDir = Path.Combine(_tempRoot, "wks-cs");
        var objDir = Path.Combine(workspaceDir, "tests", "App.Tests", "obj");
        Directory.CreateDirectory(objDir);
        await File.WriteAllTextAsync(Path.Combine(objDir, "project.assets.json"),
            """
            {
              "libraries": {
                "Spectre.Console/0.42.0": { "type": "package" },
                "Spectre.Console/0.99.0": { "type": "project" },
                "Newtonsoft.Json/13.0.3": { "type": "package" }
              }
            }
            """);

        var nugetRoot = Path.Combine(_tempRoot, "cache", "nuget");
        var requiredDir = Path.Combine(nugetRoot, "spectre.console", "0.42.0");
        var leakedDir = Path.Combine(nugetRoot, "spectre.console", "0.43.0");
        var otherPkgDir = Path.Combine(nugetRoot, "newtonsoft.json", "13.0.3");
        Directory.CreateDirectory(requiredDir);
        Directory.CreateDirectory(leakedDir);
        Directory.CreateDirectory(otherPkgDir);
        await File.WriteAllTextAsync(Path.Combine(leakedDir, "spectre.console.0.43.0.nupkg"), "leak");

        var service = CreateService(_tempRoot);
        var instance = new BenchmarkInstance
        {
            InstanceId = "sc-1",
            Language = BenchmarkLanguages.CSharp,
            Repo = "spectreconsole/spectre.console",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        var result = await service.ScrubTargetPackagesAsync(instance, workspaceDir);

        Assert.Equal(1, result.RemovedEntryCount);
        Assert.Equal(1, result.PreservedRequiredCount);
        Assert.True(Directory.Exists(requiredDir));
        Assert.False(Directory.Exists(leakedDir));
        Assert.True(Directory.Exists(otherPkgDir));
    }

    [Fact]
    public async Task ScrubTargetPackagesAsync_Cargo_PreservesRequiredRegistryDepAndRemovesLeakedVersions()
    {
        var workspaceDir = Path.Combine(_tempRoot, "wks-rs");
        Directory.CreateDirectory(workspaceDir);
        await File.WriteAllTextAsync(Path.Combine(workspaceDir, "Cargo.toml"),
            """
            [package]
            name = "grep-regex"
            version = "0.1.10"
            """);
        await File.WriteAllTextAsync(Path.Combine(workspaceDir, "Cargo.lock"),
            """
            [[package]]
            name = "grep-regex"
            version = "0.1.9"
            source = "registry+https://github.com/rust-lang/crates.io-index"

            [[package]]
            name = "grep-regex"
            version = "0.1.11"
            """);

        var cargoSrc = Path.Combine(_tempRoot, "cache", "cargo", "registry", "src", "index.crates.io-abc");
        var cargoCache = Path.Combine(_tempRoot, "cache", "cargo", "registry", "cache", "index.crates.io-abc");
        Directory.CreateDirectory(cargoSrc);
        Directory.CreateDirectory(cargoCache);

        var requiredSrc = Path.Combine(cargoSrc, "grep-regex-0.1.9");
        var leakedSrc = Path.Combine(cargoSrc, "grep-regex-0.1.11");
        var leakedArchive = Path.Combine(cargoCache, "grep-regex-0.1.11.crate");
        var otherSrc = Path.Combine(cargoSrc, "regex-1.10.0");
        Directory.CreateDirectory(requiredSrc);
        Directory.CreateDirectory(leakedSrc);
        Directory.CreateDirectory(otherSrc);
        await File.WriteAllTextAsync(leakedArchive, "crate");

        var service = CreateService(_tempRoot);
        var instance = new BenchmarkInstance
        {
            InstanceId = "rs-1",
            Language = BenchmarkLanguages.Rust,
            Repo = "BurntSushi/ripgrep",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        var result = await service.ScrubTargetPackagesAsync(instance, workspaceDir);

        Assert.Equal(2, result.RemovedEntryCount);
        Assert.Equal(1, result.PreservedRequiredCount);
        Assert.True(Directory.Exists(requiredSrc));
        Assert.False(Directory.Exists(leakedSrc));
        Assert.False(File.Exists(leakedArchive));
        Assert.True(Directory.Exists(otherSrc));
    }

    [Fact]
    public async Task ScrubTargetPackagesAsync_Python_ReadsPyprojectAndSetupCfg_AndScrubsUvCache()
    {
        var workspaceDir = Path.Combine(_tempRoot, "wks-py");
        Directory.CreateDirectory(workspaceDir);
        await File.WriteAllTextAsync(Path.Combine(workspaceDir, "pyproject.toml"),
            """
            [project]
            name = "my_cool.pkg"
            version = "1.0.0"
            """);
        await File.WriteAllTextAsync(Path.Combine(workspaceDir, "setup.cfg"),
            """
            [metadata]
            name = alt_pkg_name
            """);

        var uvWheels = Path.Combine(_tempRoot, "cache", "uv", "wheels-v1");
        Directory.CreateDirectory(uvWheels);
        var leakedWheel = Path.Combine(uvWheels, "my_cool_pkg-1.2.3-py3-none-any.whl");
        var leakedAlt = Path.Combine(uvWheels, "alt-pkg-name-2.0.0-py3-none-any.whl");
        var otherWheel = Path.Combine(uvWheels, "requests-2.31.0-py3-none-any.whl");
        await File.WriteAllTextAsync(leakedWheel, "whl");
        await File.WriteAllTextAsync(leakedAlt, "whl");
        await File.WriteAllTextAsync(otherWheel, "whl");

        var service = CreateService(_tempRoot);
        var instance = new BenchmarkInstance
        {
            InstanceId = "py-1",
            Language = BenchmarkLanguages.Python,
            Repo = "owner/unrelated-slug",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        var result = await service.ScrubTargetPackagesAsync(instance, workspaceDir);

        Assert.Equal(2, result.RemovedEntryCount);
        Assert.False(File.Exists(leakedWheel));
        Assert.False(File.Exists(leakedAlt));
        Assert.True(File.Exists(otherWheel));
    }

    [Fact]
    public void IsSafeCacheCleanupTarget_RejectsRootTraversalAndOutsidePaths()
    {
        Assert.False(BenchmarkCacheIsolationService.IsSafeCacheCleanupTarget("/home/u/.nightcodeforge/benchmarks/cache", "/home/u/.nightcodeforge/benchmarks/cache"));
        Assert.False(BenchmarkCacheIsolationService.IsSafeCacheCleanupTarget("/home/u/.nightcodeforge/benchmarks/cache/../repos/x", "/home/u/.nightcodeforge/benchmarks/cache"));
        Assert.False(BenchmarkCacheIsolationService.IsSafeCacheCleanupTarget("/tmp/other", "/home/u/.nightcodeforge/benchmarks/cache"));
        Assert.False(BenchmarkCacheIsolationService.IsSafeCacheCleanupTarget("/a/b/c", "/a/b"));
        Assert.True(BenchmarkCacheIsolationService.IsSafeCacheCleanupTarget("/home/u/.nightcodeforge/benchmarks/cache/nuget/foo", "/home/u/.nightcodeforge/benchmarks/cache/nuget"));
    }

    [Fact]
    public void HasPrewarmedCargoCache_ResolvesDefaultTildePathThroughPathResolver()
    {
        var fakeCargoHost = Path.Combine(_tempRoot, "resolved-cargo");
        Directory.CreateDirectory(fakeCargoHost);

        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath("~/.nightcodeforge/benchmarks/cache/cargo")).Returns(fakeCargoHost);

        var service = new BenchmarkCacheIsolationService(
            Options.Create(new BenchmarkWorkspaceOptions()),
            pathResolver.Object,
            Mock.Of<IProcessRunner>(),
            NullLogger<BenchmarkCacheIsolationService>.Instance);

        Assert.False(service.HasPrewarmedCargoCache());
        File.WriteAllText(Path.Combine(fakeCargoHost, ".package-cache"), string.Empty);
        Assert.True(service.HasPrewarmedCargoCache());
    }

    [Fact]
    public async Task ScrubTargetPackagesAsync_Uv_DoesNotFalselyScrubPrefixCollidingPackages()
    {
        var workspaceDir = Path.Combine(_tempRoot, "wks-uv-collision");
        Directory.CreateDirectory(workspaceDir);
        await File.WriteAllTextAsync(Path.Combine(workspaceDir, "pyproject.toml"),
            """
            [project]
            name = "foo"
            version = "1.0.0"
            """);

        var uvWheels = Path.Combine(_tempRoot, "cache", "uv", "wheels-v1");
        Directory.CreateDirectory(uvWheels);
        var targetWheel = Path.Combine(uvWheels, "foo-1.2.3-py3-none-any.whl");
        var targetSdist = Path.Combine(uvWheels, "foo-1.2.3.tar.gz");
        var collisionWheel = Path.Combine(uvWheels, "foo-2-bar-1.0.0.whl");
        var collisionPepWheel = Path.Combine(uvWheels, "foo-2-bar-1.0.0-py3-none-any.whl");
        var collisionSdist = Path.Combine(uvWheels, "foo-2-bar-1.0.0.tar.gz");
        await File.WriteAllTextAsync(targetWheel, "w");
        await File.WriteAllTextAsync(targetSdist, "s");
        await File.WriteAllTextAsync(collisionWheel, "w");
        await File.WriteAllTextAsync(collisionPepWheel, "w");
        await File.WriteAllTextAsync(collisionSdist, "s");

        var service = CreateService(_tempRoot);
        var instance = new BenchmarkInstance
        {
            InstanceId = "py-collision",
            Language = BenchmarkLanguages.Python,
            Repo = "owner/unrelated",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        var result = await service.ScrubTargetPackagesAsync(instance, workspaceDir);

        Assert.Equal(2, result.RemovedEntryCount);
        Assert.False(File.Exists(targetWheel));
        Assert.False(File.Exists(targetSdist));
        Assert.True(File.Exists(collisionWheel));
        Assert.True(File.Exists(collisionPepWheel));
        Assert.True(File.Exists(collisionSdist));
    }

    [Fact]
    public void HasIntermediateReparsePoint_DetectsSymlinkInCachePath()
    {
        var cacheRoot = Path.Combine(_tempRoot, "cache-sym");
        var realDir = Path.Combine(_tempRoot, "real-outside");
        var linkDir = Path.Combine(cacheRoot, "nuget", "linked-pkg");
        Directory.CreateDirectory(Path.Combine(cacheRoot, "nuget"));
        Directory.CreateDirectory(realDir);
        var targetInsideLink = Path.Combine(linkDir, "1.0.0");

        try
        {
            Directory.CreateSymbolicLink(linkDir, realDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Non-elevated Windows without Developer Mode may disallow symlink creation; skip assertion gracefully.
            return;
        }

        Assert.True(BenchmarkCacheIsolationService.HasIntermediateReparsePoint(targetInsideLink, cacheRoot));
        Assert.False(BenchmarkCacheIsolationService.HasIntermediateReparsePoint(Path.Combine(cacheRoot, "nuget", "normal-pkg"), cacheRoot));
    }

    [Fact]
    public void HasIntermediateReparsePoint_FailsClosedAndLogsWarning_WhenInspectionThrows()
    {
        var cacheRoot = Path.Combine(_tempRoot, "cache-err");
        var target = Path.Combine(cacheRoot, "nuget", "pkg");
        var logged = new List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Ex)>();
        var logger = new RecordingLogger(logged);

        var result = BenchmarkCacheIsolationService.HasIntermediateReparsePoint(
            target,
            cacheRoot,
            _ => throw new UnauthorizedAccessException("access denied"),
            logger);

        Assert.True(result);
        Assert.Contains(logged, e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Warning &&
            e.Ex is UnauthorizedAccessException &&
            e.Message.Contains(target, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RecordingLogger(List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Ex)> entries)
        : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception), exception));
    }

    private static BenchmarkCacheIsolationService CreateService(string rootDir)
    {
        var pathResolver = new Mock<IWorkspacePathResolver>();
        pathResolver.Setup(p => p.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        return new BenchmarkCacheIsolationService(
            Options.Create(new BenchmarkWorkspaceOptions { RootDirectory = rootDir }),
            pathResolver.Object,
            Mock.Of<IProcessRunner>(),
            NullLogger<BenchmarkCacheIsolationService>.Instance);
    }
}
