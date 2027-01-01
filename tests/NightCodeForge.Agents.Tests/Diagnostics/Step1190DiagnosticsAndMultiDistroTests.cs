using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Agents.Context;
using NightCodeForge.Agents.Diagnostics;
using NightCodeForge.Agents.ExternalProcess;
using NightCodeForge.Agents.Memory;
using NightCodeForge.Agents.Optimizations;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Filtering;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Agents.Tests.Diagnostics;

public sealed class Step1190DiagnosticsAndMultiDistroTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1190-agents-{Guid.NewGuid():N}");

    public Step1190DiagnosticsAndMultiDistroTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void EnvironmentDoctorProbe_EmitsLfOnlyPosixScript_AndWindowsBareHostPowerShellProbe()
    {
        var workspaceMount = new Workspace
        {
            Id = 10,
            Name = "PosixDoctor",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            RepositoryPath = _tempDir
        };
        var scope = SandboxScopeDescriptor.ForWorkspace(
            workspaceMount,
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: null,
            defaultWorkingDirectory: "/workspace",
            hostWorkspacePath: "/home/dev/.nightcodeforge/wks/10");

        var expectedMounts = new[]
        {
            new EnvironmentMountInfo("/home/dev/.nightcodeforge/wks/10", "/workspace", IsReadOnly: false)
        };

        var posixScript = EnvironmentDoctorProbe.BuildScript(
            scope,
            expectedMounts,
            runtimeTier: ExecutionTier.ContainerSandbox,
            isWindowsOverride: false);

        Assert.DoesNotContain('\r', posixScript);
        Assert.Contains('\n', posixScript);
        Assert.Contains("set +e", posixScript);

        // Windows BareHost emits single-line powershell.exe -NoProfile -NonInteractive -Command without POSIX bash
        var bareWinMountTable = SandboxMountTable.ForWorkspace(
            hostWorkingDirectory: @"C:\repos\my-win-app",
            wslWorkingDirectory: "/mnt/c/repos/my-win-app",
            isReadOnly: false,
            additionalEntries:
            [
                new VirtualMountEntry(
                    virtualSubPath: "data",
                    virtualMountPath: "/workspace/data",
                    hostDirectoryPath: @"C:\data\shared",
                    wslTargetDirectoryPath: "/mnt/c/data/shared",
                    isReadOnly: true)
            ]);

        var winBareWorkspace = new Workspace
        {
            Id = 11,
            Name = "WinBareDoctor",
            ExecutionMode = ExecutionMode.BareHost,
            RepositoryPath = @"C:\repos\my-win-app"
        };
        var winBareScope = SandboxScopeDescriptor.ForWorkspace(
            winBareWorkspace,
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: bareWinMountTable,
            hostWorkspacePath: @"C:\repos\my-win-app",
            defaultWorkingDirectory: @"C:\repos\my-win-app");

        var winBareScript = EnvironmentDoctorProbe.BuildScript(
            winBareScope,
            [new EnvironmentMountInfo(@"C:\data\shared", "/workspace/data", IsReadOnly: true)],
            runtimeTier: ExecutionTier.BareHost,
            isWindowsOverride: true);

        Assert.DoesNotContain('\r', winBareScript);
        Assert.DoesNotContain('\n', winBareScript);
        Assert.StartsWith("powershell.exe -NoProfile -NonInteractive -Command \"", winBareScript, StringComparison.Ordinal);
        Assert.EndsWith("; exit 0\"", winBareScript, StringComparison.Ordinal);
        Assert.Contains($"{EnvironmentDoctorProbe.MountsSkippedKey}=BareHost", winBareScript, StringComparison.Ordinal);

        // Synthetic Windows BareHost output parses cleanly through ParseOutput using exact section markers
        var syntheticWinOutput = $"""
            {EnvironmentDoctorProbe.IdentityMarker}
            UID=DESKTOP\dev
            GID=windows
            USER=dev
            HOME=C:\Users\dev
            HOME_WRITABLE=1
            {EnvironmentDoctorProbe.TmpCachesMarker}
            DIR|/tmp|RW
            {EnvironmentDoctorProbe.MountsMarker}
            MOUNT|C:\data\shared|RO|RO
            {EnvironmentDoctorProbe.GitMarker}
            GIT_WORKTREE=true
            GIT_DIR=.git
            ## main...origin/main
            {EnvironmentDoctorProbe.ToolsMarker}
            TOOL|git|C:\Program Files\Git\cmd\git.exe
            TOOL|rg|C:\tools\rg.exe
            TOOL|dotnet|C:\Program Files\dotnet\dotnet.exe
            TOOL|csnav|C:\tools\csnav.exe
            TOOL|mdfetch|C:\tools\mdfetch.exe
            TOOL|codecondenser|C:\tools\codecondenser.exe
            {EnvironmentDoctorProbe.IcuMarker}
            INVARIANT=unset
            LANG=unset
            LC_ALL=unset
            ICU_LIB={EnvironmentDoctorProbe.WindowsNativeIcuToken}
            10.0.100 [C:\Program Files\dotnet\sdk]
            """.Replace("\r\n", "\n");

        var checks = EnvironmentDoctorProbe.ParseOutput(
            syntheticWinOutput,
            error: string.Empty,
            exitCode: 0,
            winBareScope,
            runtimeTier: ExecutionTier.BareHost);

        Assert.NotEmpty(checks);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Identity").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Storage").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Mounts").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Git").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Toolchains").Status);
        Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(checks, c => c.Category == "Globalization").Status);
    }

    [Fact]
    public async Task EnvironmentDoctorProbe_WindowsBareHost_ExecutesNativelyWithExitZero_AndIgnoresDirectoryReadOnlyFlag()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var repoDir = Path.Combine(_tempDir, "win-bare-live");
        Directory.CreateDirectory(repoDir);
        // Explorer sets FileAttributes.ReadOnly on customized directories; NTFS directories are still writable.
        File.SetAttributes(repoDir, File.GetAttributes(repoDir) | FileAttributes.ReadOnly);
        try
        {
            var workspace = new Workspace
            {
                Id = 12,
                Name = "LiveWinBareDoctor",
                ExecutionMode = ExecutionMode.BareHost,
                RepositoryPath = repoDir
            };
            var mountTable = SandboxMountTable.ForWorkspace(
                hostWorkingDirectory: repoDir,
                wslWorkingDirectory: repoDir,
                isReadOnly: false);
            var scope = SandboxScopeDescriptor.ForWorkspace(
                workspace,
                SandboxSecurityTier.Standard,
                taskId: null,
                mountTable: mountTable,
                hostWorkspacePath: repoDir,
                defaultWorkingDirectory: repoDir);

            var expectedMounts = new[] { new EnvironmentMountInfo(repoDir, "/workspace", IsReadOnly: false) };
            var script = EnvironmentDoctorProbe.BuildScript(
                scope,
                expectedMounts,
                runtimeTier: ExecutionTier.BareHost,
                isWindowsOverride: true);

            var env = new BareHostExecutionEnvironment(
                new SystemProcessRunner(),
                ExecutionTier.BareHost,
                repoDir,
                distribution: null,
                Mock.Of<IWorkspacePathResolver>());
            var cmdResult = await env.ExecuteAsync(script, repoDir, timeoutSeconds: 30);

            Assert.Equal(0, cmdResult.ExitCode);
            var parsed = EnvironmentDoctorProbe.ParseOutput(
                cmdResult.StandardOutput,
                cmdResult.StandardError,
                cmdResult.ExitCode,
                scope,
                runtimeTier: ExecutionTier.BareHost);

            Assert.DoesNotContain(parsed, c => c.Name == "Doctor Probe");
            Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(parsed, c => c.Category == "Identity").Status);
            Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(parsed, c => c.Category == "Storage").Status);
            Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(parsed, c => c.Category == "Mounts").Status);
            Assert.Equal(DoctorCheckStatus.Passed, Assert.Single(parsed, c => c.Category == "Globalization").Status);
        }
        finally
        {
            File.SetAttributes(repoDir, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnvironmentDiagnosticShellService_BuildNightwatchScope_UsesWsl2OnWindowsAndNativeOnLinux(bool isWindows)
    {
        var providerOptions = new ExecutionEnvironmentProviderOptions
        {
            DefaultWslDistribution = "Ubuntu-24.04"
        };

        SandboxScopeDescriptor? capturedScope = null;
        var containerFactoryMock = new Mock<IContainerEnvironmentFactory>();
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        envMock.Setup(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, $"{EnvironmentDoctorProbe.IdentityMarker}\nUID=1000\nHOME=/ncf-home\n", "", TimeSpan.Zero));
        containerFactoryMock
            .Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxScopeDescriptor, CancellationToken>((scope, _) => capturedScope = scope)
            .ReturnsAsync(envMock.Object);

        var envProviderMock = new Mock<IExecutionEnvironmentProvider>();
        envProviderMock
            .Setup(p => p.GetEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .Callback<SandboxScopeDescriptor, CancellationToken>((scope, _) => capturedScope = scope)
            .ReturnsAsync(envMock.Object);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns<string, string?>((p, d) => $"resolved({d}):{p}");

        var service = new EnvironmentDiagnosticShellService(
            new InMemoryWorkspaceRepository(),
            envProviderMock.Object,
            containerFactoryMock.Object,
            pathResolverMock.Object,
            CliOutputFilterRegistry.Default,
            Mock.Of<IOperationsTelemetryService>(),
            Options.Create(providerOptions),
            SecretRedactor.CreatePatternOnly(),
            Mock.Of<IContainerStackImageMaintenanceService>(),
            NullLogger<EnvironmentDiagnosticShellService>.Instance)
        {
            IsWindowsOverride = isWindows
        };

        var target = new EnvironmentDiagnosticTarget(
            WorkspaceId: null,
            ScopeKindOverride: SandboxScopeKind.SystemNightwatch);
        var doctorResults = await service.RunEnvironmentDoctorAsync(target);
        Assert.NotNull(capturedScope);
        if (isWindows)
        {
            Assert.Equal("Ubuntu-24.04", capturedScope!.WslDistribution);
            pathResolverMock.Verify(r => r.ToHostPath(It.IsAny<string>(), "Ubuntu-24.04"), Times.AtLeastOnce);
        }
        else
        {
            Assert.Null(capturedScope!.WslDistribution);
            pathResolverMock.Verify(r => r.ToHostPath(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        }
        Assert.NotEmpty(doctorResults);
    }

    [Fact]
    public async Task MultiDistroPropagation_HarnessLauncherRpcAndContextService_ForwardWorkspaceWslDistribution()
    {
        var distro = "Ubuntu-Custom";

        // 1. ExternalProcessAgentHarnessBase.ResolveWslDirectSessionWorkingDirectory passes workspace.WslDistribution
        var resolverMock = new Mock<IWorkspacePathResolver>();
        resolverMock.Setup(r => r.GetWslUserName(distro)).Returns("distrouser");
        resolverMock.Setup(r => r.GetAgentWorkingClonePath(5, distro)).Returns("~/.nightcodeforge/wks/5/clone");

        var workspace = new Workspace
        {
            Id = 5,
            Name = "Distro Workspace",
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = distro,
            RepositoryPath = _tempDir,
            Ext4MirrorPath = "~/.nightcodeforge/wks/5/clone"
        };

        var sessionCtx = new AgentSessionContext
        {
            ForgeTask = new ForgeTask { Id = 8, Title = "T", Description = "D" },
            StageId = StandardStageIds.Implementation,
            Profile = new AgentProfile { Name = "Agy", HarnessId = StandardHarnessIds.Acp },
            Workspace = workspace
        };

        var resolvedWslDir = ExternalProcessAgentHarnessBase.ResolveWslDirectSessionWorkingDirectory(sessionCtx, resolverMock.Object);
        Assert.Equal("/home/distrouser/.nightcodeforge/wks/5/task-8", resolvedWslDir);
        resolverMock.Verify(r => r.GetWslUserName(distro), Times.AtLeastOnce);
        Assert.Equal("/root/.local/bin/agy", ExternalProcessAgentHarnessBase.ExpandWslTildePath(@"~\.local\bin\agy", "ROOT"));

        // 2. AcpProcessLauncher uses workspace.WslDistribution for -d and GetWslUserName(distro)
        var launcher = new AcpProcessLauncher(
            Mock.Of<IExecutionEnvironmentProvider>(),
            resolverMock.Object,
            NullLogger<AcpProcessLauncher>.Instance);
        var launchPlan = await launcher.PrepareLaunchAsync(
            sessionCtx,
            "agy",
            "acp",
            _tempDir,
            resolvedWslDir,
            _tempDir,
            300);
        Assert.Equal(["-d", distro, "--", "/home/distrouser/.local/bin/agy", "acp"], launchPlan.ProcessSpec.ArgumentList);

        // 3. AgentWorkspaceContextService.ResolveLocations uses distro overload when Ext4MirrorPath is unset
        var wslNoMirrorWorkspace = new Workspace
        {
            Id = 5,
            Name = "Distro Workspace No Mirror",
            ExecutionMode = ExecutionMode.WslDirect,
            WslDistribution = distro,
            RepositoryPath = _tempDir,
            Ext4MirrorPath = null
        };
        var contextService = new AgentWorkspaceContextService(
            resolverMock.Object,
            new AgentsMdService(),
            Mock.Of<IWorkspaceSymbolService>(),
            Mock.Of<ITaskMarkdownSyncService>(),
            TestBacklogContext.CreateDefault(),
            new TranscriptAnalysisService(),
            new NoopAgentMemoryTurnTracker(),
            NightCodeForge.Core.Execution.NoOpSandboxCustomizationResolver.Instance,
            NullLogger<AgentWorkspaceContextService>.Instance);

        var locations = contextService.ResolveLocations(wslNoMirrorWorkspace, taskId: 8, workspacePathOverride: null);
        Assert.Equal("~/.nightcodeforge/wks/5/clone", locations.AgentWorkingDir);
        resolverMock.Verify(r => r.GetAgentWorkingClonePath(5, distro), Times.AtLeastOnce);

        // 4. AcpHostRpcHandler forwards workspace.WslDistribution when resolving /workspace/attachments/... on disk
        var attachHostDir = Path.Combine(_tempDir, "distro-attachments");
        Directory.CreateDirectory(attachHostDir);
        await File.WriteAllTextAsync(Path.Combine(attachHostDir, "sample.txt"), "hello distro");
        resolverMock.Setup(r => r.GetAttachmentsPath(5, distro)).Returns("~/.nightcodeforge/wks/5/attachments");
        resolverMock.Setup(r => r.ToHostPath("/home/distrouser/.nightcodeforge/wks/5/attachments", distro)).Returns(attachHostDir);
        resolverMock.Setup(r => r.ResolveCruciblePath(5, "/workspace/attachments/sample.txt", 8, distro))
            .Returns(Path.Combine(attachHostDir, "sample.txt"));
        resolverMock.Setup(r => r.ResolveCruciblePath(5, It.Is<string>(s => s != "/workspace/attachments/sample.txt"), It.IsAny<int?>(), distro))
            .Returns(attachHostDir);

        var rpcHandler = new AcpHostRpcHandler(
            Mock.Of<IExecutionEnvironmentProvider>(),
            new EditorConfigService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Agents.Tools.EditorConfig.EditorConfigService>.Instance),
            new EditorConfigFileApplier(),
            resolverMock.Object,
            Mock.Of<IAgentMemoryWriteNotifier>(),
            NullLogger<AcpHostRpcHandler>.Instance);

        var rpcCtx = new AcpHostRpcContext("sess-distro", sessionCtx, _tempDir, _tempDir);
        var rpcRes = await rpcHandler.HandleAsync(
            AcpHostMethods.FsReadTextFile,
            JsonNode.Parse("{\"path\":\"/workspace/attachments/sample.txt\"}"),
            rpcCtx,
            CancellationToken.None);

        Assert.False(rpcRes.IsError, rpcRes.ErrorMessage);
        resolverMock.Verify(r => r.ResolveCruciblePath(5, "/workspace/attachments/sample.txt", 8, distro), Times.AtLeastOnce);
        resolverMock.Verify(r => r.GetAttachmentsPath(5, distro), Times.AtLeastOnce);
        resolverMock.Verify(r => r.ToHostPath("/home/distrouser/.nightcodeforge/wks/5/attachments", distro), Times.AtLeastOnce);
    }
}
