using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Benchmark.Cli.Verification;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Benchmark.Cli.Tests.Verification;

public sealed class BenchmarkDependencyPrewarmerTests : IDisposable
{
    private readonly string _tempRoot;

    public BenchmarkDependencyPrewarmerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-prewarm-tests-{Guid.NewGuid():N}");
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
    public void BuildPythonPrewarmCommand_IncludesConstraintsCaBundleAndReadyMarker()
    {
        var cmd = BenchmarkDependencyPrewarmer.BuildPythonPrewarmCommand("/workspace/task-1", ["Werkzeug<3.0"]);

        Assert.Contains("python3 -m venv '/workspace/task-1/.venv'", cmd);
        Assert.Contains("REQUESTS_CA_BUNDLE", cmd);
        Assert.Contains("'/workspace/task-1/.venv/.ncf-pip-constraints'", cmd);
        Assert.Contains("PIP_CONSTRAINT='/workspace/task-1/.venv/.ncf-pip-constraints'", cmd);
        Assert.Contains("'Werkzeug<3.0'", cmd);
        Assert.Contains("'/workspace/task-1/.venv'/bin/python -m pytest --version >/dev/null", cmd);
        Assert.Contains("touch '/workspace/task-1/.venv/.ncf-bench-deps-ok'", cmd);
    }

