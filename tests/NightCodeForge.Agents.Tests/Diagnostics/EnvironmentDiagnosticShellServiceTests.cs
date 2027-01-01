using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Diagnostics;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Filtering;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Hubs;
using NightCodeForge.Infrastructure.Telemetry;
using Xunit;

namespace NightCodeForge.Agents.Tests.Diagnostics;

public class EnvironmentDiagnosticShellServiceTests
{
    private static OperationsTelemetryService CreateTelemetryService()
    {
        var mockHubContext = new Mock<IHubContext<OrchestratorHub, IOrchestratorHubClient>>();
        var mockClients = new Mock<IHubClients<IOrchestratorHubClient>>();
        var mockClient = new Mock<IOrchestratorHubClient>();
        mockClients.Setup(c => c.All).Returns(mockClient.Object);
        mockHubContext.Setup(h => h.Clients).Returns(mockClients.Object);
        return new OperationsTelemetryService(mockHubContext.Object, NullLogger<OperationsTelemetryService>.Instance);
    }

    private static IContainerEnvironmentFactory CreateContainerFactory(
        IProcessRunner processRunner,
        IOperationsTelemetryService telemetryService,
        IWorkspacePathResolver? pathResolver = null,
        ExecutionEnvironmentProviderOptions? providerOptions = null)
    {
        var resolverMock = new Mock<IWorkspacePathResolver>();
        resolverMock.Setup(r => r.GetAgentWorkspaceRootPath(It.IsAny<int>())).Returns<int>(id => $"/tmp/ncf-diag-test/wks/{id}");
        resolverMock.Setup(r => r.GetAgentWorkingClonePath(It.IsAny<int>())).Returns<int>(id => $"/tmp/ncf-diag-test/wks/{id}/clone");
        resolverMock.Setup(r => r.GetWorkspaceMemoryPath(It.IsAny<int>())).Returns<int>(id => $"/tmp/ncf-diag-test/wks/{id}/memory");
        resolverMock.Setup(r => r.GetAttachmentsPath(It.IsAny<int>())).Returns<int>(id => $"/tmp/ncf-diag-test/wks/{id}/attachments");
        resolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        resolverMock.Setup(r => r.GetWslUserName()).Returns("testuser");

        var runtimeMock = new Mock<IContainerRuntimeDetector>();
        runtimeMock.Setup(r => r.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(ContainerRuntimeFlavor.DockerRootfulLinux, "docker", "amd64", false, false));
        var stackBuilderMock = new Mock<IContainerStackImageBuilder>();
        stackBuilderMock.Setup(s => s.IsManagedStackImage(It.IsAny<string?>())).Returns(true);
        stackBuilderMock.Setup(s => s.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(new ContainerStackImageSpec(ContainerStackImageBuilder.BaseImageTag, [], new Dictionary<string, string>(), [], false, false, null, "amd64", null, true, [], new Dictionary<string, string>()));
        var acpProvMock = new Mock<IContainerAcpProvisioner>();
        acpProvMock.Setup(p => p.GetAcpToolsVolumeName(It.IsAny<string>())).Returns<string>(a => $"ncf-acp-tools-{a}");

        var identityMock = new Mock<IHostUserIdentityResolver>();
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string>())).Returns("1000:1000");
        identityMock.Setup(i => i.ResolveUserIdentity(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns("1000:1000");

        var networkSafetyMock = new Mock<IContainerNetworkSafetyConfigurator>();
        networkSafetyMock.SetupGet(n => n.SecurityOptions).Returns(new SecurityOptions());
        networkSafetyMock.SetupGet(n => n.EgressOptions).Returns(new ContainerEgressOptions());
        networkSafetyMock.SetupGet(n => n.EnvoyEgressProxyManager).Returns(Mock.Of<IEnvoyEgressProxyManager>());
        networkSafetyMock.Setup(n => n.EnsureMdfetchSafetyConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(("/tmp/mdfetch-safety.json", "test-sha256"));

        return new ContainerEnvironmentFactory(
            processRunner,
            Options.Create(providerOptions ?? new ExecutionEnvironmentProviderOptions()),
            networkSafetyMock.Object,
            pathResolver ?? resolverMock.Object,
            runtimeMock.Object,
            stackBuilderMock.Object,
            new ContainerToolchainProvisioner(acpProvMock.Object, Mock.Of<IContainerAndroidSdkProvisioner>()),
            identityMock.Object,
            telemetryService,
            NullLogger<NightCodeForgeContainerExecutor>.Instance);
    }

    private static EnvironmentDiagnosticShellService CreateService(
        IWorkspaceRepository workspaceRepository,
        IExecutionEnvironmentProvider environmentProvider,
        IContainerEnvironmentFactory containerFactory,
        IOperationsTelemetryService telemetryService,
        IWorkspacePathResolver? pathResolver = null,
        ExecutionEnvironmentProviderOptions? providerOptions = null)
    {
        var resolver = pathResolver ?? Mock.Of<IWorkspacePathResolver>(r =>
            r.ToHostPath(It.IsAny<string>()) == "~/.nightcodeforge/wks");

        var maintenanceMock = new Mock<IContainerStackImageMaintenanceService>();
        maintenanceMock
            .Setup(m => m.PruneStackImagesAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StackImagePruneResult(true, 0, 0, 0, 0, 0, 0, [], [], []));

        return new EnvironmentDiagnosticShellService(
            workspaceRepository,
            environmentProvider,
            containerFactory,
            resolver,
            CliOutputFilterRegistry.Default,
            telemetryService,
            Options.Create(providerOptions ?? new ExecutionEnvironmentProviderOptions()),
            SecretRedactor.CreatePatternOnly(),
            maintenanceMock.Object,
            NullLogger<EnvironmentDiagnosticShellService>.Instance);
    }

    [Fact]
    public async Task InspectEnvironmentAsync_CoversWorkspaceClone_TaskWorktree_AndSystemNightwatchScopes()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "SampleRepo",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/sample",
            Ext4MirrorPath = "/home/testuser/.nightcodeforge/wks/1/clone",
            ContainerName = "ncf-sample",
            ContainerImage = "ncf-agent-base:v5"
        });

        var telemetry = CreateTelemetryService();
        var runnerMock = new Mock<IProcessRunner>();
        runnerMock
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("inspect") && s.ArgumentList.Contains("{{.State.Running}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "true\n", string.Empty));
        runnerMock
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => s.ArgumentList != null && s.ArgumentList.Contains("inspect") && !s.ArgumentList.Contains("{{.State.Running}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "Error: No such container"));

        var factory = CreateContainerFactory(runnerMock.Object, telemetry);

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Returns<SandboxScopeDescriptor, CancellationToken>((scope, ct) => factory.CreateContainerEnvironmentAsync(scope, ct));

        var service = CreateService(repo, envProviderMock.Object, factory, telemetry);

        // 1. WorkspaceClone
        var cloneSnapshot = await service.InspectEnvironmentAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: workspace.Id,
            TaskId: null,
            SecurityTier: SandboxSecurityTier.Standard));

        Assert.Equal(SandboxScopeKind.WorkspaceClone, cloneSnapshot.ScopeKind);
        Assert.Equal(workspace.Id, cloneSnapshot.WorkspaceId);
        Assert.Equal("SampleRepo", cloneSnapshot.WorkspaceName);
        Assert.Equal("ncf-sample", cloneSnapshot.ContainerName);
        Assert.Equal("/workspace/clone", cloneSnapshot.DefaultWorkingDirectory);
        Assert.True(cloneSnapshot.IsContainerRunning);
        Assert.Null(cloneSnapshot.DriftDescription);
        Assert.Contains(ContainerExecutorOptions.HostDotnetToolsContainerPath, cloneSnapshot.SynthesizedPath);
        Assert.NotEmpty(cloneSnapshot.ConfiguredMounts);

