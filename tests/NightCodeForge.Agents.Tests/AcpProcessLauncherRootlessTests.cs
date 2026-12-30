using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Agents.Tests;

public sealed class AcpProcessLauncherRootlessTests
{
    [Fact]
    public async Task PrepareLaunchAsync_RootlessDockerStandard_OmitsUserFlagAndUsesPodmanCli()
    {
        var execOptions = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-rootless-acp",
            ShellExecutable = "podman",
            RuntimeFlavor = ContainerRuntimeFlavor.DockerRootlessLinux,
            IsRestrictedReadOnly = false,
            UserUidGid = "1001:1001",
            DefaultWorkingDirectory = "/workspace"
        };

        using var executor = new NightCodeForgeContainerExecutor(
            execOptions,
            Mock.Of<IProcessRunner>(),
            NullLogger<NightCodeForgeContainerExecutor>.Instance,
            Mock.Of<IHostUserIdentityResolver>(),
            Mock.Of<IOperationsTelemetryService>());

        var envProvider = new Mock<IExecutionEnvironmentProvider>();
        envProvider.Setup(p => p.GetEnvironmentAsync(It.IsAny<Workspace>(), It.IsAny<SandboxSecurityTier>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(executor);

        var launcher = new AcpProcessLauncher(
            envProvider.Object,
            Mock.Of<IWorkspacePathResolver>(),
            NullLogger<AcpProcessLauncher>.Instance);

        var context = new AgentSessionContext
        {
            Workspace = new Workspace { Id = 1, ExecutionMode = ExecutionMode.ContainerSandbox },
            ForgeTask = new ForgeTask { Id = 1 },
            Profile = new AgentProfile { Mode = AgentMode.Full, SecurityTier = SandboxSecurityTier.Standard },
            WorkspacePath = "/workspace",
            StageId = StandardStageIds.Implementation
        };

        var plan = await launcher.PrepareLaunchAsync(
            context,
            "agy",
            "acp",
            "/tmp",
            "/workspace",
            "/tmp",
            60);

        Assert.Equal("podman", plan.ProcessSpec.FileName);
        Assert.DoesNotContain("-u", plan.ProcessSpec.ArgumentList!);
    }
}