    [Fact]
    public void BuildNodePrewarmCommand_StagesYarnAndJestReporterWithPeerEviction()
    {
        var ws = Path.Combine(_tempRoot, "node-ws");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "yarn.lock"), "");
        File.WriteAllText(Path.Combine(ws, "package.json"), """{"devDependencies":{"jest":"^29.0.0"}}""");

        var cmd = BenchmarkDependencyPrewarmer.BuildNodePrewarmCommand(ws, "/workspace/task-1", customTestCommand: null);

        Assert.Contains("'/workspace/task-1/node_modules/.ncf-bench-pm'", cmd);
        Assert.Contains("yarn install --frozen-lockfile", cmd);
        Assert.Contains("touch node_modules/.ncf-bench-deps-ok", cmd);
        Assert.Contains("'/workspace/task-1/node_modules/.ncf-bench-reporters/jest-junit'", cmd);
        Assert.Contains("rm -rf '/workspace/task-1/node_modules/.ncf-bench-reporters/jest-junit'/node_modules/jest", cmd);
    }

    [Fact]
    public void DiscoverDotNetRestoreTargets_HandlesMultiSolutionRootAndCustomTestCommandTarget()
    {
        var ws = Path.Combine(_tempRoot, "cs-multi-root");
        Directory.CreateDirectory(Path.Combine(ws, "tests"));
        File.WriteAllText(Path.Combine(ws, "Main.sln"),
            """
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Main", "Main.csproj", "{11111111-1111-1111-1111-111111111111}"
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Main.Tests", "tests\Main.Tests.csproj", "{22222222-2222-2222-2222-222222222222}"
            """);
        File.WriteAllText(Path.Combine(ws, "Main.Samples.sln"),
            """
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Sample", "Sample.csproj", "{33333333-3333-3333-3333-333333333333}"
            """);
        File.WriteAllText(Path.Combine(ws, "tests", "Special.Tests.csproj"), "<Project />");

        var ranked = BenchmarkTestCommandResolver.DiscoverDotNetRestoreTargets(ws, customTestCommand: null);
        Assert.Equal(["Main.sln"], ranked);

        var fromCustom = BenchmarkTestCommandResolver.DiscoverDotNetRestoreTargets(ws, "dotnet test tests/Special.Tests.csproj --no-build");
        Assert.Equal(["tests/Special.Tests.csproj"], fromCustom);
    }

    [Fact]
    public async Task PrewarmAsync_Success_RunsOnlineWithBlockedHostsScrubsAndRemovesContainer()
    {
        var ws = Path.Combine(_tempRoot, "py-ws");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "pyproject.toml"), "[project]\nname='demo'\n");

        SandboxScopeDescriptor? capturedScope = null;
        var isolatedCaches = new PackageCacheOverrides(NugetPackageCachePath: "/iso/nuget", CargoCachePath: "/iso/cargo");

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(10)));

        var containerFactoryMock = new Mock<IContainerEnvironmentFactory>();
        containerFactoryMock.Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxScopeDescriptor, CancellationToken>((s, _) => capturedScope = s)
            .ReturnsAsync(envMock.Object);

        var cacheIsolationMock = new Mock<IBenchmarkCacheIsolationService>();
        cacheIsolationMock.Setup(c => c.ResolvePackageCacheOverrides()).Returns(isolatedCaches);
        cacheIsolationMock.Setup(c => c.ScrubTargetPackagesAsync(It.IsAny<BenchmarkInstance>(), ws, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkCacheScrubResult(0, 0, Array.Empty<string>()));

        var prewarmer = new BenchmarkDependencyPrewarmer(
            containerFactoryMock.Object,
            cacheIsolationMock.Object,
            NullLogger<BenchmarkDependencyPrewarmer>.Instance);

        var instance = new BenchmarkInstance
        {
            InstanceId = "py-1",
            Language = BenchmarkLanguages.Python,
            Repo = "owner/demo",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        var result = await prewarmer.PrewarmAsync(instance, ws, "/workspace/task-1", ExecutionMode.ContainerSandbox);

        Assert.True(result.Succeeded);
        Assert.Equal(["/workspace/task-1/.venv/bin"], result.ExtraPathDirectories);
        Assert.NotNull(capturedScope);
        Assert.False(capturedScope.DisableNetwork);
        Assert.False(capturedScope.ReadOnlyPackageCaches);
        Assert.False(capturedScope.MountHostDotnetTools);
        Assert.False(capturedScope.MountAcpHostPaths);
        Assert.Equal(isolatedCaches, capturedScope.PackageCacheOverrides);
        Assert.Equal(BenchmarkDefaults.BlockedAntiCheatHosts, capturedScope.BlockedHosts);
        containerFactoryMock.Verify(f => f.RemoveContainerAsync(capturedScope, CancellationToken.None), Times.Once);
        cacheIsolationMock.Verify(c => c.ScrubTargetPackagesAsync(instance, ws, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PrewarmAsync_NonZeroExit_ReturnsFailureWithDiagnosticsAndRemovesContainer()
    {
        var ws = Path.Combine(_tempRoot, "rs-ws");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "Cargo.toml"), "[package]\nname='demo'\n");

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(101, string.Empty, "error: failed to fetch crates", TimeSpan.FromMilliseconds(10)));

        var containerFactoryMock = new Mock<IContainerEnvironmentFactory>();
        containerFactoryMock.Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var cacheIsolationMock = new Mock<IBenchmarkCacheIsolationService>();
        cacheIsolationMock.Setup(c => c.ResolvePackageCacheOverrides()).Returns(new PackageCacheOverrides());

        var prewarmer = new BenchmarkDependencyPrewarmer(
            containerFactoryMock.Object,
            cacheIsolationMock.Object,
            NullLogger<BenchmarkDependencyPrewarmer>.Instance);

        var instance = new BenchmarkInstance
        {
            InstanceId = "rs-1",
            Language = BenchmarkLanguages.Rust,
            Repo = "owner/demo",
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };

        var result = await prewarmer.PrewarmAsync(instance, ws, "/workspace/task-1", ExecutionMode.ContainerSandbox);

        Assert.False(result.Succeeded);
        Assert.Contains("exit code 101", result.ErrorMessage);
        Assert.Contains("failed to fetch crates", result.DiagnosticOutput);
        containerFactoryMock.Verify(f => f.RemoveContainerAsync(It.IsAny<SandboxScopeDescriptor>(), CancellationToken.None), Times.Once);
        cacheIsolationMock.Verify(c => c.ScrubTargetPackagesAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
