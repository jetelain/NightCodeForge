using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Tests.Fixtures;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1255BSandboxRuntimeTests : IDisposable
{
    private const string SecretSentinelValue = "super-secret-license-987654321";
    private const string CustomEnvLabelInspectToken = "{{if .Config.Labels}}{{index .Config.Labels \"" + ContainerExecutorOptions.CustomEnvHashLabelKey + "\"}}{{end}}";

    private readonly string _tempRoot;
    private readonly string _workspaceDir;
    private readonly string _refDir;

    public Step1255BSandboxRuntimeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-1255b-rt-{Guid.NewGuid():N}");
        _workspaceDir = Path.Combine(_tempRoot, "wks", "42");
        _refDir = Path.Combine(_tempRoot, "shared-lib");
        Directory.CreateDirectory(Path.Combine(_workspaceDir, "clone"));
        Directory.CreateDirectory(_refDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup contention.
        }
    }

    [Fact]
    public void BuildDockerRun_ForwardsSecretViaEnvironmentOnly_NeverInArgsOrCommand_AndSetsWslEnv()
    {
        var secretVar = new ResolvedSandboxEnvVar("ACME_LICENSE_KEY", SecretSentinelValue, IsSecret: true, FromGlobal: true, Guid.NewGuid());
        var plainVar = new ResolvedSandboxEnvVar("BUILD_FLAVOR", "ci", IsSecret: false, FromGlobal: false, Guid.NewGuid());

        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-test-secret",
            ContainerImage = "alpine",
            HostWorkspacePath = _workspaceDir,
            UseWsl = true,
            WslDistribution = "Ubuntu",
            ExpandTildeInMounts = true,
            WslUserName = "wsluser",
            ProtectCloneWorkingTree = false,
            CustomEnvironmentVariables = [secretVar, plainVar],
            CustomEnvironmentHash = "abc123def456",
            ExtraEnvironmentVariables = new Dictionary<string, string>
            {
                // Even if accidentally mirrored here, secret key must never leak into CLI args.
                ["ACME_LICENSE_KEY"] = SecretSentinelValue
            }
        };

        var args = ContainerMountAndDriftBuilder.BuildDockerRunArgs(options);
        var spec = ContainerMountAndDriftBuilder.BuildDockerRunProcessSpec(options);
        var (_, cmdText) = ContainerMountAndDriftBuilder.BuildDockerRunCommand(options);

        Assert.DoesNotContain(args, a => a.Contains(SecretSentinelValue, StringComparison.Ordinal));
        Assert.DoesNotContain(spec.ArgumentList!, a => a.Contains(SecretSentinelValue, StringComparison.Ordinal));
        Assert.DoesNotContain(SecretSentinelValue, cmdText, StringComparison.Ordinal);

        Assert.Contains("ACME_LICENSE_KEY", args);
        Assert.DoesNotContain($"ACME_LICENSE_KEY={SecretSentinelValue}", args);
        Assert.Contains("BUILD_FLAVOR=ci", args);
        Assert.Contains("--label", args);
        Assert.Contains($"{ContainerExecutorOptions.CustomEnvHashLabelKey}=abc123def456", args);

        Assert.NotNull(spec.EnvironmentVariables);
        Assert.Equal(SecretSentinelValue, spec.EnvironmentVariables!["ACME_LICENSE_KEY"]);
        Assert.True(spec.EnvironmentVariables.TryGetValue(SecurityConstants.WslEnvEnvironmentVariable, out var wslEnv));
        Assert.Contains("ACME_LICENSE_KEY/u", wslEnv, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DetectContainerDrift_DetectsCustomEnvLabelChanges_AndStaleOrRwRefMounts_WithoutSecretLeak()
    {
        var refEntry = new VirtualMountEntry("refs/shared", "/workspace/refs/shared", _refDir, _refDir, isReadOnly: true);
        var mountTable = SandboxMountTable.ForWorkspace(_workspaceDir, additionalEntries: [refEntry]);
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            mountTable,
            workspaceId: 42,
            hostWorkspacePath: _workspaceDir);

        var options = new ContainerExecutorOptions
        {
            Scope = scope,
            MountTable = mountTable,
            ContainerNameOrId = "ncf-test-drift",
            ContainerImage = "alpine",
            HostWorkspacePath = _workspaceDir,
            MountPackageCaches = false,
            ProtectCloneWorkingTree = false,
            CustomEnvironmentVariables =
            [
                new ResolvedSandboxEnvVar("ACME_LICENSE_KEY", SecretSentinelValue, IsSecret: true, FromGlobal: false, Guid.NewGuid())
            ],
            CustomEnvironmentHash = "expected-hash-v2",
            ExtraEnvironmentVariables = new Dictionary<string, string>
            {
                ["ACME_LICENSE_KEY"] = SecretSentinelValue
            }
        };

        var expectedMounts = ContainerMountAndDriftBuilder.BuildVolumeMounts(options);
        var validMountsOut = string.Concat(expectedMounts.Select(m =>
            $"{(m.Kind == ContainerMountKind.NamedVolume ? "volume" : "bind")}={m.ContainerPath}={m.HostPath}={(!m.IsReadOnly).ToString().ToLowerInvariant()};"));

        // 1. Custom env hash mismatch -> drift without secret value
        var hashDriftRunner = CreateDriftRunner(validMountsOut, labelValue: "old-hash-v1");
        var hashDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(hashDriftRunner.Object, options);
        Assert.NotNull(hashDrift);
        Assert.Contains(ContainerExecutorOptions.CustomEnvHashLabelKey, hashDrift);
        Assert.DoesNotContain(SecretSentinelValue, hashDrift, StringComparison.Ordinal);

        // 2. Matching hash -> clean (even though secret is NOT in .Config.Env mock!)
        var cleanRunner = CreateDriftRunner(validMountsOut, labelValue: "expected-hash-v2");
        Assert.Null(await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(cleanRunner.Object, options));

        // 3. Stale /workspace/refs/old mount still attached -> drift
        var staleMountsOut = validMountsOut + "bind=/workspace/refs/old=/tmp/old=false;";
        var staleRunner = CreateDriftRunner(staleMountsOut, labelValue: "expected-hash-v2");
        var staleDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(staleRunner.Object, options);
        Assert.NotNull(staleDrift);
        Assert.Contains("/workspace/refs/old (expected absent)", staleDrift);

        // 4. Writable /workspace/refs/shared mount -> drift
        var rwMountsOut = validMountsOut.Replace(
            $"bind=/workspace/refs/shared={_refDir}=false;",
            $"bind=/workspace/refs/shared={_refDir}=true;",
            StringComparison.Ordinal);
        var rwRunner = CreateDriftRunner(rwMountsOut, labelValue: "expected-hash-v2");
        var rwDrift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(rwRunner.Object, options);
        Assert.NotNull(rwDrift);
        Assert.Contains("/workspace/refs/shared (expected ro)", rwDrift);
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_CreatesStubs_PrunesStaleStubs_FailsFastOnMissingTarget_AndStripsTriage()
    {
        var staleStub = Path.Combine(_workspaceDir, "refs", "obsolete");
        Directory.CreateDirectory(staleStub);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(r => r.GetWslDistributionName()).Returns(string.Empty);

        var builder = new TestExecutionEnvironmentProviderBuilder
        {
            PathResolver = pathResolverMock.Object,
            IsWindowsOverride = false
        };
        var factory = builder.BuildContainerFactory();

        var refEntry = new VirtualMountEntry("refs/shared", "/workspace/refs/shared", _refDir, _refDir, isReadOnly: true);
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            SandboxMountTable.ForWorkspace(_workspaceDir, additionalEntries: [refEntry]),
            workspaceId: 42,
            containerImage: "alpine",
            hostWorkspacePath: _workspaceDir,
            canonicalClonePath: Path.Combine(_workspaceDir, "clone"))
        {
            CustomEnvironmentVariables =
            [
                new ResolvedSandboxEnvVar("TOKEN", SecretSentinelValue, IsSecret: true, FromGlobal: false, Guid.NewGuid())
            ],
            CustomEnvironmentHash = "hash1"
        };

        var env = await factory.CreateContainerEnvironmentAsync(scope);
        var executor = Assert.IsType<NightCodeForgeContainerExecutor>(env);
        Assert.True(Directory.Exists(Path.Combine(_workspaceDir, "refs", "shared")));
        Assert.False(Directory.Exists(staleStub));
        Assert.Single(executor.Options.CustomEnvironmentVariables);

        // Missing backing target fails fast before container launch
        var missingDir = Path.Combine(_tempRoot, "does-not-exist");
        var missingRef = new VirtualMountEntry("refs/broken", "/workspace/refs/broken", missingDir, missingDir, isReadOnly: true);
        var missingScope = scope with
        {
            MountTable = SandboxMountTable.ForWorkspace(_workspaceDir, additionalEntries: [missingRef])
        };
        var ex = await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() =>
            factory.CreateContainerEnvironmentAsync(missingScope));
        Assert.Contains("broken", ex.Message);
        Assert.Contains(missingDir, ex.Message);

        // Triage hard isolation strips refs and custom env even if pre-attached
        var triageScope = scope with
        {
            SecurityTier = SandboxSecurityTier.RestrictedReadOnly,
            ContainerName = "ncf-ws-42-triage-ro",
            ScopeCacheKey = SandboxScopeDescriptor.BuildTriageCacheKey(42)
        };
        var triageEnv = await factory.CreateContainerEnvironmentAsync(triageScope);
        var triageExecutor = Assert.IsType<NightCodeForgeContainerExecutor>(triageEnv);
        Assert.Empty(triageExecutor.Options.CustomEnvironmentVariables);
        Assert.Empty(triageExecutor.Options.CustomEnvironmentHash);
        Assert.DoesNotContain(
            ContainerMountAndDriftBuilder.BuildVolumeMounts(triageExecutor.Options),
            m => m.ContainerPath.StartsWith("/workspace/refs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WslAndBareHost_MergeCustomEnvWithPerCallPrecedence_AndNeverMutateHostProcessEnv()
    {
        const string varName = "NCF_TEST_1255B_VAR";
        Assert.Null(Environment.GetEnvironmentVariable(varName));

        ProcessStartSpec? capturedWslSpec = null;
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((spec, _) => capturedWslSpec = spec)
            .ReturnsAsync(new ProcessExecutionResult(0, "ok", string.Empty));

        var wslSpec = WslExecutionEnvironment.BuildProcessStartSpec(
            "echo ok",
            "/home/dev/repo",
            "Ubuntu",
            30,
            new Dictionary<string, string> { [varName] = SecretSentinelValue },
            isWindows: true,
            existingWslEnvOverride: "EXISTING/p");

        Assert.DoesNotContain(wslSpec.ArgumentList!, a => a.Contains(SecretSentinelValue, StringComparison.Ordinal));
        Assert.Equal("EXISTING/p:NCF_TEST_1255B_VAR/u", wslSpec.EnvironmentVariables![SecurityConstants.WslEnvEnvironmentVariable]);

        var baseEnv = new Dictionary<string, string> { [varName] = "base-value", ["BASE_ONLY"] = "keep-me" };
        var pathResolver = new Mock<IWorkspacePathResolver>().Object;
        var bareEnv = new BareHostExecutionEnvironment(
            runnerMock.Object,
            ExecutionTier.BareHost,
            _workspaceDir,
            null,
            pathResolver,
            baseEnv,
            scope: null);

        await bareEnv.ExecuteAsync("echo ok", environmentVariables: new Dictionary<string, string> { [varName] = "override-value" });
        Assert.NotNull(capturedWslSpec);
        Assert.Equal("override-value", capturedWslSpec!.EnvironmentVariables![varName]);
        Assert.Equal("keep-me", capturedWslSpec.EnvironmentVariables["BASE_ONLY"]);
        Assert.Null(Environment.GetEnvironmentVariable(varName));
    }

    [Fact]
    public async Task ExecutionEnvironmentProvider_FailsFastOnMissingSecret_IsolatesBareHost_AndInvalidatesCache()
    {
        var ws1 = new Workspace { Id = 1, Name = "Alpha", ExecutionMode = ExecutionMode.BareHost, RepositoryPath = _workspaceDir };
        var ws2 = new Workspace { Id = 2, Name = "Beta", ExecutionMode = ExecutionMode.BareHost, RepositoryPath = _workspaceDir };

        var missingSecret = new MissingSandboxSecret("ACME_KEY", SandboxSecretScope.Workspace, Guid.NewGuid(), ws1.Uid, "License");
        var resolverMock = new Mock<ISandboxCustomizationResolver>();
        resolverMock.Setup(r => r.ResolveAsync(It.Is<SandboxScopeDescriptor>(s => s.WorkspaceId == 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedSandboxCustomization([], [], [missingSecret], string.Empty, false));
        resolverMock.Setup(r => r.ResolveAsync(It.Is<SandboxScopeDescriptor>(s => s.WorkspaceId == 2), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedSandboxCustomization(
                [new ResolvedSandboxEnvVar("PLAIN_VAR", "val2", IsSecret: false, FromGlobal: false, Guid.NewGuid())],
                [],
                [],
                "hash-ws2",
                false));

        var runnerMock = new Mock<IProcessRunner>();
        ProcessStartSpec? lastSpec = null;
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessStartSpec, CancellationToken>((s, _) => lastSpec = s)
            .ReturnsAsync(new ProcessExecutionResult(0, "ok", string.Empty));

        var builder = new TestExecutionEnvironmentProviderBuilder
        {
            ProcessRunner = runnerMock.Object,
            SandboxCustomizationResolver = resolverMock.Object
        };
        var singletonBareHost = new BareHostExecutionEnvironment(runnerMock.Object, builder.PathResolver);
        builder.BareHost = singletonBareHost;
        var provider = builder.Build();

        // Missing secret fails fast naming workspace & key
        var ex = await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() =>
            provider.GetEnvironmentAsync(ws1));
        Assert.Contains("Alpha", ex.Message);
        Assert.Contains("ACME_KEY", ex.Message);

        // BareHost env isolation: singleton not mutated
        var env2 = await provider.GetEnvironmentAsync(ws2);
        Assert.NotSame(singletonBareHost, env2);
        await env2.ExecuteAsync("echo hi");
        Assert.Equal("val2", lastSpec!.EnvironmentVariables!["PLAIN_VAR"]);

        await singletonBareHost.ExecuteAsync("echo hi");
        Assert.False(lastSpec.EnvironmentVariables!.ContainsKey("PLAIN_VAR"));

        // Cache invalidation evicts ws2 so resolver is called again on next GetEnvironmentAsync
        await provider.InvalidateWorkspaceEnvironmentsAsync(2);
        await provider.GetEnvironmentAsync(ws2);
        resolverMock.Verify(r => r.ResolveAsync(It.Is<SandboxScopeDescriptor>(s => s.WorkspaceId == 2), It.IsAny<CancellationToken>()), Times.Exactly(2));

        await provider.InvalidateAllEnvironmentsAsync();
        await provider.GetEnvironmentAsync(ws2);
        resolverMock.Verify(r => r.ResolveAsync(It.Is<SandboxScopeDescriptor>(s => s.WorkspaceId == 2), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task ExecutionEnvironmentProvider_BareHostWithRefsOnlyAndZeroEnvVars_ReturnsScopedEnvironmentWithRefs()
    {
        var ws = new Workspace { Id = 3, Name = "RefsOnly", ExecutionMode = ExecutionMode.BareHost, RepositoryPath = _workspaceDir };
        var refMount = new ResolvedSandboxReferenceMount(
            Guid.NewGuid(),
            "shared",
            "/workspace/refs/shared",
            SandboxReferenceSourceKind.HostDirectory,
            _refDir,
            _refDir,
            FromGlobal: false,
            TargetWorkspaceUid: null,
            UsedMachineBindingOverride: false,
            Description: "Shared lib");

        var resolverMock = new Mock<ISandboxCustomizationResolver>();
        resolverMock.Setup(r => r.ResolveAsync(It.Is<SandboxScopeDescriptor>(s => s.WorkspaceId == 3), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedSandboxCustomization([], [refMount], [], string.Empty, false));

        var runnerMock = new Mock<IProcessRunner>();
        var builder = new TestExecutionEnvironmentProviderBuilder
        {
            ProcessRunner = runnerMock.Object,
            SandboxCustomizationResolver = resolverMock.Object
        };
        var singletonBareHost = new BareHostExecutionEnvironment(runnerMock.Object, builder.PathResolver);
        builder.BareHost = singletonBareHost;
        var provider = builder.Build();

        var env = await provider.GetEnvironmentAsync(ws);
        var scopedBare = Assert.IsType<BareHostExecutionEnvironment>(env);
        Assert.NotSame(singletonBareHost, scopedBare);
        Assert.NotNull(scopedBare.Scope);
        Assert.Contains(scopedBare.Scope!.MountTable.Entries, e => e.VirtualMountPath == "/workspace/refs/shared");
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_SymlinkedRefsRoot_FailsFast()
    {
        var symlinkRoot = Path.Combine(_tempRoot, "wks-symlink");
        var targetRefs = Path.Combine(_tempRoot, "target-refs");
        Directory.CreateDirectory(symlinkRoot);
        Directory.CreateDirectory(targetRefs);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(symlinkRoot, "refs"), targetRefs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>(), It.IsAny<string?>())).Returns<string, string?>((p, _) => p);
        pathResolverMock.Setup(r => r.GetWslDistributionName()).Returns(string.Empty);

        var factory = new TestExecutionEnvironmentProviderBuilder
        {
            PathResolver = pathResolverMock.Object,
            IsWindowsOverride = false
        }.BuildContainerFactory();

        var refEntry = new VirtualMountEntry("refs/shared", "/workspace/refs/shared", _refDir, _refDir, isReadOnly: true);
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            SandboxMountTable.ForWorkspace(symlinkRoot, additionalEntries: [refEntry]),
            workspaceId: 99,
            containerImage: "alpine",
            hostWorkspacePath: symlinkRoot);

        await Assert.ThrowsAsync<SandboxCustomizationValidationException>(() =>
            factory.CreateContainerEnvironmentAsync(scope));
    }

    private static Mock<IProcessRunner> CreateDriftRunner(string mountsOut, string labelValue)
    {
        var runner = new Mock<IProcessRunner>();
        void Setup(string token, string output)
        {
            runner.Setup(r => r.RunAsync(
                    It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains(token)),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProcessExecutionResult(0, output, string.Empty));
        }

        Setup("{{range .Mounts}}{{.Type}}={{.Destination}}={{if eq .Type \"volume\"}}{{.Name}}{{else}}{{.Source}}{{end}}={{.RW}};{{end}}", mountsOut);
        Setup("{{.Config.Image}}", "alpine\n");
        Setup("{{.Image}}", "sha256:img\n");
        Setup("{{.Id}}", "sha256:img\n");
        Setup("{{.HostConfig.ReadonlyRootfs}}", "false\n");
        Setup("{{.HostConfig.NetworkMode}}", "bridge\n");
        Setup("{{range .HostConfig.ExtraHosts}}{{.}};{{end}}", $"{ContainerExecutorOptions.HostDockerInternalGatewayMapping};");
        Setup("{{range .Config.Env}}{{.}}\n{{end}}", $"DOTNET_CLI_HOME={ContainerExecutorOptions.ContainerDotNetCliHomePath}\n");
        Setup(CustomEnvLabelInspectToken, labelValue + "\n");
        Setup("{{if .Config.Labels}}{{index .Config.Labels \"" + ContainerExecutorOptions.MdfetchSafetyHashLabelKey + "\"}}{{end}}", string.Empty);
        return runner;
    }
}
