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

        var cmd = BenchmarkDependencyPrewarmer.BuildNodePrewarmCommand(ws, "/workspace/task-1", customTestCommand: null, NullLogger.Instance);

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

    [Fact]
    public async Task PrewarmAsync_DotNet_SerializesConcurrentRestoresSharingNuGetCache()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var ws1 = Path.Combine(_tempRoot, "cs-ws-1");
        var ws2 = Path.Combine(_tempRoot, "cs-ws-2");
        Directory.CreateDirectory(ws1);
        Directory.CreateDirectory(ws2);
        await File.WriteAllTextAsync(Path.Combine(ws1, "App1.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(ws2, "App2.csproj"), "<Project />");

        var sharedNugetPath = Path.Combine(_tempRoot, "shared-nuget-" + Guid.NewGuid().ToString("N"));
        var isolatedCaches = new PackageCacheOverrides(NugetPackageCachePath: sharedNugetPath);

        int activeCount = 0;
        int maxConcurrent = 0;
        int executeCalls = 0;
        int containersCreated = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondContainerCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var callNum = Interlocked.Increment(ref executeCalls);
                var current = Interlocked.Increment(ref activeCount);
                int prev;
                do
                {
                    prev = maxConcurrent;
                    if (current <= prev)
                    {
                        break;
                    }
                }
                while (Interlocked.CompareExchange(ref maxConcurrent, current, prev) != prev);

                try
                {
                    if (callNum == 1)
                    {
                        firstEntered.TrySetResult();
                        await releaseFirst.Task.WaitAsync(timeout);
                    }
                    else
                    {
                        secondEntered.TrySetResult();
                    }

                    return new CommandResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(1));
                }
                finally
                {
                    Interlocked.Decrement(ref activeCount);
                }
            });

        var containerFactoryMock = new Mock<IContainerEnvironmentFactory>();
        containerFactoryMock.Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref containersCreated) == 2)
                {
                    secondContainerCreated.TrySetResult();
                }

                return Task.FromResult(envMock.Object);
            });

        var cacheIsolationMock = new Mock<IBenchmarkCacheIsolationService>();
        cacheIsolationMock.Setup(c => c.ResolvePackageCacheOverrides()).Returns(isolatedCaches);
        cacheIsolationMock.Setup(c => c.ScrubTargetPackagesAsync(It.IsAny<BenchmarkInstance>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkCacheScrubResult(0, 0, Array.Empty<string>()));

        var prewarmer = new BenchmarkDependencyPrewarmer(
            containerFactoryMock.Object,
            cacheIsolationMock.Object,
            NullLogger<BenchmarkDependencyPrewarmer>.Instance);

        var instance1 = CreateDotNetInstance("cs-1", "owner/app1");
        var instance2 = CreateDotNetInstance("cs-2", "owner/app2");

        var task1 = prewarmer.PrewarmAsync(instance1, ws1, "/workspace/task-1", ExecutionMode.ContainerSandbox);
        await firstEntered.Task.WaitAsync(timeout);

        var task2 = prewarmer.PrewarmAsync(instance2, ws2, "/workspace/task-2", ExecutionMode.ContainerSandbox);
        await secondContainerCreated.Task.WaitAsync(timeout);
        await Task.Yield();

        Assert.False(secondEntered.Task.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref executeCalls));

        releaseFirst.TrySetResult();
        await secondEntered.Task.WaitAsync(timeout);

        var results = await Task.WhenAll(task1, task2).WaitAsync(timeout);

        Assert.All(results, r => Assert.True(r.Succeeded));
        Assert.Equal(1, maxConcurrent);
    }

    [Fact]
    public async Task PrewarmAsync_DotNet_ReleasesNuGetCacheLockOnException()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var ws = Path.Combine(_tempRoot, "cs-ws-ex");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "App.csproj"), "<Project />");

        var sharedNugetPath = Path.Combine(_tempRoot, "shared-nuget-ex-" + Guid.NewGuid().ToString("N"));
        var isolatedCaches = new PackageCacheOverrides(NugetPackageCachePath: sharedNugetPath);

        int calls = 0;
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return Task.FromException<CommandResult>(new InvalidOperationException("boom"));
                }

                return Task.FromResult(new CommandResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(1)));
            });

        var containerFactoryMock = new Mock<IContainerEnvironmentFactory>();
        containerFactoryMock.Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var cacheIsolationMock = new Mock<IBenchmarkCacheIsolationService>();
        cacheIsolationMock.Setup(c => c.ResolvePackageCacheOverrides()).Returns(isolatedCaches);
        cacheIsolationMock.Setup(c => c.ScrubTargetPackagesAsync(It.IsAny<BenchmarkInstance>(), ws, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkCacheScrubResult(0, 0, Array.Empty<string>()));

        var prewarmer = new BenchmarkDependencyPrewarmer(
            containerFactoryMock.Object,
            cacheIsolationMock.Object,
            NullLogger<BenchmarkDependencyPrewarmer>.Instance);

        var first = await prewarmer.PrewarmAsync(CreateDotNetInstance("cs-ex-1", "owner/app"), ws, "/workspace/task-1", ExecutionMode.ContainerSandbox).WaitAsync(timeout);
        var second = await prewarmer.PrewarmAsync(CreateDotNetInstance("cs-ex-2", "owner/app"), ws, "/workspace/task-2", ExecutionMode.ContainerSandbox).WaitAsync(timeout);

        Assert.False(first.Succeeded);
        Assert.Contains("boom", first.ErrorMessage);
        Assert.True(second.Succeeded);
    }

    [Fact]
    public async Task PrewarmAsync_DotNet_ReleasesNuGetCacheLockOnCancellation()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var ws = Path.Combine(_tempRoot, "cs-ws-cancel");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "App.csproj"), "<Project />");

        var sharedNugetPath = Path.Combine(_tempRoot, "shared-nuget-cancel-" + Guid.NewGuid().ToString("N"));
        var isolatedCaches = new PackageCacheOverrides(NugetPackageCachePath: sharedNugetPath);

        int calls = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>(async (_, _, _, _, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }

                return new CommandResult(0, "ok", string.Empty, TimeSpan.FromMilliseconds(1));
            });

        var containerFactoryMock = new Mock<IContainerEnvironmentFactory>();
        containerFactoryMock.Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var cacheIsolationMock = new Mock<IBenchmarkCacheIsolationService>();
        cacheIsolationMock.Setup(c => c.ResolvePackageCacheOverrides()).Returns(isolatedCaches);
        cacheIsolationMock.Setup(c => c.ScrubTargetPackagesAsync(It.IsAny<BenchmarkInstance>(), ws, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BenchmarkCacheScrubResult(0, 0, Array.Empty<string>()));

        var prewarmer = new BenchmarkDependencyPrewarmer(
            containerFactoryMock.Object,
            cacheIsolationMock.Object,
            NullLogger<BenchmarkDependencyPrewarmer>.Instance);

        using var cts = new CancellationTokenSource();
        var firstTask = prewarmer.PrewarmAsync(CreateDotNetInstance("cs-c-1", "owner/app"), ws, "/workspace/task-1", ExecutionMode.ContainerSandbox, cts.Token);
        await firstEntered.Task.WaitAsync(timeout);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstTask.WaitAsync(timeout));

        var second = await prewarmer.PrewarmAsync(CreateDotNetInstance("cs-c-2", "owner/app"), ws, "/workspace/task-2", ExecutionMode.ContainerSandbox).WaitAsync(timeout);
        Assert.True(second.Succeeded);
    }

    [Fact]
    public void NormalizeNuGetCacheLockKey_NormalizesSlashesTrailingSeparatorsTildeAndNull()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(string.IsNullOrWhiteSpace(userProfile));

        var expectedDefault = Path.Combine(userProfile, ".nuget", "packages").Replace('\\', '/').TrimEnd('/');

        Assert.Equal(expectedDefault, BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey(null));
        Assert.Equal(expectedDefault, BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey("   "));
        Assert.Equal(expectedDefault, BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey("~/.nuget/packages"));
        Assert.Equal(expectedDefault, BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey(@"~\.nuget\packages\"));
        Assert.Equal("C:/cache/nuget", BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey(@"C:\cache\nuget\"));
        Assert.Equal("C:/cache/nuget", BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey("C:/cache/nuget/"));
        Assert.Equal("/cache/nuget", BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey("/cache/nuget/"));
        Assert.Equal("/", BenchmarkDependencyPrewarmer.NormalizeNuGetCacheLockKey("/"));
    }

    [Fact]
    public void BuildNodePrewarmCommand_LogsWarning_WhenPackageJsonReadFails()
    {
        var ws = Path.Combine(_tempRoot, "node-unreadable-pkg");
        Directory.CreateDirectory(ws);
        // Creating a directory named package.json makes File.Exists return false on Windows/Linux?
        // Actually use an exclusive FileShare.None lock so File.ReadAllText throws IOException!
        var pkgPath = Path.Combine(ws, "package.json");
        File.WriteAllText(pkgPath, """{"devDependencies":{"jest":"^29.0.0"}}""");

        var logged = new List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Ex)>();
        var logger = new RecordingLogger(logged);

        using (new FileStream(pkgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var cmd = BenchmarkDependencyPrewarmer.BuildNodePrewarmCommand(ws, "/workspace/task-1", customTestCommand: null, logger);
            Assert.NotNull(cmd);
        }

        Assert.Contains(logged, entry =>
            entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning &&
            entry.Ex is IOException or UnauthorizedAccessException &&
            entry.Message.Contains("package.json", StringComparison.OrdinalIgnoreCase));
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

    private static BenchmarkInstance CreateDotNetInstance(string instanceId, string repo) =>
        new()
        {
            InstanceId = instanceId,
            Language = BenchmarkLanguages.CSharp,
            Repo = repo,
            BaseCommit = "abc",
            ProblemStatement = "Fix"
        };
}
