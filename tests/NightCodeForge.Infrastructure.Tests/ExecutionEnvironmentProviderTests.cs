using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Tests.Fixtures;

namespace NightCodeForge.Infrastructure.Tests;

public class ExecutionEnvironmentProviderTests
{
    [Fact]
    public async Task GetEnvironmentAsync_BareHost_ReturnsBareHostExecutionEnvironment()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeCoreAndInfrastructure();
        services.AddScoped<ISandboxCustomizationResolver>(_ => NightCodeForge.Core.Execution.NoOpSandboxCustomizationResolver.Instance);
        using var provider = services.BuildServiceProvider();

        var envProvider = provider.GetRequiredService<IExecutionEnvironmentProvider>();
        var workspace = new Workspace
        {
            ExecutionMode = ExecutionMode.BareHost
        };

        var env = await envProvider.GetEnvironmentAsync(workspace);
        Assert.NotNull(env);
        Assert.IsType<BareHostExecutionEnvironment>(env);
    }

    [Fact]
    public async Task GetEnvironmentAsync_WslDirect_ReturnsWslExecutionEnvironment()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeCoreAndInfrastructure();
        services.AddScoped<ISandboxCustomizationResolver>(_ => NightCodeForge.Core.Execution.NoOpSandboxCustomizationResolver.Instance);
        using var provider = services.BuildServiceProvider();

        var envProvider = provider.GetRequiredService<IExecutionEnvironmentProvider>();
        var workspace = new Workspace
        {
            ExecutionMode = ExecutionMode.WslDirect,
            Ext4MirrorPath = "/mnt/wsl/repo"
        };

        var env = await envProvider.GetEnvironmentAsync(workspace);
        Assert.NotNull(env);
        Assert.IsType<WslExecutionEnvironment>(env);
    }

    [Fact]
    public async Task GetEnvironmentAsync_ContainerSandbox_ReturnsContainerExecutor()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddNightCodeForgeCoreAndInfrastructure();
        services.AddScoped<ISandboxCustomizationResolver>(_ => NightCodeForge.Core.Execution.NoOpSandboxCustomizationResolver.Instance);
        using var provider = services.BuildServiceProvider();

        var envProvider = provider.GetRequiredService<IExecutionEnvironmentProvider>();
        var workspace = new Workspace
        {
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerImage = "mcr.microsoft.com/dotnet/sdk:10.0"
        };

        var env = await envProvider.GetEnvironmentAsync(workspace);
        Assert.NotNull(env);
        Assert.IsType<NightCodeForgeContainerExecutor>(env);
    }

    [Fact]
    public async Task GetEnvironmentAsync_ContainerSandbox_CachesDistinctInstancesBySecurityTier()
    {
        var envProvider = new TestExecutionEnvironmentProviderBuilder().Build();
        var workspace = new Workspace
        {
            Id = 42,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerImage = "alpine:latest"
        };

        var standardEnv = await envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard);
        var readOnlyEnv = await envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.RestrictedReadOnly);
        var standardEnv2 = await envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard);

        Assert.NotSame(standardEnv, readOnlyEnv);
        Assert.Same(standardEnv, standardEnv2);
    }

    [Fact]
    public async Task GetEnvironmentAsync_ContainerSandbox_UsesResolvedStackImageWhenManaged()
    {
        var runtimeMock = new Mock<IContainerRuntimeDetector>();
        runtimeMock.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(ContainerRuntimeFlavor.DockerRootfulLinux, "docker", "arm64", false, false));
        var stackMock = new Mock<IContainerStackImageBuilder>();
        stackMock.Setup(b => b.IsManagedStackImage(It.IsAny<string?>())).Returns(true);
        stackMock.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(new ContainerStackImageSpec("ncf-agent-dotnet:v7", ["dotnet"], new Dictionary<string, string>(), [], false, false, null, "arm64", null, false, ["/usr/share/dotnet"], new Dictionary<string, string>()));
        stackMock.Setup(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var envProvider = new TestExecutionEnvironmentProviderBuilder
        {
            RuntimeDetector = runtimeMock.Object,
            StackImageBuilder = stackMock.Object
        }.Build();

        var workspace = new Workspace
        {
            Id = 99,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerImage = "ncf-agent-base:v6"
        };

        var env = await envProvider.GetEnvironmentAsync(workspace);
        var containerExecutor = Assert.IsType<NightCodeForgeContainerExecutor>(env);

        Assert.Equal("ncf-agent-dotnet:v7", containerExecutor.Options.ContainerImage);
        Assert.Equal("arm64", containerExecutor.Options.ContainerArchitecture);
    }

    [Fact]
    public async Task GetEnvironmentAsync_ContainerSandbox_WithTaskId_ConfiguresIsolatedWorktreeAndSeparateContainers()
    {
        var envProvider = new TestExecutionEnvironmentProviderBuilder().Build();
        var workspace = new Workspace
        {
            Id = 55,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/home/developer/.nightcodeforge/wks/55/clone",
            ContainerName = "ncf-sandbox-55"
        };

        var envTask1 = await envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 1);
        var envTask2 = await envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 2);
        var envNoTask = await envProvider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard);

        Assert.NotSame(envTask1, envTask2);
        Assert.NotSame(envTask1, envNoTask);

        var exec1 = Assert.IsType<NightCodeForgeContainerExecutor>(envTask1);
        var exec2 = Assert.IsType<NightCodeForgeContainerExecutor>(envTask2);
        var execNo = Assert.IsType<NightCodeForgeContainerExecutor>(envNoTask);

        // ForgeTask 1 options
        Assert.Equal("ncf-sandbox-55-task-1", exec1.Options.ContainerNameOrId);
        Assert.EndsWith("55", exec1.Options.HostWorkspacePath?.Replace('\\', '/'));
        Assert.Equal("/workspace/task-1", exec1.Options.DefaultWorkingDirectory);
        Assert.EndsWith("clone", exec1.Options.CanonicalClonePath?.Replace('\\', '/'));

        // ForgeTask 2 options
        Assert.Equal("ncf-sandbox-55-task-2", exec2.Options.ContainerNameOrId);
        Assert.EndsWith("55", exec2.Options.HostWorkspacePath?.Replace('\\', '/'));
        Assert.Equal("/workspace/task-2", exec2.Options.DefaultWorkingDirectory);
        Assert.EndsWith("clone", exec2.Options.CanonicalClonePath?.Replace('\\', '/'));

        // No task (e.g. Triage on main)
        Assert.Equal("ncf-sandbox-55", execNo.Options.ContainerNameOrId);
        Assert.EndsWith("55", execNo.Options.HostWorkspacePath?.Replace('\\', '/'));
        Assert.Equal("/workspace/clone", execNo.Options.DefaultWorkingDirectory);
        Assert.EndsWith("clone", execNo.Options.CanonicalClonePath?.Replace('\\', '/'));
    }

    [Fact]
    public async Task CleanupScopeEnvironmentAsync_EvictsAndDisposesCachedExecutor_AndRemovesContainer()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);

        var env1 = new Mock<IExecutionEnvironment>();
        var disp1 = env1.As<IDisposable>();
        var env2 = new Mock<IExecutionEnvironment>();
        var disp2 = env2.As<IDisposable>();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.SetupSequence(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(env1.Object)
            .ReturnsAsync(env2.Object);

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var scope = new SandboxScopeDescriptor(
            scopeKind: SandboxScopeKind.WorkspaceClone,
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: SandboxSecurityTier.Standard,
            mountTable: SandboxMountTable.ForWorkspace("/tmp/bench-cleanup", isReadOnly: false),
            containerName: "ncf-bench-cleanup",
            scopeCacheKey: "bench-run:ncf-bench-cleanup");

        var first = await provider.GetEnvironmentAsync(scope);
        Assert.Same(env1.Object, first);

        await provider.CleanupScopeEnvironmentAsync(scope);

        disp1.Verify(d => d.Dispose(), Times.Once);
        containerFactory.Verify(f => f.RemoveContainerAsync(scope, It.IsAny<CancellationToken>()), Times.Once);

        var second = await provider.GetEnvironmentAsync(scope);
        Assert.Same(env2.Object, second);
        Assert.NotSame(first, second);
        disp2.Verify(d => d.Dispose(), Times.Never);
    }

    [Fact]
    public async Task CleanupScopeEnvironmentAsync_HoldsKeyLockAcrossRemoveContainer_PreventingConcurrentCreationRace()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);

        var env1 = new Mock<IExecutionEnvironment>();
        var env2 = new Mock<IExecutionEnvironment>();

        var removeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRemoveFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var eventsLock = new object();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.SetupSequence(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(env1.Object)
            .Returns(() =>
            {
                lock (eventsLock)
                {
                    events.Add("create-2");
                }
                return Task.FromResult(env2.Object);
            });

        containerFactory.Setup(f => f.RemoveContainerAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                lock (eventsLock)
                {
                    events.Add("remove-start");
                }
                removeStarted.TrySetResult();
                await allowRemoveFinish.Task.ConfigureAwait(false);
                lock (eventsLock)
                {
                    events.Add("remove-end");
                }
            });

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var scope = new SandboxScopeDescriptor(
            scopeKind: SandboxScopeKind.WorkspaceClone,
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: SandboxSecurityTier.Standard,
            mountTable: SandboxMountTable.ForWorkspace("/tmp/bench-race", isReadOnly: false),
            containerName: "ncf-bench-race",
            scopeCacheKey: "bench-run:ncf-bench-race");

        var first = await provider.GetEnvironmentAsync(scope);
        Assert.Same(env1.Object, first);

        var cleanupTask = provider.CleanupScopeEnvironmentAsync(scope);
        await removeStarted.Task;

        var concurrentGetTask = provider.GetEnvironmentAsync(scope);
        await Task.Delay(50);
        Assert.False(concurrentGetTask.IsCompleted);

        allowRemoveFinish.TrySetResult();
        await cleanupTask;
        var second = await concurrentGetTask;

        Assert.Same(env2.Object, second);
        Assert.Equal(["remove-start", "remove-end", "create-2"], events);
    }

    [Fact]
    public async Task CleanupTaskContainerAsync_HoldsTaskLocksAcrossRemoval_SerializingConcurrentGetEnvironment()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);

        var env1 = new Mock<IExecutionEnvironment>();
        var disp1 = env1.As<IDisposable>();
        var env2 = new Mock<IExecutionEnvironment>();

        var removeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRemoveFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var eventsLock = new object();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.Setup(f => f.BuildWorkspaceScope(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>()))
            .Returns<Workspace, SandboxSecurityTier, int?>((ws, tier, tid) => SandboxScopeDescriptor.ForWorkspace(ws, tier, tid, mountTable: null));
        containerFactory.SetupSequence(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 7),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(env1.Object)
            .Returns(() =>
            {
                lock (eventsLock)
                {
                    events.Add("create-task-2");
                }
                return Task.FromResult(env2.Object);
            });

        containerFactory.Setup(f => f.RemoveTaskContainerAsync(It.IsAny<Workspace>(), 7, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                lock (eventsLock)
                {
                    events.Add("remove-task-start");
                }
                removeStarted.TrySetResult();
                await allowRemoveFinish.Task.ConfigureAwait(false);
                lock (eventsLock)
                {
                    events.Add("remove-task-end");
                }
            });

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var workspace = new Workspace
        {
            Id = 11,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/tmp/ws-11/clone"
        };

        var first = await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 7);
        Assert.Same(env1.Object, first);

        var cleanupTask = provider.CleanupTaskContainerAsync(workspace, taskId: 7);
        await removeStarted.Task;

        var concurrentGetTask = provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 7);
        await Task.Delay(50);
        Assert.False(concurrentGetTask.IsCompleted);

        allowRemoveFinish.TrySetResult();
        await cleanupTask;
        var second = await concurrentGetTask;

        disp1.Verify(d => d.Dispose(), Times.Once);
        Assert.Same(env2.Object, second);
        Assert.Equal(["remove-task-start", "remove-task-end", "create-task-2"], events);
    }

    [Fact]
    public async Task EvictIdleWorkspaceContainersAsync_HoldsWorkspaceLocksAcrossRemoval_SerializingConcurrentGetEnvironment()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);
        var identityResolver = new Mock<IHostUserIdentityResolver>();
        var telemetry = new Mock<IOperationsTelemetryService>();

        using var initialExecutor = new NightCodeForgeContainerExecutor(
            new ContainerExecutorOptions { ContainerNameOrId = "ncf-ws-22", HostWorkspacePath = "/tmp/ws-22" },
            processRunner.Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance,
            identityResolver.Object,
            telemetry.Object);
        var replacementEnv = new Mock<IExecutionEnvironment>();

        var removeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRemoveFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var eventsLock = new object();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.Setup(f => f.BuildWorkspaceScope(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>()))
            .Returns<Workspace, SandboxSecurityTier, int?>((ws, tier, tid) => SandboxScopeDescriptor.ForWorkspace(ws, tier, tid, mountTable: null));
        containerFactory.SetupSequence(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(initialExecutor)
            .Returns(() =>
            {
                lock (eventsLock)
                {
                    events.Add("create-base-2");
                }
                return Task.FromResult(replacementEnv.Object);
            });

        containerFactory.Setup(f => f.RemoveBaseContainerAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                lock (eventsLock)
                {
                    events.Add("remove-base-start");
                }
                removeStarted.TrySetResult();
                await allowRemoveFinish.Task.ConfigureAwait(false);
                lock (eventsLock)
                {
                    events.Add("remove-base-end");
                }
            });

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var workspace = new Workspace
        {
            Id = 22,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/tmp/ws-22/clone"
        };

        var first = await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard);
        Assert.Same(initialExecutor, first);

        var evictTask = provider.EvictIdleWorkspaceContainersAsync(workspace, TimeSpan.Zero);
        await removeStarted.Task;

        var concurrentGetTask = provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard);
        await Task.Delay(50);
        Assert.False(concurrentGetTask.IsCompleted);

        allowRemoveFinish.TrySetResult();
        var evictedCount = await evictTask;
        var second = await concurrentGetTask;

        Assert.Equal(1, evictedCount);
        Assert.Same(replacementEnv.Object, second);
        Assert.Equal(["remove-base-start", "remove-base-end", "create-base-2"], events);
    }

    [Fact]
    public async Task CleanupWorkspaceContainersAsync_DoesNotEvictConcurrentTaskEntryWithoutItsLock()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);

        var baseEnv = new Mock<IExecutionEnvironment>();
        var baseDisp = baseEnv.As<IDisposable>();
        var concurrentTaskEnv = new Mock<IExecutionEnvironment>();
        var concurrentTaskDisp = concurrentTaskEnv.As<IDisposable>();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.Setup(f => f.BuildWorkspaceScope(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>()))
            .Returns<Workspace, SandboxSecurityTier, int?>((ws, tier, tid) => SandboxScopeDescriptor.ForWorkspace(ws, tier, tid, mountTable: null));
        containerFactory.Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(baseEnv.Object);
        containerFactory.Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 99),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(concurrentTaskEnv.Object);

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var workspace = new Workspace
        {
            Id = 33,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/tmp/ws-33/clone"
        };

        // Hold base cache entry, then simulate ListTaskContainerIdsAsync inserting a new task entry concurrently
        // right before CleanupWorkspaceContainersAsync acquires base locks.
        Assert.Same(baseEnv.Object, await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard));

        var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        containerFactory.Setup(f => f.ListTaskContainerIdsAsync(workspace, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                listStarted.TrySetResult();
                await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 99);
                return Array.Empty<int>();
            });

        await provider.CleanupWorkspaceContainersAsync(workspace);

        baseDisp.Verify(d => d.Dispose(), Times.Once);
        concurrentTaskDisp.Verify(d => d.Dispose(), Times.Never);

        // Concurrent task entry must still be cached (factory invoked only once for taskId: 99)
        var cachedTaskEnv = await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 99);
        Assert.Same(concurrentTaskEnv.Object, cachedTaskEnv);
        containerFactory.Verify(
            f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 99),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CleanupWorkspaceContainersAsync_AcquiresTriageCacheKeyLock_BeforeRemovingBaseContainers()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);

        var events = new List<string>();
        var triageCreationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowTriageCreationFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var triageEnv = new Mock<IExecutionEnvironment>();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.Setup(f => f.ListTaskContainerIdsAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<int>());
        containerFactory.Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.ScopeCacheKey == SandboxScopeDescriptor.BuildTriageCacheKey(44, SandboxSecurityTier.RestrictedReadOnly)),
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                events.Add("create-triage-start");
                triageCreationStarted.TrySetResult();
                await allowTriageCreationFinish.Task;
                events.Add("create-triage-end");
                return triageEnv.Object;
            });
        containerFactory.Setup(f => f.RemoveBaseContainerAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("remove-base"))
            .Returns(Task.CompletedTask);

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var workspace = new Workspace
        {
            Id = 44,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/tmp/ws-44/clone"
        };

        var triageScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.RestrictedReadOnly,
            SandboxMountTable.ForWorkspace("/tmp/ws-44/clone", isReadOnly: true),
            workspaceId: 44,
            workspace: workspace,
            scopeCacheKey: SandboxScopeDescriptor.BuildTriageCacheKey(44, SandboxSecurityTier.RestrictedReadOnly));

        var triageTask = provider.GetEnvironmentAsync(triageScope);
        await triageCreationStarted.Task;

        var cleanupTask = provider.CleanupWorkspaceContainersAsync(workspace);
        await Task.Delay(50);
        Assert.DoesNotContain("remove-base", events);

        allowTriageCreationFinish.TrySetResult();
        await Task.WhenAll(triageTask, cleanupTask);

        Assert.Equal(["create-triage-start", "create-triage-end", "remove-base"], events);
    }

    [Fact]
    public async Task CleanupTaskContainerAsync_EvictsOnlyTargetTaskWithoutTouchingSiblingOrBaseEntries()
    {
        var pathResolver = new WorkspacePathResolver(
            new Mock<IWslMetadataService>().Object,
            Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
        var processRunner = new Mock<IProcessRunner>();
        var bareHost = new BareHostExecutionEnvironment(processRunner.Object, pathResolver);

        var baseEnv = new Mock<IExecutionEnvironment>();
        var baseDisp = baseEnv.As<IDisposable>();
        var task1Env = new Mock<IExecutionEnvironment>();
        var task1Disp = task1Env.As<IDisposable>();
        var task2Env = new Mock<IExecutionEnvironment>();
        var task2Disp = task2Env.As<IDisposable>();

        var containerFactory = new Mock<IContainerEnvironmentFactory>();
        containerFactory.Setup(f => f.BuildWorkspaceScope(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>()))
            .Returns<Workspace, SandboxSecurityTier, int?>((ws, tier, tid) => SandboxScopeDescriptor.ForWorkspace(ws, tier, tid, mountTable: null));
        containerFactory.Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(baseEnv.Object);
        containerFactory.Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 1),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(task1Env.Object);
        containerFactory.Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 2),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(task2Env.Object);

        var provider = new ExecutionEnvironmentProvider(
            bareHost,
            processRunner.Object,
            new Mock<IGitWorkspaceManager>().Object,
            containerFactory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            NightCodeForge.Infrastructure.Tests.Fixtures.TestExecutionEnvironmentProviderBuilder.CreateNoOpScopeFactory(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var workspace = new Workspace
        {
            Id = 55,
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/tmp/ws-55/clone"
        };

        Assert.Same(baseEnv.Object, await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard));
        Assert.Same(task1Env.Object, await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 1));
        Assert.Same(task2Env.Object, await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 2));

        await provider.CleanupTaskContainerAsync(workspace, taskId: 1);

        task1Disp.Verify(d => d.Dispose(), Times.Once);
        task2Disp.Verify(d => d.Dispose(), Times.Never);
        baseDisp.Verify(d => d.Dispose(), Times.Never);
        Assert.Same(baseEnv.Object, await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard));
        Assert.Same(task2Env.Object, await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, taskId: 2));
    }
}