        // 2. TaskWorktree (RestrictedReadOnly -> -ro suffix)
        var taskSnapshot = await service.InspectEnvironmentAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: workspace.Id,
            TaskId: 17,
            SecurityTier: SandboxSecurityTier.RestrictedReadOnly,
            ScopeKindOverride: SandboxScopeKind.TaskWorktree));

        Assert.Equal(SandboxScopeKind.TaskWorktree, taskSnapshot.ScopeKind);
        Assert.Equal(17, taskSnapshot.TaskId);
        Assert.Equal("ncf-sample-task-17-ro", taskSnapshot.ContainerName);
        Assert.Equal("/workspace/task-17", taskSnapshot.DefaultWorkingDirectory);
        Assert.Equal(ContainerExecutorOptions.RestrictedReadOnlyUserUidGid, taskSnapshot.UserUidGid);

        // 3. SystemNightwatch (WorkspaceId = null, WorkspaceName = "System Nightwatch", ncf-nightwatch-ro)
        var nightwatchSnapshot = await service.InspectEnvironmentAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: null,
            ScopeKindOverride: SandboxScopeKind.SystemNightwatch));

        Assert.Equal(SandboxScopeKind.SystemNightwatch, nightwatchSnapshot.ScopeKind);
        Assert.Null(nightwatchSnapshot.WorkspaceId);
        Assert.Equal(EnvironmentDiagnosticShellService.SystemNightwatchWorkspaceName, nightwatchSnapshot.WorkspaceName);
        Assert.Equal("ncf-nightwatch-ro", nightwatchSnapshot.ContainerName);
        Assert.Equal(SandboxSecurityTier.RestrictedReadOnly, nightwatchSnapshot.SecurityTier);
        Assert.Equal(SandboxMountTable.NightwatchVirtualRoot, nightwatchSnapshot.DefaultWorkingDirectory);
        Assert.Contains(nightwatchSnapshot.ConfiguredMounts, m => m.ContainerPath == "/nightcodeforge/ncf-logs" && m.IsReadOnly);
    }

    [Fact]
    public async Task InspectEnvironmentAsync_ValidatesWorkspaceLookupAndRequiredIds()
    {
        var repo = new InMemoryWorkspaceRepository();
        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);
        var service = CreateService(repo, new Mock<IExecutionEnvironmentProvider>().Object, factory, telemetry);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.InspectEnvironmentAsync(new EnvironmentDiagnosticTarget(WorkspaceId: null)));

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            service.InspectEnvironmentAsync(new EnvironmentDiagnosticTarget(WorkspaceId: 999)));
    }

    [Fact]
    public async Task ExecuteCommandAsync_SupportsAgentBashToolAndRawExecutionEnvironmentPipelines()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "DualPipeline",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/dual"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>(
                (cmd, wd, timeout, _, _) => Task.FromResult(new CommandResult(
                    0,
                    $"ran:{cmd}|wd:{wd}|to:{timeout}",
                    string.Empty,
                    TimeSpan.FromMilliseconds(25))));

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        // AgentBashTool in RestrictedReadOnly rejects mutating command via ReadOnlyCommandValidator without invoking underlying env
        var blocked = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                SecurityTier: SandboxSecurityTier.RestrictedReadOnly,
                Pipeline: DiagnosticExecutionPipeline.AgentBashTool),
            "rm -rf /workspace/tmp");

        Assert.NotEqual(0, blocked.ExitCode);
        Assert.StartsWith("[READ-ONLY VIOLATION]:", blocked.Output);
        envMock.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()), Times.Never);

        // AgentBashTool allowed command routes through SandboxBashToolModule (default suite timeout + explicit timeout override + formatted output)
        var bashResult = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                SecurityTier: SandboxSecurityTier.Standard,
                Pipeline: DiagnosticExecutionPipeline.AgentBashTool,
                WorkingDirectoryOverride: "/workspace/src"),
            "echo hello");

        Assert.Equal(0, bashResult.ExitCode);
        Assert.Equal("/workspace/src", bashResult.EffectiveWorkingDirectory);
        Assert.Contains($"ran:echo hello|wd:/workspace/src|to:{WorkflowDefaults.MinimumBashToolTimeoutSeconds}", bashResult.Output);

        var bashOverrideResult = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                SecurityTier: SandboxSecurityTier.Standard,
                Pipeline: DiagnosticExecutionPipeline.AgentBashTool,
                WorkingDirectoryOverride: "/workspace/src",
                TimeoutSecondsOverride: 30),
            "echo fast");

        Assert.Equal(0, bashOverrideResult.ExitCode);
        Assert.Contains("ran:echo fast|wd:/workspace/src|to:30", bashOverrideResult.Output);

        // RawExecutionEnvironment passes command, working directory, and timeout override directly
        var rawResult = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                SecurityTier: SandboxSecurityTier.RestrictedReadOnly,
                Pipeline: DiagnosticExecutionPipeline.RawExecutionEnvironment,
                WorkingDirectoryOverride: "/nightcodeforge",
                TimeoutSecondsOverride: 45),
            "id && pwd");

        Assert.Equal(0, rawResult.ExitCode);
        Assert.Equal("/nightcodeforge", rawResult.EffectiveWorkingDirectory);
        Assert.Equal("ran:id && pwd|wd:/nightcodeforge|to:45", rawResult.Output);
    }

    [Fact]
    public async Task ExecuteCommandAsync_OnCancellation_RecoversCorrelatedPartialOutputWithoutCrossTalk()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "CancelRecovery",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/cancel"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        using var cts = new CancellationTokenSource();
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>(
                (cmd, wd, _, _, ct) =>
                {
                    // Unrelated concurrent background agent shell command (must not cross-talk)
                    var bgId = "bg-agent-cmd";
                    var bgRecord = new ShellCommandRecord(bgId, "dotnet test other", "/other", DateTime.UtcNow, 0, null, ShellCommandStatus.Running, null, null);
                    telemetry.RecordShellCommandStarted(bgRecord);
                    telemetry.UpdateShellCommandOutput(bgId, "NOISE_FROM_OTHER_AGENT\n", false);

                    // Diagnostic command telemetry
                    var diagId = "diag-cmd-1";
                    var diagRecord = new ShellCommandRecord(diagId, cmd, wd ?? "/workspace", DateTime.UtcNow, 0, null, ShellCommandStatus.Running, null, null);
                    telemetry.RecordShellCommandStarted(diagRecord);
                    telemetry.UpdateShellCommandOutput(diagId, "partial line 1\n", false);
                    telemetry.UpdateShellCommandOutput(bgId, "MORE_NOISE\n", false);
                    telemetry.UpdateShellCommandOutput(diagId, "partial line 2\n", false);

                    cts.Cancel();

                    telemetry.RecordShellCommandCompleted(diagRecord with
                    {
                        DurationMs = 120,
                        ExitCode = 130,
                        Status = ShellCommandStatus.Failed,
                        OutputPreview = "partial line 1\npartial line 2\n",
                        ErrorPreview = "Command execution was canceled by caller."
                    });

                    throw new OperationCanceledException(ct);
                });

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        var result = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                Pipeline: DiagnosticExecutionPipeline.RawExecutionEnvironment),
            "sleep 60",
            cts.Token);

        Assert.Equal(130, result.ExitCode);
        Assert.Equal("partial line 1\npartial line 2\n", result.Output);
        Assert.DoesNotContain("NOISE_FROM_OTHER_AGENT", result.Output);
        Assert.DoesNotContain("MORE_NOISE", result.Output);
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_ParsesAllCategories_IncludingWarningsFailuresAndNightwatchGitSkip()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "DoctorWs",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/doc"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        var simulatedDoctorStdout = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=ubuntu
            HOME=/ncf-home
            HOME_WRITABLE=1
            ===NCF_DOC:TMP_CACHES===
            DIR|/tmp|RW
            DIR|/cache/nuget|RW
            DIR|/cache/npm|MISSING
            ===NCF_DOC:MOUNTS===
            MOUNT|/workspace|RW|RW
            MOUNT|/workspace/attachments|RO|RW
            ===NCF_DOC:GIT===
            GIT_WORKTREE=true
            GIT_DIR=.git
            ## main...origin/main
            ===NCF_DOC:TOOLS===
            TOOL|git|/usr/bin/git
            TOOL|rg|/usr/bin/rg
            TOOL|dotnet|/usr/share/dotnet/dotnet
            TOOL|csnav|/opt/ncf-dotnet-tools/csnav
            TOOL|mdfetch|
            TOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser
            ===NCF_DOC:ICU===
            INVARIANT=0
            LANG=en_US.UTF-8
            LC_ALL=en_US.UTF-8
            ICU_LIB=libicuuc.so.74 (libc6,x86-64)
            .NET SDK: 10.0.100
            """;

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, simulatedDoctorStdout, string.Empty, TimeSpan.FromMilliseconds(50)));

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        var checks = await service.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: workspace.Id));

        Assert.Equal(7, checks.Count);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Images").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Identity").Status);
        Assert.Equal(DoctorCheckStatus.Warning, Assert.Single(checks, c => c.Category == "Storage").Status);

        var mountCheck = Assert.Single(checks, c => c.Category == "Mounts");
        Assert.Equal(DoctorCheckStatus.Failed, mountCheck.Status);
        Assert.Contains("/workspace/attachments", mountCheck.Summary);

        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Git").Status);

        var toolsCheck = Assert.Single(checks, c => c.Category == "Toolchains");
        Assert.Equal(DoctorCheckStatus.Warning, toolsCheck.Status);
        Assert.Contains("mdfetch", toolsCheck.Summary);

        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Globalization").Status);

        // Nightwatch skips Git check cleanly
        var nightwatchStdout = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=ubuntu
            HOME=/ncf-home
            HOME_WRITABLE=1
            ===NCF_DOC:GIT===
            GIT_SKIPPED=nightwatch
            """;
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, nightwatchStdout, string.Empty, TimeSpan.FromMilliseconds(20)));

        var nwChecks = await service.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: null,
            ScopeKindOverride: SandboxScopeKind.SystemNightwatch));
        var nwGit = Assert.Single(nwChecks, c => c.Category == "Git");
        Assert.Equal(DoctorCheckStatus.Passed, nwGit.Status);
        Assert.Contains("Nightwatch", nwGit.Summary);
    }

    [Fact]
    public async Task RecreateEnvironmentContainerAsync_DelegatesToProviderWithResolvedScope()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "RecreateWs",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/recreate"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        var capturedScopes = new List<SandboxScopeDescriptor>();
        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.RecreateEnvironmentContainerAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxScopeDescriptor, CancellationToken>((s, _) => capturedScopes.Add(s))
            .ReturnsAsync(Mock.Of<IExecutionEnvironment>());

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        await service.RecreateEnvironmentContainerAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: workspace.Id,
            TaskId: 9,
            SecurityTier: SandboxSecurityTier.Standard));

        await service.RecreateEnvironmentContainerAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: null,
            ScopeKindOverride: SandboxScopeKind.SystemNightwatch));

        Assert.Equal(2, capturedScopes.Count);
        Assert.Equal(SandboxScopeKind.TaskWorktree, capturedScopes[0].ScopeKind);
        Assert.Equal(9, capturedScopes[0].TaskId);
        Assert.Equal(SandboxScopeKind.SystemNightwatch, capturedScopes[1].ScopeKind);
        Assert.Null(capturedScopes[1].WorkspaceId);
        Assert.Equal(SandboxSecurityTier.RestrictedReadOnly, capturedScopes[1].SecurityTier);
    }

    [Fact]
    public async Task ExecuteCommandAsync_AgentBashTool_ReturnsStructuredError_WhenCommandReferencesUnmappedAttachments()
    {
        var repo = new InMemoryWorkspaceRepository();
        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        var result = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: null,
                ScopeKindOverride: SandboxScopeKind.SystemNightwatch,
                Pipeline: DiagnosticExecutionPipeline.AgentBashTool),
            "cat /workspace/attachments/file.txt");

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("Error:", result.Output);
        Assert.Contains("/workspace/attachments", result.Error);
        envMock.Verify(
            e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteCommandAsync_OnCancellation_IgnoresUnrelatedCompletedCommandWithSameText()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "SameCommandCollision",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/collision"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        using var cts = new CancellationTokenSource();
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>(
                (cmd, wd, _, _, ct) =>
                {
                    var effectiveWd = wd ?? "/workspace";

                    // An unrelated already-completed command with identical text completes after subscription
                    telemetry.RecordShellCommandCompleted(new ShellCommandRecord(
                        CommandId: "other-finished-cmd",
                        CommandLine: cmd,
                        WorkingDirectory: effectiveWd,
                        StartTime: DateTime.UtcNow.AddSeconds(-5),
                        DurationMs: 5000,
                        ExitCode: 0,
                        Status: ShellCommandStatus.Completed,
                        OutputPreview: "STALE_OTHER_OUTPUT",
                        ErrorPreview: null));

                    var diagId = "diag-real-cmd";
                    var diagRecord = new ShellCommandRecord(
                        CommandId: diagId,
                        CommandLine: cmd,
                        WorkingDirectory: effectiveWd,
                        StartTime: DateTime.UtcNow,
                        DurationMs: 0,
                        ExitCode: null,
                        Status: ShellCommandStatus.Running,
                        OutputPreview: null,
                        ErrorPreview: null);
                    telemetry.RecordShellCommandStarted(diagRecord);
                    telemetry.UpdateShellCommandOutput(diagId, "diag partial\n", false);

                    cts.Cancel();

                    telemetry.RecordShellCommandCompleted(diagRecord with
                    {
                        DurationMs = 80,
                        ExitCode = 130,
                        Status = ShellCommandStatus.Failed,
                        OutputPreview = "diag partial\n",
                        ErrorPreview = "Command execution was canceled by caller."
                    });

                    throw new OperationCanceledException(ct);
                });

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        var result = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                Pipeline: DiagnosticExecutionPipeline.RawExecutionEnvironment),
            "sleep 60",
            cts.Token);

        Assert.Equal(130, result.ExitCode);
        Assert.Equal("diag partial\n", result.Output);
        Assert.DoesNotContain("STALE_OTHER_OUTPUT", result.Output);
    }

    [Fact]
    public async Task ExecuteCommandAsync_OnCancellationBeforeCommandStarts_DoesNotLeakStaleResult()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "PreStartCancel",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/prestart"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        using var cts = new CancellationTokenSource();
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>(
                (_, _, _, _, ct) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(ct);
                });

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        var result = await service.ExecuteCommandAsync(
            new EnvironmentDiagnosticTarget(
                WorkspaceId: workspace.Id,
                Pipeline: DiagnosticExecutionPipeline.RawExecutionEnvironment),
            "sleep 60",
            cts.Token);

        Assert.Equal(-1, result.ExitCode);
        Assert.Equal(string.Empty, result.Output);
        Assert.Contains("canceled", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_ScriptUsesNonEmptyFallbackForIcu_AndQuotesMountEcho()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "DoctorScript",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/docscript"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        string? capturedScript = null;
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string?, int?, IReadOnlyDictionary<string, string>?, CancellationToken>(
                (cmd, _, _, _, _) => capturedScript = cmd)
            .ReturnsAsync(new CommandResult(0, "===NCF_DOC:IDENTITY===\nHOME_WRITABLE=1\n", string.Empty, TimeSpan.FromMilliseconds(10)));

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        await service.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: workspace.Id));

        Assert.NotNull(capturedScript);
        Assert.Contains("if [ -z \"$icu_lib\" ]; then icu_lib=$(find /usr/lib /lib", capturedScript);
        Assert.Contains("'MOUNT|/workspace", capturedScript);
        Assert.DoesNotContain("\"MOUNT|", capturedScript);
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_DetectsCaseInsensitiveInvariantMode_AndReportsNonZeroExitOnPartialOutput()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "DoctorPartialFailure",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/docpartial"
        });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(new Mock<IProcessRunner>().Object, telemetry);

        var partialDoctorStdout = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=ubuntu
            HOME=/ncf-home
            HOME_WRITABLE=1
            ===NCF_DOC:ICU===
            INVARIANT=TRUE
            LANG=en_US.UTF-8
            LC_ALL=en_US.UTF-8
            ICU_LIB=libicuuc.so.74
            .NET SDK: 10.0.100
            """;

        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock
            .Setup(e => e.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(
                130,
                partialDoctorStdout,
                "Command execution was canceled by caller.",
                TimeSpan.FromMilliseconds(35)));

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(envMock.Object);

        var service = CreateService(repo, providerMock.Object, factory, telemetry);

        var checks = await service.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(WorkspaceId: workspace.Id));

        var icuCheck = Assert.Single(checks, c => c.Category == "Globalization");
        Assert.Equal(DoctorCheckStatus.Failed, icuCheck.Status);

        var executionCheck = Assert.Single(checks, c => c.Category == "Execution" && c.Name == "Doctor Probe");
        Assert.Equal(DoctorCheckStatus.Failed, executionCheck.Status);
        Assert.Contains("130", executionCheck.Summary);
    }

    [Fact]
    public void EnvironmentDoctorProbe_ValidatesRuntimeSelinuxRootlessAndroidCargoFallbacksAndNamedVolumes()
    {
        var table = new SandboxMountTable(
            "/workspace",
            [new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)]);
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            table,
            workspaceId: 7);

        var ctx = new EnvironmentDoctorContext(
            RuntimeFlavor: ContainerRuntimeFlavor.PodmanRootless,
            ContainerArchitecture: "arm64",
            IsRootless: true,
            IsSelinuxEnforcing: true,
            ContainerImage: "ncf-stack-abc123def456:v7",
            Stacks: ["dotnet", "rust", "jvm"],
            DotnetWorkloads: ["maui-android"],
            IncludeAndroidSdk: true,
            IncludePlaywrightDeps: true,
            IncludeAcpTools: true,
            IncludeGeminiConfig: true,
            IncludeCargoCache: true);

        var script = EnvironmentDoctorProbe.BuildScript(
            scope,
            [new EnvironmentMountInfo("/repo", "/workspace", IsReadOnly: false)],
            ExecutionTier.ContainerSandbox,
            ctx,
            isWindowsOverride: false);

        Assert.Contains("RUNTIME_FLAVOR=PodmanRootless", script);
        Assert.Contains("CONTAINER_ARCH=arm64", script);
        Assert.Contains("ROOTLESS=1", script);
        Assert.Contains("SELINUX=1", script);
        Assert.Contains("WORKSPACE_WRITABLE", script);
        Assert.Contains("DOTNET_ROLL_FORWARD", script);
        Assert.Contains("dotnet workload list", script);
        Assert.Contains("JAVA_HOME", script);
        Assert.Contains("ANDROID_HOME", script);
        Assert.Contains("/cache/cargo", script);
        Assert.Contains("/tmp/ncf-npm-cache", script);
        Assert.Contains("/tmp/ncf-pnpm-store", script);
        Assert.Contains("MOUNT|/cache/ms-playwright|RW|", script);
        Assert.Contains("MOUNT|/opt/android-sdk|RW|", script);
        Assert.Contains("MOUNT|/opt/ncf-acp/agy|RO|", script);
        Assert.Contains("MOUNT|/ncf-home/.gemini|RW|", script);

        var output = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            RUNTIME_FLAVOR=PodmanRootless
            CONTAINER_ARCH=arm64
            ROOTLESS=1
            SELINUX=1
            WORKSPACE_WRITABLE=0
            ===NCF_DOC:TMP_CACHES===
            DIR|/tmp|RW
            DIR|/cache/nuget|RW
            DIR|/cache/npm|RO
            DIR|/tmp/ncf-npm-cache|RW
            DIR|/cache/pnpm|MISSING
            DIR|/tmp/ncf-pnpm-store|RW
            DIR|/cache/cargo|RW
            DIR|/cache/ms-playwright|RW
            ===NCF_DOC:MOUNTS===
            MOUNT|/workspace|RW|RW
            MOUNT|/cache/ms-playwright|RW|RW
            MOUNT|/opt/android-sdk|RW|MISSING
            MOUNT|/opt/ncf-acp/agy|RO|RO
            MOUNT|/ncf-home/.gemini|RW|RW
            ===NCF_DOC:TOOLS===
            IMAGE=ncf-stack-abc123def456:v7
            DOTNET_ROLL_FORWARD=LatestMajor
            TOOL|git|/usr/bin/git
            TOOL|rg|/usr/bin/rg
            TOOL|dotnet|/usr/share/dotnet/dotnet
            TOOL|csnav|/opt/ncf-dotnet-tools/csnav
            TOOL|mdfetch|/opt/ncf-dotnet-tools/mdfetch
            TOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser
            TOOL|ncf|/opt/ncf-dotnet-tools/ncf
            ANDROID_CHECK=1
            JAVA_HOME=/opt/java/openjdk
            ANDROID_HOME=unset
            TOOL|sdkmanager|
            TOOL|adb|/opt/android-sdk/platform-tools/adb
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(output, string.Empty, 0, scope, ExecutionTier.ContainerSandbox);

        var identity = Assert.Single(items, c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Failed, identity.Status);
        Assert.Contains("SELinux", identity.Summary);
        Assert.Contains("Rootless", identity.Summary);

        var storage = Assert.Single(items, c => c.Category == "Storage");
        Assert.Equal(DoctorCheckStatus.Warning, storage.Status);
        Assert.Contains("/tmp/ncf-npm-cache=RW", storage.Summary);
        Assert.Contains("/tmp/ncf-pnpm-store=RW", storage.Summary);

        var mounts = Assert.Single(items, c => c.Category == "Mounts");
        Assert.Equal(DoctorCheckStatus.Failed, mounts.Status);
        Assert.Contains("/opt/android-sdk", mounts.Summary);

        var tools = Assert.Single(items, c => c.Category == "Toolchains");
        Assert.Equal(DoctorCheckStatus.Warning, tools.Status);
        Assert.Contains("ncf-stack-abc123def456:v7", tools.Summary);
        Assert.Contains("DOTNET_ROLL_FORWARD=LatestMajor", tools.Summary);
        Assert.Contains("ANDROID_HOME unset", tools.Summary);
        Assert.Contains("sdkmanager missing", tools.Summary);
    }

    [Theory]
    [InlineData("RO", "RW", "RW", "RW", DoctorCheckStatus.Passed, "/cache/pnpm=RO (fallback /tmp/ncf-pnpm-store=RW ready)")]
    [InlineData("RW", "RW", "RO", "RW", DoctorCheckStatus.Passed, "/cache/npm=RO (fallback /tmp/ncf-npm-cache=RW ready)")]
    [InlineData("RO", "RO", "RW", "RW", DoctorCheckStatus.Warning, "/cache/pnpm=RO")]
    [InlineData("RW", "RW", "RO", "MISSING", DoctorCheckStatus.Warning, "/cache/npm=RO")]
    public void EnvironmentDoctorProbe_ParseStorage_HandlesReadOnlyCacheFallbacks(
        string pnpmState,
        string pnpmFallbackState,
        string npmState,
        string npmFallbackState,
        DoctorCheckStatus expectedStatus,
        string expectedSummaryFragment)
    {
        var table = new SandboxMountTable(
            "/workspace",
            [new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)]);
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            table,
            workspaceId: 7);

        var output = $"""
            ===NCF_DOC:TMP_CACHES===
            DIR|/tmp|RW
            DIR|/cache/nuget|RW
            DIR|/cache/npm|{npmState}
            DIR|/tmp/ncf-npm-cache|{npmFallbackState}
            DIR|/cache/pnpm|{pnpmState}
            DIR|/tmp/ncf-pnpm-store|{pnpmFallbackState}
            DIR|/cache/cargo|RW
            DIR|/cache/ms-playwright|RW
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(output, string.Empty, 0, scope, ExecutionTier.ContainerSandbox);
        var storage = Assert.Single(items, c => c.Category == "Storage");

        Assert.Equal(expectedStatus, storage.Status);
        Assert.Contains(expectedSummaryFragment, storage.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_WslSingleBinaryAcpWithoutGemini_AndImageFreshnessAndCargoAndWorkloads()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "WslDoctorWs",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/wsl-doc"
        });

        var runnerMock = new Mock<IProcessRunner>();
        var staleTimestamp = DateTimeOffset.UtcNow.AddDays(-45).ToString("O");
        runnerMock.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.Contains("image inspect", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, staleTimestamp, string.Empty);
                }
                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(runnerMock.Object, telemetry);

        var opts = new ContainerExecutorOptions
        {
            ContainerImage = "ncf-agent-dotnet:v7",
            MountPackageCaches = false,
            CargoCachePath = null,
            AdditionalVolumeMounts =
            [
                new ContainerVolumeMount("/wsl/agy", ContainerExecutorOptions.HostAgyContainerBinaryPath, isReadOnly: true)
            ],
            ResolvedStackImageSpec = new ContainerStackImageSpec(
                "ncf-agent-dotnet:v7",
                ["dotnet"],
                new Dictionary<string, string>(),
                ["maui-android"],
                IncludePlaywrightDeps: false,
                IncludeAndroidSdk: true,
                Platform: null,
                TargetArchitecture: "amd64",
                CustomDockerfilePath: null,
                IsBaseImage: false,
                ExtraPathDirectories: [],
                StackEnvironmentVariables: new Dictionary<string, string>())
        };

        var executor = new NightCodeForgeContainerExecutor(
            opts,
            runnerMock.Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance,
            Mock.Of<IHostUserIdentityResolver>(),
            telemetry);

        var providerMock = new Mock<IExecutionEnvironmentProvider>();
        providerMock.Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(executor);

        // Verify EnvironmentDoctorProbe script & parsing directly for WSL single-binary ACP + absent .gemini + stale image + unmounted cargo + missing workload
        var table = new SandboxMountTable("/workspace", [new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)]);
        var scope = new SandboxScopeDescriptor(SandboxScopeKind.WorkspaceClone, ExecutionMode.ContainerSandbox, SandboxSecurityTier.Standard, table, workspaceId: workspace.Id);

        var staleCtx = new EnvironmentDoctorContext(
            RuntimeFlavor: ContainerRuntimeFlavor.DockerWsl2,
            ContainerArchitecture: "amd64",
            IsRootless: false,
            IsSelinuxEnforcing: false,
            ContainerImage: "ncf-agent-dotnet:v7",
            Stacks: ["dotnet"],
            DotnetWorkloads: ["maui-android"],
            IncludeAndroidSdk: true,
            IncludePlaywrightDeps: false,
            IncludeAcpTools: true,
            IncludeGeminiConfig: false,
            IncludeCargoCache: false,
            ImageCreatedAtUtc: DateTimeOffset.UtcNow.AddDays(-45));

        var freshCtx = staleCtx with { ImageCreatedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) };

        var staleScript = EnvironmentDoctorProbe.BuildScript(scope, [], ExecutionTier.ContainerSandbox, staleCtx, isWindowsOverride: true);
        Assert.Contains("MOUNT|/opt/ncf-acp/agy|RO|", staleScript);
        Assert.DoesNotContain("MOUNT|/ncf-home/.gemini|", staleScript);
        Assert.Contains("CARGO_CACHE_EXPECTED=0", staleScript);
        Assert.Contains("IMAGE_FRESHNESS=Stale (>30d)", staleScript);
        Assert.Contains("REQUESTED_WORKLOADS=maui-android", staleScript);

        var freshScript = EnvironmentDoctorProbe.BuildScript(scope, [], ExecutionTier.ContainerSandbox, freshCtx, isWindowsOverride: true);
        Assert.Contains("IMAGE_FRESHNESS=Fresh", freshScript);

        var doctorOut = """
            ===NCF_DOC:TMP_CACHES===
            CARGO_CACHE_EXPECTED=0
            DIR|/tmp|RW
            DIR|/cache/nuget|RW
            DIR|/cache/npm|RW
            DIR|/cache/pnpm|RW
            DIR|/cache/cargo|MISSING
            DIR|/cache/ms-playwright|MISSING
            ===NCF_DOC:TOOLS===
            IMAGE=ncf-agent-dotnet:v7
            IMAGE_FRESHNESS=Stale (>30d)
            DOTNET_ROLL_FORWARD=LatestMajor
            TOOL|git|/usr/bin/git
            TOOL|rg|/usr/bin/rg
            TOOL|dotnet|/usr/share/dotnet/dotnet
            TOOL|csnav|/opt/ncf-dotnet-tools/csnav
            TOOL|mdfetch|/opt/ncf-dotnet-tools/mdfetch
            TOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser
            TOOL|ncf|/opt/ncf-dotnet-tools/ncf
            ANDROID_CHECK=1
            REQUESTED_WORKLOADS=maui-android
            JAVA_HOME=/opt/java/openjdk
            ANDROID_HOME=/opt/android-sdk
            WORKLOADS_BEGIN
            Installed Workload Id      Manifest Version
            android                    35.0.0
            WORKLOADS_END
            TOOL|sdkmanager|/opt/android-sdk/cmdline-tools/latest/bin/sdkmanager
            TOOL|adb|/opt/android-sdk/platform-tools/adb
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(doctorOut, string.Empty, 0, scope, ExecutionTier.ContainerSandbox);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(items, c => c.Category == "Storage").Status);

        var tools = Assert.Single(items, c => c.Category == "Toolchains");
        Assert.Equal(DoctorCheckStatus.Warning, tools.Status);
        Assert.Contains("Stale (>30d)", tools.Summary);
        Assert.Contains("workload 'maui-android' missing", tools.Summary);

        // Verify InspectImageCreatedUtcAsync returns the parsed timestamp cleanly
        var inspectedUtc = await executor.InspectImageCreatedUtcAsync();
        Assert.NotNull(inspectedUtc);
        Assert.True((DateTimeOffset.UtcNow - inspectedUtc.Value).TotalDays > 30);
    }

    [Fact]
    public void EnvironmentDoctorProbe_ReportsAndroidSdkGapsAndMauiTizenHint()
    {
        var table = new SandboxMountTable("/workspace", [new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)]);
        var scope = new SandboxScopeDescriptor(SandboxScopeKind.WorkspaceClone, ExecutionMode.ContainerSandbox, SandboxSecurityTier.Standard, table, workspaceId: 1);

        var ctx = new EnvironmentDoctorContext(
            RuntimeFlavor: ContainerRuntimeFlavor.DockerRootfulLinux,
            ContainerArchitecture: "amd64",
            IsRootless: false,
            IsSelinuxEnforcing: false,
            ContainerImage: "ncf-stack-abc123:v7",
            Stacks: ["dotnet"],
            DotnetWorkloads: ["maui-android"],
            IncludeAndroidSdk: true,
            IncludePlaywrightDeps: false,
            IncludeAcpTools: false);

        var script = EnvironmentDoctorProbe.BuildScript(scope, [], ExecutionTier.ContainerSandbox, ctx, isWindowsOverride: false);
        Assert.Contains("ANDROID_SDKMANAGER=", script);
        Assert.Contains("ANDROID_ADB=", script);
        Assert.Contains("ANDROID_LICENSES=", script);
        Assert.Contains("ANDROID_PLATFORMS=", script);
        Assert.Contains("MAUI_MULTI_TFM_PLAIN_NET=", script);
        Assert.Contains("| grep -q . && MAUI_HAS_USE=1", script);
        Assert.DoesNotContain("xargs -0 -r grep -Eiq", script);

        var doctorOut = """
            ===NCF_DOC:TOOLS===
            IMAGE=ncf-stack-abc123:v7
            IMAGE_FRESHNESS=Fresh
            TOOL|git|/usr/bin/git
            TOOL|rg|/usr/bin/rg
            TOOL|dotnet|/usr/share/dotnet/dotnet
            ANDROID_CHECK=1
            REQUESTED_WORKLOADS=maui-android
            JAVA_HOME=/opt/java/openjdk
            ANDROID_HOME=/opt/android-sdk
            ANDROID_SDKMANAGER=0
            ANDROID_ADB=0
            ANDROID_LICENSES=0
            ANDROID_PLATFORMS=
            MAUI_MULTI_TFM_PLAIN_NET=1
            WORKLOADS_BEGIN
            Installed Workload Id      Manifest Version
            maui-android               10.0.0
            WORKLOADS_END
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(doctorOut, string.Empty, 0, scope, ExecutionTier.ContainerSandbox);
        var tools = Assert.Single(items, c => c.Category == "Toolchains");
        Assert.Equal(DoctorCheckStatus.Warning, tools.Status);
        Assert.Contains("Android SDK cmdline-tools missing", tools.Summary);
        Assert.Contains("Android SDK platform-tools/adb missing", tools.Summary);
        Assert.Contains("Android SDK licenses missing", tools.Summary);
        Assert.Contains("Android SDK platforms/android-* missing", tools.Summary);
        Assert.Contains("maui-tizen", tools.Summary);
        Assert.Contains("NETSDK1147", tools.Summary);
    }

    [Fact]
    public void EnvironmentDoctorProbe_BaseImageAndSystemNightwatch_ScriptSkipsDotnetAndCompanionTools()
    {
        var nwTable = SandboxMountTable.ForNightwatch(
            hostNcfLogsPath: "/host/logs",
            wslNcfLogsPath: "/host/logs",
            hostSkillsPath: "/host/skills",
            wslSkillsPath: "/host/skills");
        var nwScope = SandboxScopeDescriptor.ForNightwatch(
            nwTable,
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: SandboxSecurityTier.RestrictedReadOnly,
            containerImage: ContainerStackImageBuilder.BaseImageTag);

        var nwCtx = EnvironmentDoctorContext.Empty with
        {
            ContainerImage = ContainerStackImageBuilder.BaseImageTag,
            IsBaseImage = true,
            ScopeKind = SandboxScopeKind.SystemNightwatch
        };

        Assert.False(nwCtx.HasStack(CodeStack.DotNet));
        Assert.False(nwCtx.HasStack(CodeStack.Node));

        var nwScript = EnvironmentDoctorProbe.BuildScript(
            nwScope,
            [new EnvironmentMountInfo("/host/logs", "/nightcodeforge/ncf-logs", IsReadOnly: true)],
            ExecutionTier.ContainerSandbox,
            nwCtx,
            isWindowsOverride: false);

        Assert.Contains("IS_BASE_IMAGE=1", nwScript);
        Assert.Contains("WORKSPACE_PATH=/nightcodeforge", nwScript);
        Assert.Contains("WORKSPACE_EXPECTED_RO=1", nwScript);
        Assert.Contains("for cmd in 'git' 'rg'; do", nwScript);
        Assert.DoesNotContain("dotnet --info", nwScript);
        Assert.DoesNotContain("dotnet --list-sdks", nwScript);
        Assert.DoesNotContain("dotnet nuget list source", nwScript);
        Assert.DoesNotContain("'csnav'", nwScript);
        Assert.DoesNotContain("'mdfetch'", nwScript);
        Assert.DoesNotContain("'codecondenser'", nwScript);
        Assert.DoesNotContain("'ncf'", nwScript);
        Assert.DoesNotContain("VER|node|", nwScript);

        // Also verify base-only WorkspaceClone (IsBaseImage = true) skips dotnet probes
        var baseWsTable = new SandboxMountTable(
            "/workspace",
            [new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)]);
        var baseWsScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            baseWsTable,
            workspaceId: 5,
            defaultWorkingDirectory: "/workspace/clone");
        var baseWsCtx = EnvironmentDoctorContext.Empty with
        {
            ContainerImage = ContainerStackImageBuilder.BaseImageTag,
            IsBaseImage = true,
            ScopeKind = SandboxScopeKind.WorkspaceClone
        };

        var baseWsScript = EnvironmentDoctorProbe.BuildScript(
            baseWsScope,
            [
                new EnvironmentMountInfo("/repo", "/workspace", IsReadOnly: false),
                new EnvironmentMountInfo("/repo/clone", "/workspace/clone", IsReadOnly: true)
            ],
            ExecutionTier.ContainerSandbox,
            baseWsCtx,
            isWindowsOverride: false);

        Assert.Contains("IS_BASE_IMAGE=1", baseWsScript);
        Assert.Contains("WORKSPACE_PATH=/workspace/clone", baseWsScript);
        Assert.Contains("WORKSPACE_EXPECTED_RO=1", baseWsScript);
        Assert.Contains("for cmd in 'git' 'rg'; do", baseWsScript);
        Assert.DoesNotContain("dotnet --info", baseWsScript);
        Assert.DoesNotContain("dotnet --list-sdks", baseWsScript);
        Assert.DoesNotContain("dotnet nuget list source", baseWsScript);
    }

    [Theory]
    [InlineData("/usr/bin/git", "/usr/bin/rg", "0", "libicuuc.so.74", DoctorCheckStatus.Passed, DoctorCheckStatus.Passed)]
    [InlineData("/usr/bin/git", "/usr/bin/rg", "unset", "", DoctorCheckStatus.Passed, DoctorCheckStatus.Warning)]
    [InlineData("/usr/bin/git", "/usr/bin/rg", "1", "libicuuc.so.74", DoctorCheckStatus.Passed, DoctorCheckStatus.Failed)]
    [InlineData("/usr/bin/git", "/usr/bin/rg", "true", "libicuuc.so.74", DoctorCheckStatus.Passed, DoctorCheckStatus.Failed)]
    [InlineData("/usr/bin/git", "", "0", "libicuuc.so.74", DoctorCheckStatus.Failed, DoctorCheckStatus.Passed)]
    [InlineData("", "/usr/bin/rg", "0", "libicuuc.so.74", DoctorCheckStatus.Failed, DoctorCheckStatus.Passed)]
    public void EnvironmentDoctorProbe_BaseImageAndSystemNightwatch_ParsesToolsAndIcuWithoutDotnet(
        string gitPath,
        string rgPath,
        string invariant,
        string icuLib,
        DoctorCheckStatus expectedToolsStatus,
        DoctorCheckStatus expectedIcuStatus)
    {
        var nwTable = SandboxMountTable.ForNightwatch(
            hostNcfLogsPath: "/host/logs",
            wslNcfLogsPath: "/host/logs",
            hostSkillsPath: "/host/skills",
            wslSkillsPath: "/host/skills");
        var nwScope = SandboxScopeDescriptor.ForNightwatch(
            nwTable,
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: SandboxSecurityTier.RestrictedReadOnly);

        var output = $"""
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            IS_BASE_IMAGE=1
            WORKSPACE_PATH=/nightcodeforge
            WORKSPACE_EXPECTED_RO=1
            WORKSPACE_WRITABLE=0
            ===NCF_DOC:TOOLS===
            IMAGE=ncf-agent-base:v7
            IMAGE_FRESHNESS=Fresh
            TOOL|git|{gitPath}
            TOOL|rg|{rgPath}
            ===NCF_DOC:ICU===
            INVARIANT={invariant}
            LANG=en_US.UTF-8
            ICU_LIB={icuLib}
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(output, string.Empty, 0, nwScope, ExecutionTier.ContainerSandbox);

        var identity = Assert.Single(items, c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Passed, identity.Status);
        Assert.Contains("/nightcodeforge read-only (expected for SystemNightwatch)", identity.Summary);

        var tools = Assert.Single(items, c => c.Category == "Toolchains");
        Assert.Equal(expectedToolsStatus, tools.Status);
        Assert.DoesNotContain("dotnet", tools.Summary, StringComparison.OrdinalIgnoreCase);

        var icu = Assert.Single(items, c => c.Category == "Globalization");
        Assert.Equal(expectedIcuStatus, icu.Status);
    }

    [Fact]
    public void EnvironmentDoctorProbe_BaseImage_FailsIcuOnExplicitIcuError()
    {
        var nwScope = SandboxScopeDescriptor.ForNightwatch(
            SandboxMountTable.ForNightwatch("/host/logs", "/host/logs", "/host/skills", "/host/skills"),
            executionMode: ExecutionMode.ContainerSandbox,
            securityTier: SandboxSecurityTier.RestrictedReadOnly);

        var output = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            IS_BASE_IMAGE=1
            ===NCF_DOC:ICU===
            INVARIANT=0
            LANG=en_US.UTF-8
            ICU_LIB=libicuuc.so.74
            Couldn't find a valid ICU package installed on the system.
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(output, string.Empty, 0, nwScope, ExecutionTier.ContainerSandbox);
        var icu = Assert.Single(items, c => c.Category == "Globalization");
        Assert.Equal(DoctorCheckStatus.Failed, icu.Status);
    }

    [Fact]
    public void EnvironmentDoctorProbe_DotNetWorkspace_StillRequiresDotnetAndCompanionTools()
    {
        var table = new SandboxMountTable(
            "/workspace",
            [new VirtualMountEntry("workspace", "/workspace", "/repo", "/repo", isReadOnly: false)]);
        var scope = new SandboxScopeDescriptor(
            SandboxScopeKind.TaskWorktree,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            table,
            workspaceId: 3,
            taskId: 7,
            defaultWorkingDirectory: "/workspace/task-7");

        var dotnetCtx = EnvironmentDoctorContext.Empty with
        {
            ContainerImage = "ncf-agent-dotnet:v7",
            Stacks = [CodeStack.DotNet],
            IsBaseImage = false,
            ScopeKind = SandboxScopeKind.TaskWorktree
        };

        var script = EnvironmentDoctorProbe.BuildScript(
            scope,
            [new EnvironmentMountInfo("/repo", "/workspace", IsReadOnly: false)],
            ExecutionTier.ContainerSandbox,
            dotnetCtx,
            isWindowsOverride: false);

        Assert.Contains("IS_BASE_IMAGE=0", script);
        Assert.Contains("WORKSPACE_EXPECTED_RO=0", script);
        Assert.Contains("dotnet --info", script);
        Assert.Contains("dotnet --list-sdks", script);
        Assert.Contains("dotnet nuget list source", script);
        Assert.Contains("'dotnet'", script);
        Assert.Contains("'csnav'", script);
        Assert.Contains("'mdfetch'", script);

        var outputMissingDotnet = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            IS_BASE_IMAGE=0
            WORKSPACE_PATH=/workspace/task-7
            WORKSPACE_EXPECTED_RO=0
            WORKSPACE_WRITABLE=1
            ===NCF_DOC:TOOLS===
            TOOL|git|/usr/bin/git
            TOOL|rg|/usr/bin/rg
            TOOL|dotnet|
            TOOL|csnav|/opt/ncf-dotnet-tools/csnav
            TOOL|mdfetch|
            TOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser
            TOOL|ncf|/opt/ncf-dotnet-tools/ncf
            ===NCF_DOC:ICU===
            INVARIANT=0
            LANG=en_US.UTF-8
            ICU_LIB=libicuuc.so.74
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(
            outputMissingDotnet,
            string.Empty,
            0,
            scope,
            ExecutionTier.ContainerSandbox,
            [new EnvironmentMountInfo("/repo", "/workspace", IsReadOnly: false)],
            dotnetCtx);

        var tools = Assert.Single(items, c => c.Category == "Toolchains");
        Assert.Equal(DoctorCheckStatus.Failed, tools.Status);
        Assert.Contains("dotnet", tools.Summary);
        Assert.Contains("mdfetch", tools.Summary);

        var icu = Assert.Single(items, c => c.Category == "Globalization");
        Assert.Equal(DoctorCheckStatus.Failed, icu.Status);
    }

    [Fact]
    public void EnvironmentDoctorProbe_WorkspaceCloneVsTaskWorktree_RespectsLongestPrefixReadOnlyMountContract()
    {
        var mounts = new[]
        {
            new EnvironmentMountInfo("/repo", "/workspace", IsReadOnly: false),
            new EnvironmentMountInfo("/repo/clone", "/workspace/clone", IsReadOnly: true),
            new EnvironmentMountInfo("/repo/clone/.git", "/workspace/clone/.git", IsReadOnly: false),
            new EnvironmentMountInfo("/repo/custom-ro", "/workspace/custom-ro", IsReadOnly: true)
        };

        // 1. WorkspaceClone with nested /workspace/clone:ro passes Identity when read-only
        var cloneScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            new SandboxMountTable("/workspace", [new VirtualMountEntry("clone", "/workspace/clone", "/repo/clone", "/repo/clone")]),
            workspaceId: 1,
            defaultWorkingDirectory: "/workspace/clone",
            protectCloneWorkingTree: true);

        var cloneScript = EnvironmentDoctorProbe.BuildScript(cloneScope, mounts, ExecutionTier.ContainerSandbox, context: null, isWindowsOverride: false);
        Assert.Contains("WORKSPACE_EXPECTED_RO=1", cloneScript);
        Assert.Contains("WORKSPACE_PATH=/workspace/clone", cloneScript);

        var cloneOutput = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            IS_BASE_IMAGE=0
            WORKSPACE_PATH=/workspace/clone
            WORKSPACE_EXPECTED_RO=1
            WORKSPACE_WRITABLE=0
            """;
        var cloneIdentity = Assert.Single(
            EnvironmentDoctorProbe.ParseOutput(cloneOutput, string.Empty, 0, cloneScope, ExecutionTier.ContainerSandbox, mounts),
            c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Passed, cloneIdentity.Status);
        Assert.Contains("/workspace/clone read-only (expected for WorkspaceClone)", cloneIdentity.Summary);

        // 2. TaskWorktree (even with ProtectCloneWorkingTree = true default!) must fail on WORKSPACE_WRITABLE=0
        var taskScope = new SandboxScopeDescriptor(
            SandboxScopeKind.TaskWorktree,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            new SandboxMountTable("/workspace", [new VirtualMountEntry("task-7", "/workspace/task-7", "/repo/task-7", "/repo/task-7")]),
            workspaceId: 1,
            taskId: 7,
            defaultWorkingDirectory: "/workspace/task-7",
            protectCloneWorkingTree: true);

        var taskScript = EnvironmentDoctorProbe.BuildScript(taskScope, mounts, ExecutionTier.ContainerSandbox, context: null, isWindowsOverride: false);
        Assert.Contains("WORKSPACE_EXPECTED_RO=0", taskScript);

        var taskOutput = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            IS_BASE_IMAGE=0
            WORKSPACE_PATH=/workspace/task-7
            WORKSPACE_EXPECTED_RO=0
            WORKSPACE_WRITABLE=0
            """;
        var taskIdentity = Assert.Single(
            EnvironmentDoctorProbe.ParseOutput(taskOutput, string.Empty, 0, taskScope, ExecutionTier.ContainerSandbox, mounts),
            c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Failed, taskIdentity.Status);
        Assert.Contains("/workspace/task-7 is not writable", taskIdentity.Summary);

        // 3. WorkspaceClone without nested RO mount (DefaultWorkingDirectory = /workspace, /workspace:rw) still fails on WORKSPACE_WRITABLE=0
        var rootCloneScope = new SandboxScopeDescriptor(
            SandboxScopeKind.WorkspaceClone,
            ExecutionMode.ContainerSandbox,
            SandboxSecurityTier.Standard,
            new SandboxMountTable("/workspace", [new VirtualMountEntry("", "/workspace", "/repo", "/repo")]),
            workspaceId: 1,
            defaultWorkingDirectory: "/workspace",
            protectCloneWorkingTree: true);
        var rootOnlyMounts = new[] { new EnvironmentMountInfo("/repo", "/workspace", IsReadOnly: false) };

        var rootCloneScript = EnvironmentDoctorProbe.BuildScript(rootCloneScope, rootOnlyMounts, ExecutionTier.ContainerSandbox, context: null, isWindowsOverride: false);
        Assert.Contains("WORKSPACE_EXPECTED_RO=0", rootCloneScript);

        var rootCloneOutput = """
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=1
            IS_BASE_IMAGE=0
            WORKSPACE_PATH=/workspace
            WORKSPACE_EXPECTED_RO=0
            WORKSPACE_WRITABLE=0
            """;
        var rootCloneIdentity = Assert.Single(
            EnvironmentDoctorProbe.ParseOutput(rootCloneOutput, string.Empty, 0, rootCloneScope, ExecutionTier.ContainerSandbox, rootOnlyMounts),
            c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Failed, rootCloneIdentity.Status);
        Assert.Contains("/workspace is not writable", rootCloneIdentity.Summary);

        // 4. Longest-prefix matching resolves /workspace/clone/.git:rw and /workspace/custom-ro:ro independently of /workspace:rw
        var gitDirScope = cloneScope with { DefaultWorkingDirectory = "/workspace/clone/.git" };
        var customRoScope = cloneScope with { DefaultWorkingDirectory = "/workspace/custom-ro/sub" };
        var siblingScope = cloneScope with { DefaultWorkingDirectory = "/workspace/clone-extra" };
        Assert.False(EnvironmentDoctorProbe.ResolveExpectedWorkspaceReadOnly(gitDirScope, mounts));
        Assert.True(EnvironmentDoctorProbe.ResolveExpectedWorkspaceReadOnly(customRoScope, mounts));
        Assert.False(EnvironmentDoctorProbe.ResolveExpectedWorkspaceReadOnly(siblingScope, mounts));
    }

    [Theory]
    [InlineData(SandboxScopeKind.SystemNightwatch, SandboxSecurityTier.RestrictedReadOnly, "/nightcodeforge", true)]
    [InlineData(SandboxScopeKind.WorkspaceClone, SandboxSecurityTier.Standard, "/workspace/clone", true)]
    [InlineData(SandboxScopeKind.TaskWorktree, SandboxSecurityTier.Standard, "/workspace/task-7", false)]
    public void EnvironmentDoctorProbe_UnwritableHome_FailsIdentityInEveryScope(
        SandboxScopeKind scopeKind,
        SandboxSecurityTier securityTier,
        string workDir,
        bool workspaceExpectedRo)
    {
        var scope = new SandboxScopeDescriptor(
            scopeKind,
            ExecutionMode.ContainerSandbox,
            securityTier,
            new SandboxMountTable(scopeKind == SandboxScopeKind.SystemNightwatch ? "/nightcodeforge" : "/workspace"),
            workspaceId: scopeKind == SandboxScopeKind.SystemNightwatch ? null : 1,
            taskId: scopeKind == SandboxScopeKind.TaskWorktree ? 7 : null,
            defaultWorkingDirectory: workDir);

        var output = $"""
            ===NCF_DOC:IDENTITY===
            UID=1000
            GID=1000
            USER=agent
            HOME=/ncf-home
            HOME_WRITABLE=0
            WORKSPACE_PATH={workDir}
            WORKSPACE_EXPECTED_RO={(workspaceExpectedRo ? "1" : "0")}
            WORKSPACE_WRITABLE={(workspaceExpectedRo ? "0" : "1")}
            """;

        var items = EnvironmentDoctorProbe.ParseOutput(output, string.Empty, 0, scope, ExecutionTier.ContainerSandbox);
        var identity = Assert.Single(items, c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Failed, identity.Status);
        Assert.Contains("HOME=/ncf-home is not writable", identity.Summary);
    }

    [Fact]
    public async Task RunEnvironmentDoctorAsync_SystemNightwatchBaseContainer_PassesWithoutDotnetAndWorkspaceClonePassesWithReadOnlyClone()
    {
        var repo = new InMemoryWorkspaceRepository();
        var workspace = await repo.CreateAsync(new Workspace
        {
            Name = "ReadOnlyCloneWs",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = "/repos/ro-clone",
            Ext4MirrorPath = "/home/testuser/.nightcodeforge/wks/1/clone"
        });

        var runnerMock = new Mock<IProcessRunner>();
        string? capturedNightwatchScript = null;
        string? capturedCloneScript = null;
        runnerMock
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                if (args.Contains("image inspect", StringComparison.Ordinal))
                {
                    return new ProcessExecutionResult(0, DateTimeOffset.UtcNow.AddDays(-1).ToString("O"), string.Empty);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty);
            });

        runnerMock
            .Setup(r => r.StartSession(It.IsAny<ProcessStartSpec>()))
            .Returns((ProcessStartSpec spec) =>
            {
                var args = string.Join(' ', spec.ArgumentList ?? []);
                var isNw = args.Contains("ncf-nightwatch-ro", StringComparison.Ordinal);
                return new FakeContainerShellSession(script =>
                {
                    if (isNw)
                    {
                        capturedNightwatchScript = script;
                        return """
                            ===NCF_DOC:IDENTITY===
                            UID=1000
                            GID=1000
                            USER=agent
                            HOME=/ncf-home
                            HOME_WRITABLE=1
                            IS_BASE_IMAGE=1
                            WORKSPACE_PATH=/nightcodeforge
                            WORKSPACE_EXPECTED_RO=1
                            WORKSPACE_WRITABLE=0
                            ===NCF_DOC:GIT===
                            GIT_SKIPPED=nightwatch
                            ===NCF_DOC:TOOLS===
                            IMAGE=ncf-agent-base:v7
                            IMAGE_FRESHNESS=Fresh
                            TOOL|git|/usr/bin/git
                            TOOL|rg|/usr/bin/rg
                            ===NCF_DOC:ICU===
                            INVARIANT=0
                            LANG=en_US.UTF-8
                            ICU_LIB=libicuuc.so.74
                            """;
                    }

                    capturedCloneScript = script;
                    return """
                        ===NCF_DOC:IDENTITY===
                        UID=1000
                        GID=1000
                        USER=agent
                        HOME=/ncf-home
                        HOME_WRITABLE=1
                        IS_BASE_IMAGE=0
                        WORKSPACE_PATH=/workspace/clone
                        WORKSPACE_EXPECTED_RO=1
                        WORKSPACE_WRITABLE=0
                        ===NCF_DOC:TOOLS===
                        IMAGE=ncf-agent-dotnet:v7
                        IMAGE_FRESHNESS=Fresh
                        TOOL|git|/usr/bin/git
                        TOOL|rg|/usr/bin/rg
                        TOOL|dotnet|/usr/share/dotnet/dotnet
                        TOOL|csnav|/opt/ncf-dotnet-tools/csnav
                        TOOL|mdfetch|/opt/ncf-dotnet-tools/mdfetch
                        TOOL|codecondenser|/opt/ncf-dotnet-tools/codecondenser
                        TOOL|ncf|/opt/ncf-dotnet-tools/ncf
                        ===NCF_DOC:ICU===
                        INVARIANT=0
                        LANG=en_US.UTF-8
                        ICU_LIB=libicuuc.so.74
                        10.0.100 [/usr/share/dotnet/sdk]
                        """;
                });
            });

        var telemetry = CreateTelemetryService();
        var factory = CreateContainerFactory(runnerMock.Object, telemetry);

        var baseSpec = new ContainerStackImageSpec(
            ContainerStackImageBuilder.BaseImageTag,
            [],
            new Dictionary<string, string>(),
            [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: null,
            TargetArchitecture: "amd64",
            CustomDockerfilePath: null,
            IsBaseImage: true,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        var dotnetSpec = baseSpec with
        {
            ImageTag = "ncf-agent-dotnet:v7",
            Stacks = [CodeStack.DotNet],
            IsBaseImage = false
        };

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Returns<SandboxScopeDescriptor, CancellationToken>((scope, _) =>
            {
                var isNw = scope.ScopeKind == SandboxScopeKind.SystemNightwatch;
                var opts = new ContainerExecutorOptions
                {
                    Scope = scope,
                    ContainerNameOrId = isNw ? "ncf-nightwatch-ro" : "ncf-ro-clone",
                    ContainerImage = isNw ? ContainerStackImageBuilder.BaseImageTag : "ncf-agent-dotnet:v7",
                    HostWorkspacePath = isNw ? null : "/home/testuser/.nightcodeforge/wks/1",
                    ContainerWorkspacePath = "/workspace",
                    CanonicalClonePath = isNw ? null : "/home/testuser/.nightcodeforge/wks/1/clone",
                    DefaultWorkingDirectory = isNw ? "/nightcodeforge" : "/workspace/clone",
                    ProtectCloneWorkingTree = true,
                    IsRestrictedReadOnly = isNw,
                    ResolvedStackImageSpec = isNw ? baseSpec : dotnetSpec
                };
                return Task.FromResult<IExecutionEnvironment>(new NightCodeForgeContainerExecutor(
                    opts,
                    runnerMock.Object,
                    NullLogger<NightCodeForgeContainerExecutor>.Instance,
                    Mock.Of<IHostUserIdentityResolver>(),
                    telemetry));
            });

        var service = CreateService(repo, envProviderMock.Object, factory, telemetry);

        // 1. SystemNightwatch base container
        var nwChecks = await service.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: null,
            ScopeKindOverride: SandboxScopeKind.SystemNightwatch));
        Assert.DoesNotContain(nwChecks, c => c.Status == DoctorCheckStatus.Failed);
        Assert.NotNull(capturedNightwatchScript);
        Assert.Contains("IS_BASE_IMAGE=1", capturedNightwatchScript);
        Assert.DoesNotContain("dotnet --list-sdks", capturedNightwatchScript);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(nwChecks, c => c.Category == "Toolchains").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(nwChecks, c => c.Category == "Globalization").Status);

        // 2. WorkspaceClone with ProtectCloneWorkingTree = true (/workspace:rw, /workspace/clone:ro)
        var cloneChecks = await service.RunEnvironmentDoctorAsync(new EnvironmentDiagnosticTarget(
            WorkspaceId: workspace.Id,
            ScopeKindOverride: SandboxScopeKind.WorkspaceClone));
        Assert.DoesNotContain(cloneChecks, c => c.Status == DoctorCheckStatus.Failed);
        Assert.NotNull(capturedCloneScript);
        Assert.Contains("WORKSPACE_EXPECTED_RO=1", capturedCloneScript);
        var cloneIdentity = Assert.Single(cloneChecks, c => c.Category == "Identity");
        Assert.Equal(DoctorCheckStatus.Passed, cloneIdentity.Status);
        Assert.Contains("/workspace/clone read-only (expected for WorkspaceClone)", cloneIdentity.Summary);
    }

    private sealed class FakeContainerShellSession : IProcessStreamSession
    {
        private readonly System.Collections.Concurrent.BlockingCollection<string> _stdoutQueue = new();
        private readonly System.Text.StringBuilder _commandBuffer = new();
        private readonly Func<string, string> _respond;
        private bool _disposed;

        public FakeContainerShellSession(Func<string, string> respond)
        {
            _respond = respond;
            StandardInput = new StreamWriter(new CallbackStream(OnStdinWrite), new System.Text.UTF8Encoding(false))
            {
                AutoFlush = true,
                NewLine = "\n"
            };
            StandardOutput = new StreamReader(new QueueReadStream(_stdoutQueue), new System.Text.UTF8Encoding(false));
            StandardError = new StreamReader(Stream.Null, new System.Text.UTF8Encoding(false));
        }

        public int? ExitCode => _disposed ? 0 : null;
        public bool HasExited => _disposed;
        public StreamWriter StandardInput { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }

        private void OnStdinWrite(string chunk)
        {
            _commandBuffer.Append(chunk);
            var text = _commandBuffer.ToString();
            var match = System.Text.RegularExpressions.Regex.Match(
                text,
                @"echo\s+""(__NCF_SENTINEL_[0-9a-fA-F]{32}__)\s+\$\?""");
            if (!match.Success)
            {
                return;
            }

            var sentinel = match.Groups[1].Value;
            var payload = _respond(text);
            _commandBuffer.Clear();
            _stdoutQueue.Add(payload + "\n" + sentinel + " 0\n");
        }

        public async IAsyncEnumerable<ProcessStreamChunk> ReadAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public void Kill()
        {
            _disposed = true;
            _stdoutQueue.CompleteAdding();
        }

        public void Dispose() => Kill();

        public ValueTask DisposeAsync()
        {
            Kill();
            return ValueTask.CompletedTask;
        }

        private sealed class CallbackStream(Action<string> onWrite) : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) =>
                onWrite(System.Text.Encoding.UTF8.GetString(buffer, offset, count));
        }

        private sealed class QueueReadStream(System.Collections.Concurrent.BlockingCollection<string> queue) : Stream
        {
            private byte[] _pending = [];
            private int _offset;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => 0;
            public override long Position { get => 0; set { } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_offset >= _pending.Length)
                {
                    if (!queue.TryTake(out var next, Timeout.Infinite))
                    {
                        return 0;
                    }

                    _pending = System.Text.Encoding.UTF8.GetBytes(next);
                    _offset = 0;
                }

                var toCopy = Math.Min(count, _pending.Length - _offset);
                Array.Copy(_pending, _offset, buffer, offset, toCopy);
                _offset += toCopy;
                return toCopy;
            }
        }
    }
}
