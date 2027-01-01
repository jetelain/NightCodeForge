using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class Step1199ImageDriftAndPruningTests
{
    private static ProcessExecutionResult Ok(string stdout = "") =>
        new(0, stdout, string.Empty);

    private static ProcessExecutionResult Fail(int exitCode, string stderr) =>
        new(exitCode, string.Empty, stderr);

    private static string[] GetArgs(ProcessStartSpec spec) =>
        spec.ArgumentList?.ToArray() ??
        (spec.Arguments ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static bool HasArgs(ProcessStartSpec spec, params string[] expected)
    {
        var args = GetArgs(spec);
        return expected.All(e => args.Contains(e, StringComparer.Ordinal));
    }

    [Fact]
    public async Task InspectContainerImageDriftAsync_DetectsTagMismatchAndMatchingImage()
    {
        var runner = new Mock<IProcessRunner>();
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-sandbox-1-task-323",
            ContainerImage = "ncf-stack-335528a94b7d:v7",
            UseWsl = false
        };

        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "{{.Config.Image}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("ncf-stack-fed40b018131:v7\n"));

        var mismatch = await ContainerMountAndDriftBuilder.InspectContainerImageDriftAsync(runner.Object, options);

        Assert.True(mismatch.HasDrift);
        Assert.Equal("ncf-stack-fed40b018131:v7", mismatch.ActualImageTag);
        Assert.Equal("ncf-stack-335528a94b7d:v7", mismatch.TargetImageTag);
        Assert.Contains("Image mismatch", mismatch.Reason, StringComparison.Ordinal);

        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "{{.Config.Image}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("ncf-stack-335528a94b7d:v7\n"));
        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "{{.Image}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("sha256:abc123def456\n"));
        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "image", "{{.Id}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("sha256:abc123def456\n"));

        var matching = await ContainerMountAndDriftBuilder.InspectContainerImageDriftAsync(runner.Object, options);

        Assert.False(matching.HasDrift);
        Assert.Null(matching.Reason);
        Assert.Equal("ncf-stack-335528a94b7d:v7", matching.ActualImageTag);
    }

    [Fact]
    public async Task PruneOrphanedStackImagesAsync_DryRun_ExcludesReferencedProtectedAndNonStackImages()
    {
        var runner = new Mock<IProcessRunner>();
        var rmiCalls = new List<IReadOnlyList<string>>();

        runner
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = GetArgs(spec);
                if (args.Contains("image") && args.Contains("ls"))
                {
                    return Ok(string.Join('\n',
                        "ncf-stack-fed40b018131:v7,111111111111,8.79GB,2026-01-01 00:00:00 +0000 UTC",
                        "ncf-stack-d49afa2e60c2:v7,222222222222,8.78GB,2026-01-02 00:00:00 +0000 UTC",
                        "ncf-stack-335528a94b7d:v7,333333333333,8.78GB,2026-01-03 00:00:00 +0000 UTC",
                        "ncf-stack-999999999999:v7,444444444444,5.00GB,2026-01-04 00:00:00 +0000 UTC",
                        "ncf-agent-base:v7,555555555555,2.00GB,2026-01-05 00:00:00 +0000 UTC",
                        "ncf-agent-dotnet:v7,666666666666,4.00GB,2026-01-05 00:00:00 +0000 UTC",
                        "ncf-bench-sample:latest,777777777777,1.00GB,2026-01-05 00:00:00 +0000 UTC",
                        "ubuntu:24.04,888888888888,80MB,2026-01-05 00:00:00 +0000 UTC",
                        "<none>:<none>,999999999999,100MB,2026-01-05 00:00:00 +0000 UTC"));
                }

                if (args.Contains("ps") && args.Contains("{{.ID}},{{.Image}}"))
                {
                    return Ok("ctr1,ncf-stack-d49afa2e60c2:v7\nctr2,some-alias\n");
                }

                if (args.Contains("inspect"))
                {
                    return Ok("sha256:222222222222abcdef,ncf-stack-d49afa2e60c2:v7\nsha256:444444444444fedcba,some-alias\n");
                }

                if (args.Contains("rmi"))
                {
                    rmiCalls.Add(args.ToArray());
                    return Ok("Untagged: ...\n");
                }

                return Fail(1, $"Unexpected docker command: {string.Join(" ", args)}");
            });

        var builder = new ContainerStackImageBuilder(
            runner.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            new Mock<IWorkspacePathResolver>().Object,
            NullLogger<ContainerStackImageBuilder>.Instance);

        var protectedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ncf-stack-335528a94b7d:v7"
        };

        var preview = await builder.PruneOrphanedStackImagesAsync(
            protectedTags,
            dryRun: true,
            useWsl: false,
            wslDistribution: null,
            wslExecutable: null,
            containerCliExecutable: "docker");

        Assert.True(preview.DryRun);
        Assert.Equal(4, preview.TotalStackImages);
        Assert.Equal(3, preview.KeptCount);
        Assert.Equal(1, preview.CandidateCount);
        Assert.Equal(0, preview.RemovedCount);
        Assert.Empty(rmiCalls);
        Assert.Single(preview.Candidates);
        Assert.Equal("ncf-stack-fed40b018131:v7", preview.Candidates[0].ImageTag);
        Assert.Equal(8_790_000_000L, preview.ReclaimableBytes);
        Assert.Equal(0L, preview.ReclaimedBytes);
        Assert.Contains(preview.Kept, k => k.ImageTag == "ncf-stack-d49afa2e60c2:v7" && k.IsReferencedByContainer);
        Assert.Contains(preview.Kept, k => k.ImageTag == "ncf-stack-999999999999:v7" && k.IsReferencedByContainer);
        Assert.Contains(preview.Kept, k => k.ImageTag == "ncf-stack-335528a94b7d:v7" && k.IsProtectedTarget);
    }

    [Fact]
    public async Task PruneOrphanedStackImagesAsync_Apply_RemovesOnlyCandidates_AndFailsLoudlyOnRmiError()
    {
        var runner = new Mock<IProcessRunner>();
        var rmiTargets = new List<string>();
        var failRmi = false;

        runner
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessStartSpec spec, CancellationToken _) =>
            {
                var args = GetArgs(spec);
                if (args.Contains("image") && args.Contains("ls"))
                {
                    return Ok("ncf-stack-orphan1:v7,aaaa11111111,2.5GB,2026-01-01 00:00:00 +0000 UTC\nncf-stack-active1:v7,bbbb22222222,3.0GB,2026-01-02 00:00:00 +0000 UTC");
                }

                if (args.Contains("ps"))
                {
                    return Ok(string.Empty);
                }

                if (args.Contains("rmi"))
                {
                    var tag = args[^1];
                    rmiTargets.Add(tag);
                    return failRmi
                        ? Fail(1, "Error response from daemon: image is being used")
                        : Ok($"Untagged: {tag}");
                }

                return Fail(1, "Unexpected");
            });

        var builder = new ContainerStackImageBuilder(
            runner.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            new Mock<IWorkspacePathResolver>().Object,
            NullLogger<ContainerStackImageBuilder>.Instance);

        var protectedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ncf-stack-active1:v7" };

        var applied = await builder.PruneOrphanedStackImagesAsync(
            protectedTags,
            dryRun: false,
            useWsl: false,
            wslDistribution: null,
            wslExecutable: null,
            containerCliExecutable: "docker");

        Assert.False(applied.DryRun);
        Assert.Equal(1, applied.RemovedCount);
        Assert.Equal(["ncf-stack-orphan1:v7"], applied.RemovedImageTags);
        Assert.Equal(["ncf-stack-orphan1:v7"], rmiTargets);
        Assert.Equal(2_500_000_000L, applied.ReclaimedBytes);

        failRmi = true;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            builder.PruneOrphanedStackImagesAsync(
                protectedTags,
                dryRun: false,
                useWsl: false,
                wslDistribution: null,
                wslExecutable: null,
                containerCliExecutable: "docker"));
        Assert.Contains("ncf-stack-orphan1:v7", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PruneOrphanedStackImagesAsync_WhenDockerUnavailable_ThrowsDockerUnavailableException()
    {
        var runner = new Mock<IProcessRunner>();
        runner
            .Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Fail(1, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock"));

        var builder = new ContainerStackImageBuilder(
            runner.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            new Mock<IWorkspacePathResolver>().Object,
            NullLogger<ContainerStackImageBuilder>.Instance);

        await Assert.ThrowsAsync<DockerUnavailableException>(() =>
            builder.PruneOrphanedStackImagesAsync(
                new HashSet<string>(),
                dryRun: true,
                useWsl: false,
                wslDistribution: null,
                wslExecutable: null,
                containerCliExecutable: "docker"));
    }

    [Fact]
    public async Task ContainerStackImageMaintenanceService_ProtectsExplicitWorkspaceAndActiveTaskTargets()
    {
        var workspace = new Workspace
        {
            Id = 5,
            Name = "Alpha",
            RepositoryPath = "/repo/alpha",
            ExecutionMode = ExecutionMode.ContainerSandbox,
            ContainerImage = "ncf-stack-explicit0001:v7"
        };
        var activeTask = new ForgeTask { Id = 10, WorkspaceId = 5, Status = TaskOverallStatus.Open };
        var closedTask = new ForgeTask { Id = 11, WorkspaceId = 5, Status = TaskOverallStatus.Closed };
        var waitingTask = new ForgeTask { Id = 12, WorkspaceId = 5, Status = TaskOverallStatus.Failed, IsWaitingForHuman = true };

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([workspace]);

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByWorkspaceIdAsync(5, It.IsAny<CancellationToken>()))
            .ReturnsAsync([activeTask, closedTask, waitingTask]);

        var factory = new Mock<IContainerEnvironmentFactory>();
        factory
            .Setup(f => f.BuildWorkspaceScope(workspace, SandboxSecurityTier.Standard, It.IsAny<int?>()))
            .Returns((Workspace w, SandboxSecurityTier tier, int? tid) =>
                SandboxScopeDescriptor.ForWorkspace(w, tier, tid, mountTable: null));

        var runtime = new ContainerRuntimeCapabilities(
            ContainerRuntimeFlavor.DockerRootfulLinux,
            "docker",
            "amd64",
            IsRootless: false,
            IsSelinuxEnforcing: false);

        var detector = new Mock<IContainerRuntimeDetector>();
        detector
            .Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtime);

        var stackBuilder = new Mock<IContainerStackImageBuilder>();
        stackBuilder
            .Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), runtime))
            .Returns((SandboxScopeDescriptor scope, ContainerRuntimeCapabilities _) =>
                new ContainerStackImageSpec(
                    ImageTag: scope.TaskId.HasValue ? $"ncf-stack-task-{scope.TaskId}:v7" : "ncf-stack-ws-5:v7",
                    Stacks: [],
                    SdkVersions: new Dictionary<string, string>(),
                    DotnetWorkloads: [],
                    IncludePlaywrightDeps: false,
                    IncludeAndroidSdk: false,
                    Platform: null,
                    TargetArchitecture: "amd64",
                    CustomDockerfilePath: null,
                    IsBaseImage: false,
                    ExtraPathDirectories: [],
                    StackEnvironmentVariables: new Dictionary<string, string>()));

        IReadOnlySet<string>? capturedProtected = null;
        stackBuilder
            .Setup(b => b.PruneOrphanedStackImagesAsync(
                It.IsAny<IReadOnlySet<string>>(),
                true,
                false,
                null,
                It.IsAny<string?>(),
                "docker",
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlySet<string>, bool, bool, string?, string?, string, CancellationToken>(
                (tags, _, _, _, _, _, _) => capturedProtected = tags)
            .ReturnsAsync(new StackImagePruneResult(true, 0, 0, 0, 0, 0, 0, [], [], []));

        var sut = new ContainerStackImageMaintenanceService(
            wsRepo.Object,
            taskRepo.Object,
            factory.Object,
            detector.Object,
            stackBuilder.Object,
            Options.Create(new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerStackImageMaintenanceService>.Instance)
        {
            IsWindowsOverride = false
        };

        await sut.PruneStackImagesAsync(dryRun: true);

        Assert.NotNull(capturedProtected);
        Assert.Contains("ncf-stack-explicit0001:v7", capturedProtected!);
        Assert.Contains("ncf-stack-ws-5:v7", capturedProtected!);
        Assert.Contains("ncf-stack-task-10:v7", capturedProtected!);
        Assert.Contains("ncf-stack-task-12:v7", capturedProtected!);
        Assert.DoesNotContain("ncf-stack-task-11:v7", capturedProtected!);
    }

    [Fact]
    public async Task ReconcileTaskContainerImageAsync_RecreatesDriftedContainer_AndLeavesMatchingUntouched()
    {
        var workspace = new Workspace
        {
            Id = 7,
            Name = "DriftWS",
            RepositoryPath = "/repo/drift",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var factory = new Mock<IContainerEnvironmentFactory>();
        factory
            .Setup(f => f.BuildWorkspaceScope(workspace, It.IsAny<SandboxSecurityTier>(), 323))
            .Returns((Workspace w, SandboxSecurityTier tier, int? tid) =>
                SandboxScopeDescriptor.ForWorkspace(w, tier, tid, mountTable: null));

        factory
            .Setup(f => f.InspectAndPrepareImageDriftAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerImageDriftInspection(
                ContainerExists: true,
                NeedsRecreation: true,
                ContainerName: "ncf-sandbox-7-task-323",
                PreviousImageTag: "ncf-stack-old:v7",
                TargetImageTag: "ncf-stack-new:v7",
                Reason: "Image mismatch: 'ncf-stack-old:v7' vs 'ncf-stack-new:v7'"));
        factory
            .Setup(f => f.InspectAndPrepareImageDriftAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.RestrictedReadOnly),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerImageDriftInspection(
                ContainerExists: false,
                NeedsRecreation: false,
                ContainerName: "ncf-sandbox-7-task-323-ro",
                PreviousImageTag: null,
                TargetImageTag: null,
                Reason: null));

        var recreatedEnv = new Mock<IExecutionEnvironment>();
        factory
            .Setup(f => f.CreateContainerEnvironmentAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 323),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(recreatedEnv.Object);

        var customizationResolver = new Mock<ISandboxCustomizationResolver>();
        customizationResolver
            .Setup(r => r.ResolveAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ResolvedSandboxCustomization.Empty);

        var services = new ServiceCollection();
        services.AddSingleton(customizationResolver.Object);
        using var sp = services.BuildServiceProvider();

        var provider = new ExecutionEnvironmentProvider(
            new BareHostExecutionEnvironment(new Mock<IProcessRunner>().Object, new Mock<IWorkspacePathResolver>().Object),
            new Mock<IProcessRunner>().Object,
            new Mock<IGitWorkspaceManager>().Object,
            factory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var recreated = await provider.ReconcileTaskContainerImageAsync(workspace, 323);

        Assert.Equal(ContainerImageDriftOutcome.Recreated, recreated.Outcome);
        Assert.Equal("ncf-stack-old:v7", recreated.PreviousImageTag);
        Assert.Equal("ncf-stack-new:v7", recreated.TargetImageTag);
        factory.Verify(f => f.RemoveContainerAsync(
            It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 323),
            It.IsAny<CancellationToken>()), Times.Once);
        factory.Verify(f => f.CreateContainerEnvironmentAsync(
            It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard && s.TaskId == 323),
            It.IsAny<CancellationToken>()), Times.Once);

        factory.Invocations.Clear();
        factory
            .Setup(f => f.InspectAndPrepareImageDriftAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.Standard),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerImageDriftInspection(
                ContainerExists: true,
                NeedsRecreation: false,
                ContainerName: "ncf-sandbox-7-task-323",
                PreviousImageTag: "ncf-stack-new:v7",
                TargetImageTag: "ncf-stack-new:v7",
                Reason: null));

        var upToDate = await provider.ReconcileTaskContainerImageAsync(workspace, 323);

        Assert.Equal(ContainerImageDriftOutcome.UpToDate, upToDate.Outcome);
        factory.Verify(f => f.RemoveContainerAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()), Times.Never);
        factory.Verify(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileTaskContainerImageAsync_SkipsActivelyExecutingContainer()
    {
        var workspace = new Workspace
        {
            Id = 8,
            Name = "BusyWS",
            RepositoryPath = "/repo/busy",
            ExecutionMode = ExecutionMode.ContainerSandbox
        };

        var scope = SandboxScopeDescriptor.ForWorkspace(workspace, SandboxSecurityTier.Standard, 55, mountTable: null);
        using var executor = new NightCodeForgeContainerExecutor(
            new ContainerExecutorOptions
            {
                Scope = scope,
                ContainerNameOrId = "ncf-sandbox-8-task-55",
                ContainerImage = "ncf-stack-old:v7",
                AutoStartContainer = false
            },
            new Mock<IProcessRunner>().Object,
            NullLogger<NightCodeForgeContainerExecutor>.Instance,
            new Mock<IHostUserIdentityResolver>().Object,
            new Mock<IOperationsTelemetryService>().Object);

        var factory = new Mock<IContainerEnvironmentFactory>();
        factory
            .Setup(f => f.BuildWorkspaceScope(workspace, It.IsAny<SandboxSecurityTier>(), 55))
            .Returns((Workspace w, SandboxSecurityTier tier, int? tid) =>
                SandboxScopeDescriptor.ForWorkspace(w, tier, tid, mountTable: null));
        factory
            .Setup(f => f.CreateContainerEnvironmentAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(executor);
        factory
            .Setup(f => f.InspectAndPrepareImageDriftAsync(
                It.Is<SandboxScopeDescriptor>(s => s.SecurityTier == SandboxSecurityTier.RestrictedReadOnly),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerImageDriftInspection(false, false, "ncf-sandbox-8-task-55-ro", null, null, null));

        var customizationResolver = new Mock<ISandboxCustomizationResolver>();
        customizationResolver
            .Setup(r => r.ResolveAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ResolvedSandboxCustomization.Empty);

        var services = new ServiceCollection();
        services.AddSingleton(customizationResolver.Object);
        using var sp = services.BuildServiceProvider();

        var provider = new ExecutionEnvironmentProvider(
            new BareHostExecutionEnvironment(new Mock<IProcessRunner>().Object, new Mock<IWorkspacePathResolver>().Object),
            new Mock<IProcessRunner>().Object,
            new Mock<IGitWorkspaceManager>().Object,
            factory.Object,
            new Mock<IWslMetadataService>().Object,
            new Mock<ICompanionToolInstaller>().Object,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExecutionEnvironmentProvider>.Instance);

        var env = await provider.GetEnvironmentAsync(workspace, SandboxSecurityTier.Standard, 55);
        Assert.Same(executor, env);

        var isExecutingField = typeof(NightCodeForgeContainerExecutor).GetField("_isExecuting", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(isExecutingField);
        isExecutingField!.SetValue(executor, true);
        Assert.True(executor.IsExecuting);

        try
        {
            var result = await provider.ReconcileTaskContainerImageAsync(workspace, 55);

            Assert.Equal(ContainerImageDriftOutcome.SkippedExecuting, result.Outcome);
            Assert.Equal("ncf-sandbox-8-task-55", result.ContainerName);
            factory.Verify(f => f.RemoveContainerAsync(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            isExecutingField.SetValue(executor, false);
        }
    }

    [Fact]
    public async Task InspectContainerImageDriftAsync_DetectsSameTagMismatchedImageId()
    {
        var runner = new Mock<IProcessRunner>();
        var options = new ContainerExecutorOptions
        {
            ContainerNameOrId = "ncf-sandbox-1-task-323",
            ContainerImage = "ncf-stack-335528a94b7d:v7",
            UseWsl = false
        };

        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "{{.Config.Image}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("ncf-stack-335528a94b7d:v7\n"));
        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "{{.Image}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("sha256:oldimageid123456\n"));
        runner
            .Setup(r => r.RunAsync(
                It.Is<ProcessStartSpec>(s => HasArgs(s, "image", "{{.Id}}")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Ok("sha256:newimageid654321\n"));

        var drift = await ContainerMountAndDriftBuilder.InspectContainerImageDriftAsync(runner.Object, options);

        Assert.True(drift.HasDrift);
        Assert.Equal("ncf-stack-335528a94b7d:v7", drift.ActualImageTag);
        Assert.Equal("ncf-stack-335528a94b7d:v7", drift.TargetImageTag);
        Assert.Equal("sha256:oldimageid123456", drift.ActualImageId);
        Assert.Equal("sha256:newimageid654321", drift.TargetImageId);
        Assert.Contains("image ID", drift.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("512B", 512L)]
    [InlineData("12.5KB", 12_500L)]
    [InlineData("42.5MB", 42_500_000L)]
    [InlineData("2GiB", 2_147_483_648L)]
    [InlineData("1TiB", 1_099_511_627_776L)]
    [InlineData("", 0L)]
    [InlineData("   ", 0L)]
    [InlineData("invalid", 0L)]
    [InlineData("-5GB", 0L)]
    [InlineData("10XB", 0L)]
    public void ParseDockerSizeToBytes_HandlesValidAndInvalidUnits(string raw, long expected)
    {
        Assert.Equal(expected, ContainerStackImageBuilder.ParseDockerSizeToBytes(raw));
    }
}
