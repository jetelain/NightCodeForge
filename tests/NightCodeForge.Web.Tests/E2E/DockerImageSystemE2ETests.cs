using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Acp;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Services;
using NightCodeForge.Infrastructure.Telemetry;
using NightCodeForge.Web.Services;
using Xunit;
using Xunit.Abstractions;

namespace NightCodeForge.Web.Tests.E2E;

/// <summary>
/// Non-parallel xUnit collection serializing live Docker image and named-volume E2E tests
/// that share <c>ncf-agent-*:v7</c> images and <c>ncf-acp-tools-*</c> / <c>ncf-android-sdk-*</c> volumes.
/// </summary>
[CollectionDefinition(Name)]
public sealed class DockerImageE2ECollection : ICollectionFixture<DockerImageE2ECollection.Marker>
{
    public const string Name = "DockerImageE2E";

    public sealed class Marker;
}

/// <summary>
/// Live end-to-end tests for NightCodeForge's Docker image system (<c>ncf-agent-base:v7</c>,
/// <c>ncf-agent-dotnet:v7</c>, companion tools, <c>agy</c> + host auth, custom environment metacharacters,
/// secret-safe <c>-e NAME</c> forwarding, <c>:ro</c> reference mounts, and zero drift under <c>wsl.exe --exec</c>).
/// </summary>
[Collection(DockerImageE2ECollection.Name)]
[Trait("Category", "E2E")]
public sealed class DockerImageSystemE2ETests
{
    private const string EphemeralContainerPrefix = "ncf-docker-e2e-";
    private const string EphemeralDirPrefix = "ncf-docker-e2e-";
    private const string ReferenceAlias = "e2e-ref";
    private const string ReferenceMarkerFileName = "marker.txt";
    private const string ReferenceBlockedFileName = "blocked.txt";
    private const string ReferenceMarkerPrefix = "ncf-ro-ref-marker-";
    private const string PlainEnvName = "NCF_E2E_PLAIN";
    private const string PlainEnvValue = "a|b;c";
    private const string SecretEnvName = "NCF_E2E_SECRET";
    private const string NonDotnetStackImageTag = "ncf-agent-node:v7";
    private const string MinimalDotnetRuntimePath = "/opt/ncf-dotnet-runtime";
    private const string ExpectedDotnetMajorPrefix = "10.";
    private const string AgyOAuthTokenContainerPath = "/ncf-home/.gemini/antigravity-cli/antigravity-oauth-token";
    private const string CloneSubDirectoryName = "clone";
    private const string TmpSubDirectoryName = "tmp";
    private const string RefDirSuffix = "-ref";
    private const string NoSuchContainerMarker = "No such container";
    private const string NoSuchObjectMarker = "No such object";
    private const string AgyCommand = "agy";

    private const int ShortCliTimeoutSeconds = 30;
    private const int ContainerCommandTimeoutSeconds = 60;
    private const int ProvisionTimeoutSeconds = 180;
    private const int RunIdLength = 12;
    private const int ContainerSuffixLength = 8;

    private static readonly string[] RequiredCompanionTools =
    [
        "csnav",
        "mdfetch",
        "codecondenser",
        "ncf"
    ];

    private static readonly string[] BaselineVersionTools =
    [
        "git",
        "rg",
        "bash",
        AgyCommand
    ];

    private readonly ITestOutputHelper _output;

    public DockerImageSystemE2ETests(ITestOutputHelper output)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
    }

    [Fact]
    public async Task SandboxToolchainManagementService_LoadSnapshot_ListsV7ImagesVolumesAndCompanionToolsCleanly()
    {
        var ctx = await CreateLiveContextAsync();

        await EnsureManagedImageReadyAsync(ctx, ContainerStackImageBuilder.BaseImageTag);
        await EnsureManagedImageReadyAsync(ctx, ContainerStackImageBuilder.DotnetImageTag);

        var service = new SandboxToolchainManagementService(
            ctx.RuntimeDetector,
            ctx.UserIdentityResolver,
            ctx.StackImageBuilder,
            ctx.ToolchainProvisioner,
            ctx.Runner,
            ctx.WslMetadata,
            ctx.SecurityOptionsMonitor,
            ctx.ExecutionOptions,
            NullLogger<SandboxToolchainManagementService>.Instance);

        var snapshot = await service.LoadSnapshotAsync(clearCache: true);

        Assert.Null(snapshot.DiagnosticError);

        var baseImage = Assert.Single(snapshot.Images, i =>
            string.Equals(i.ImageTag, ContainerStackImageBuilder.BaseImageTag, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ManagedImageStatus.Ready, baseImage.Status);
        Assert.False(string.IsNullOrWhiteSpace(baseImage.ImageId));
        Assert.False(string.IsNullOrWhiteSpace(baseImage.SizeDisplay));
        Assert.NotNull(baseImage.CreatedAtUtc);

        var dotnetImage = Assert.Single(snapshot.Images, i =>
            string.Equals(i.ImageTag, ContainerStackImageBuilder.DotnetImageTag, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ManagedImageStatus.Ready, dotnetImage.Status);
        Assert.False(string.IsNullOrWhiteSpace(dotnetImage.ImageId));
        Assert.False(string.IsNullOrWhiteSpace(dotnetImage.SizeDisplay));
        Assert.NotNull(dotnetImage.CreatedAtUtc);

        foreach (var toolCommand in RequiredCompanionTools)
        {
            var tool = Assert.Single(snapshot.CompanionTools, t =>
                string.Equals(t.Command, toolCommand, StringComparison.OrdinalIgnoreCase));
            Assert.True(tool.IsAvailable, $"Companion tool '{toolCommand}' should be available. Status='{tool.StatusLabel}', Detail='{tool.Detail}'.");
        }

        var arch = ContainerRuntimeDetector.NormalizeArchitecture(snapshot.Runtime.ContainerArchitecture);
        var expectedVolumes = new[]
        {
            $"{ContainerExecutorOptions.PlaywrightVolumePrefix}{arch}",
            $"{ContainerExecutorOptions.AndroidSdkVolumePrefix}{arch}",
            $"{ContainerExecutorOptions.AcpToolsVolumePrefix}{arch}"
        };

        foreach (var expectedVolume in expectedVolumes)
        {
            Assert.Contains(snapshot.Volumes, v =>
                string.Equals(v.VolumeName, expectedVolume, StringComparison.OrdinalIgnoreCase));
        }

        _output.WriteLine(
            $"Snapshot OK: arch={arch}, images={snapshot.Images.Count}, volumes={snapshot.Volumes.Count}, tools={snapshot.CompanionTools.Count}.");
    }

    [Fact]
    public async Task ContainerAcpProvisioner_ProvisionsAgyIntoVolume_AndContainerCanRunAgyWithHostAuth()
    {
        var ctx = await CreateLiveContextAsync();

        var provisionResult = await ctx.AcpProvisioner.EnsureAgyProvisionedAsync(
            ctx.Runtime,
            ctx.UseWsl,
            ctx.Distro,
            ctx.WslExecutable,
            airGappedMode: false);

        Assert.True(provisionResult.Succeeded, provisionResult.DiagnosticMessage ?? "Provisioning agy failed.");
        Assert.False(string.IsNullOrWhiteSpace(provisionResult.Version));

        var probedVersion = await ctx.AcpProvisioner.ProbeAgyVersionAsync(
            ctx.Runtime,
            ctx.UseWsl,
            ctx.Distro,
            ctx.WslExecutable);
        Assert.False(string.IsNullOrWhiteSpace(probedVersion));

        await EnsureManagedImageReadyAsync(ctx, ContainerStackImageBuilder.DotnetImageTag);

        var arch = ContainerRuntimeDetector.NormalizeArchitecture(ctx.Runtime.ContainerArchitecture);
        var acpVolumeName = ctx.AcpProvisioner.GetAcpToolsVolumeName(arch);
        var hostHome = await ResolveHostOrWslHomeDirectoryAsync(ctx);
        var hostGeminiDir = hostHome.TrimEnd('/') + "/.gemini";
        var resolvedUser = ctx.UserIdentityResolver.ResolveUserIdentity(
            ctx.Runtime,
            isRestrictedReadOnly: false,
            ctx.UseWsl,
            ctx.Distro,
            ctx.WslExecutable);

        var containerName = BuildEphemeralContainerName("agy");
        var targetOpts = BuildTargetDockerOptions(ctx);
        var runArgs = new List<string> { "run", "--rm", "--name", containerName };
        if (ctx.Runtime.IsSelinuxEnforcing)
        {
            runArgs.AddRange(["--security-opt", "label=disable"]);
        }

        if (!string.IsNullOrWhiteSpace(resolvedUser))
        {
            runArgs.AddRange(["--user", resolvedUser]);
        }

        runArgs.AddRange([
            "-e", $"HOME={ContainerExecutorOptions.ContainerHomePath}",
            "-v", $"{acpVolumeName}:{ContainerExecutorOptions.HostAgyContainerDirectory}:ro",
            "-v", $"{hostGeminiDir}:{ContainerExecutorOptions.ContainerGeminiConfigPath}:rw",
            ContainerStackImageBuilder.DotnetImageTag,
            "bash", "-c",
            $"set -e; {ContainerExecutorOptions.HostAgyContainerBinaryPath} --version; test -r {AgyOAuthTokenContainerPath}"
        ]);

        try
        {
            var runSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                runArgs,
                timeoutSeconds: ProvisionTimeoutSeconds);
            var runResult = await ctx.Runner.RunAsync(runSpec);
            Assert.True(
                runResult.ExitCode == 0,
                $"Container agy/auth check failed (exit {runResult.ExitCode}): STDOUT='{runResult.StandardOutput}' STDERR='{runResult.StandardError}'.");
        }
        finally
        {
            await RemoveContainerBestEffortAsync(ctx, targetOpts, containerName);
        }

        var catalogService = new AcpHarnessCatalogService(
            ctx.Runner,
            ctx.WslMetadata,
            ctx.RuntimeDetector,
            ctx.AcpProvisioner,
            NullLogger<AcpHarnessCatalogService>.Instance);

        var status = await catalogService.ProbeProviderAsync(KnownAcpCatalogIds.Antigravity, forceRefresh: true);
        Assert.True(status.IsInstalled, $"Expected Antigravity ACP installed. Diagnostic='{status.DiagnosticMessage}'.");
        Assert.True(status.IsAuthenticated, $"Expected Antigravity ACP authenticated. Diagnostic='{status.DiagnosticMessage}'.");

        _output.WriteLine(
            $"ACP OK: provisionedVersion={provisionResult.Version}, probedVersion={probedVersion}, catalogTarget='{status.ExecutionTargetDescription}'.");
    }

    [Fact]
    public async Task ContainerEnvironmentFactory_DotnetV7Container_RunsBaselineToolsCustomEnvRefsAndZeroDrift()
    {
        var ctx = await CreateLiveContextAsync();
        await EnsureManagedImageReadyAsync(ctx, ContainerStackImageBuilder.BaseImageTag);
        await EnsureManagedImageReadyAsync(ctx, ContainerStackImageBuilder.DotnetImageTag);

        var runId = Guid.NewGuid().ToString("N")[..RunIdLength];
        var containerName = $"{EphemeralContainerPrefix}{runId}";
        var targetOpts = BuildTargetDockerOptions(ctx);
        var secretValue = $"ncf-e2e-secret-{Guid.NewGuid():N}";
        var expectedSecretSha256 = ComputeSha256HexLower(secretValue);
        var expectedMarker = $"{ReferenceMarkerPrefix}{runId}";

        var workspaceRootPath = ctx.UseWsl
            ? $"/tmp/{EphemeralDirPrefix}{runId}"
            : Path.Combine(Path.GetTempPath(), $"{EphemeralDirPrefix}{runId}");
        var refDirPath = $"{workspaceRootPath}{RefDirSuffix}";

        NightCodeForgeContainerExecutor? executor = null;
        try
        {
            var (_, clonePath, tmpPath, _) = await CreateEphemeralWorkspaceAndRefAsync(
                ctx,
                workspaceRootPath,
                refDirPath,
                expectedMarker);

            var hostWorkspacePath = ToHostAccessiblePath(ctx, workspaceRootPath);
            var hostClonePath = ToHostAccessiblePath(ctx, clonePath);
            var hostTmpPath = ToHostAccessiblePath(ctx, tmpPath);
            var hostRefDirPath = ToHostAccessiblePath(ctx, refDirPath);
            var virtualRefPath = SandboxMountTable.BuildVirtualReferenceMountPath(ReferenceAlias);

            var refMountEntry = new VirtualMountEntry(
                virtualSubPath: $"{SandboxMountTable.VirtualRefsDirectoryName}/{ReferenceAlias}",
                virtualMountPath: virtualRefPath,
                hostDirectoryPath: hostRefDirPath,
                wslTargetDirectoryPath: refDirPath,
                isReadOnly: true,
                allowWriteInReadOnlyScope: false);

            var mountTable = SandboxMountTable.ForWorkspace(
                hostWorkingDirectory: hostClonePath,
                wslWorkingDirectory: clonePath,
                isReadOnly: false,
                taskId: null,
                hostCloneDirectory: hostClonePath,
                wslCloneDirectory: clonePath,
                hostTmpDirectory: hostTmpPath,
                wslTmpDirectory: tmpPath,
                additionalEntries: [refMountEntry]);

            var customEnvVars = new List<ResolvedSandboxEnvVar>
            {
                new(PlainEnvName, PlainEnvValue, IsSecret: false, FromGlobal: false, Guid.NewGuid()),
                new(SecretEnvName, secretValue, IsSecret: true, FromGlobal: false, Guid.NewGuid())
            };
            var customEnvHash = SandboxCustomizationResolver.ComputeEnvironmentFingerprintSha256(customEnvVars);

            var scope = new SandboxScopeDescriptor(
                scopeKind: SandboxScopeKind.WorkspaceClone,
                executionMode: ExecutionMode.ContainerSandbox,
                securityTier: SandboxSecurityTier.Standard,
                mountTable: mountTable,
                workspaceId: 0,
                taskId: null,
                wslDistribution: ctx.Distro,
                containerImage: ContainerStackImageBuilder.DotnetImageTag,
                containerName: containerName,
                repositoryPath: clonePath,
                ext4MirrorPath: clonePath,
                virtualRootPath: SandboxMountTable.WorkspaceVirtualRoot,
                defaultWorkingDirectory: $"{SandboxMountTable.WorkspaceVirtualRoot}/{CloneSubDirectoryName}",
                hostWorkspacePath: workspaceRootPath,
                canonicalClonePath: clonePath,
                mountHostDotnetTools: true,
                mountAcpHostPaths: true)
            {
                CustomEnvironmentVariables = customEnvVars,
                CustomEnvironmentHash = customEnvHash
            };

            var factory = new ContainerEnvironmentFactory(
                ctx.Runner,
                ctx.ExecutionOptions,
                new ContainerNetworkSafetyConfigurator(
                    ctx.SecurityOptions,
                    new NightCodeForge.Core.Services.Security.MarkdownFetchSafetyService(NullLogger<NightCodeForge.Core.Services.Security.MarkdownFetchSafetyService>.Instance),
                    new NightCodeForge.Core.Services.Security.ContainerEgressSettingsService(
                        Options.Create(new NightCodeForge.Core.Security.ContainerEgressOptions()),
                        new NightCodeForge.Core.Services.Security.EnvoyConfigGenerator(),
                        NullLogger<NightCodeForge.Core.Services.Security.ContainerEgressSettingsService>.Instance),
                    new EnvoyEgressProxyManager(
                        ctx.Runner,
                        new NightCodeForge.Core.Services.Security.EnvoyConfigGenerator(),
                        ctx.RuntimeDetector,
                        new NightCodeForge.Core.Services.Security.EnvoyEgressAuditService(
                            new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance),
                            NullLogger<NightCodeForge.Core.Services.Security.EnvoyEgressAuditService>.Instance),
                        NullLogger<EnvoyEgressProxyManager>.Instance)),
                ctx.PathResolver,
                ctx.RuntimeDetector,
                ctx.StackImageBuilder,
                ctx.ToolchainProvisioner,
                ctx.UserIdentityResolver,
                new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance),
                NullLogger<NightCodeForgeContainerExecutor>.Instance);

            var env = await factory.CreateContainerEnvironmentAsync(scope);
            executor = Assert.IsType<NightCodeForgeContainerExecutor>(env);

            var runArgs = ContainerMountAndDriftBuilder.BuildDockerRunArgs(executor.Options);
            Assert.DoesNotContain(runArgs, arg => arg.Contains(secretValue, StringComparison.Ordinal));
            Assert.Contains(SecretEnvName, runArgs);

            var volumeMountSpecs = new List<string>();
            for (var i = 0; i < runArgs.Count; i++)
            {
                if (runArgs[i] is "-v" or "--volume" && i + 1 < runArgs.Count)
                {
                    var spec = runArgs[++i];
                    volumeMountSpecs.Add(spec);
                    var source = spec.Split(':', 2)[0];
                    Assert.False(
                        source == "~" || source.StartsWith("~/", StringComparison.Ordinal) || source.StartsWith("~\\", StringComparison.Ordinal),
                        $"Unexpected unexpanded tilde bind mount source '{source}' in docker run args.");
                }
            }
            Assert.Contains(volumeMountSpecs, spec =>
                spec.Contains($":{ContainerExecutorOptions.ContainerGeminiConfigPath}", StringComparison.Ordinal));

            var dotnetVersionResult = await executor.ExecuteAsync("dotnet --version", timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.True(dotnetVersionResult.ExitCode == 0, $"dotnet --version failed: STDOUT='{dotnetVersionResult.StandardOutput}' STDERR='{dotnetVersionResult.StandardError}'");
            Assert.StartsWith(ExpectedDotnetMajorPrefix, dotnetVersionResult.StandardOutput.Trim(), StringComparison.Ordinal);

            var dotnetInfoResult = await executor.ExecuteAsync("dotnet --info", timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.True(dotnetInfoResult.ExitCode == 0, $"dotnet --info failed: STDOUT='{dotnetInfoResult.StandardOutput}' STDERR='{dotnetInfoResult.StandardError}'");

            foreach (var tool in RequiredCompanionTools)
            {
                var toolResult = await executor.ExecuteAsync($"{tool} --help", timeoutSeconds: ContainerCommandTimeoutSeconds);
                Assert.True(toolResult.ExitCode == 0, $"Companion tool '{tool} --help' failed (exit {toolResult.ExitCode}): STDOUT='{toolResult.StandardOutput}' STDERR='{toolResult.StandardError}'");
            }

            foreach (var tool in BaselineVersionTools)
            {
                var toolResult = await executor.ExecuteAsync($"{tool} --version", timeoutSeconds: ContainerCommandTimeoutSeconds);
                Assert.True(toolResult.ExitCode == 0, $"Baseline tool '{tool} --version' failed (exit {toolResult.ExitCode}): STDOUT='{toolResult.StandardOutput}' STDERR='{toolResult.StandardError}'");
            }

            var plainEnvResult = await executor.ExecuteAsync($"printf '%s' \"${PlainEnvName}\"", timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.True(plainEnvResult.ExitCode == 0, $"Reading {PlainEnvName} failed: STDOUT='{plainEnvResult.StandardOutput}' STDERR='{plainEnvResult.StandardError}'");
            Assert.Equal(PlainEnvValue, plainEnvResult.StandardOutput.TrimEnd('\r', '\n'));

            var secretCheckResult = await executor.ExecuteAsync(
                $"[ -n \"${{{SecretEnvName}+x}}\" ] && printf '%s' \"${SecretEnvName}\" | sha256sum | awk '{{print $1}}'",
                timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.True(secretCheckResult.ExitCode == 0, $"Checking {SecretEnvName} failed (exit {secretCheckResult.ExitCode}).");
            Assert.Equal(expectedSecretSha256, secretCheckResult.StandardOutput.Trim());

            var refReadResult = await executor.ExecuteAsync(
                $"cat {virtualRefPath}/{ReferenceMarkerFileName}",
                timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.True(refReadResult.ExitCode == 0, $"Reading reference marker failed: STDOUT='{refReadResult.StandardOutput}' STDERR='{refReadResult.StandardError}'");
            Assert.Equal(expectedMarker, refReadResult.StandardOutput.Trim());

            var refWriteResult = await executor.ExecuteAsync(
                $"touch {virtualRefPath}/{ReferenceBlockedFileName}",
                timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.NotEqual(0, refWriteResult.ExitCode);

            var geminiAuthResult = await executor.ExecuteAsync(
                $"test -r {AgyOAuthTokenContainerPath}",
                timeoutSeconds: ContainerCommandTimeoutSeconds);
            Assert.True(
                geminiAuthResult.ExitCode == 0,
                $"Expected '{AgyOAuthTokenContainerPath}' to be readable inside container (exit {geminiAuthResult.ExitCode}): STDOUT='{geminiAuthResult.StandardOutput}' STDERR='{geminiAuthResult.StandardError}'");

            var drift = await ContainerMountAndDriftBuilder.DetectContainerDriftAsync(ctx.Runner, executor.Options);
            Assert.Null(drift);

            _output.WriteLine(
                $"Dotnet container E2E OK: dotnet={dotnetVersionResult.StandardOutput.Trim()}, container={containerName}, drift=null.");
        }
        finally
        {
            if (executor != null)
            {
                try
                {
                    executor.Dispose();
                }
                catch (Exception ex)
                {
                    _output.WriteLine($"Cleanup warning: failed to dispose container executor '{containerName}': {ex.Message}");
                }
            }

            await RemoveContainerBestEffortAsync(ctx, targetOpts, containerName);
            await RemoveEphemeralDirectoriesBestEffortAsync(ctx, workspaceRootPath, refDirPath);
        }
    }

    [Fact]
    public async Task NonDotnetStackV7Image_RunsMdfetchViaMinimalDotnetRuntime()
    {
        var ctx = await CreateLiveContextAsync();
        await EnsureManagedImageReadyAsync(ctx, NonDotnetStackImageTag);

        var containerName = BuildEphemeralContainerName("nondotnet-mdfetch");
        var targetOpts = BuildTargetDockerOptions(ctx);
        var runArgs = new List<string> { "run", "--rm", "--name", containerName };
        if (ctx.Runtime.IsSelinuxEnforcing)
        {
            runArgs.AddRange(["--security-opt", "label=disable"]);
        }

        runArgs.AddRange([
            NonDotnetStackImageTag,
            "bash", "-c",
            $"set -e; test \"$DOTNET_ROOT\" = \"{MinimalDotnetRuntimePath}\"; mdfetch --help"
        ]);

        try
        {
            var runSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                runArgs,
                timeoutSeconds: ContainerCommandTimeoutSeconds);
            var result = await ctx.Runner.RunAsync(runSpec);
            Assert.True(
                result.ExitCode == 0,
                $"mdfetch --help via {MinimalDotnetRuntimePath} failed on {NonDotnetStackImageTag} (exit {result.ExitCode}): STDOUT='{result.StandardOutput}' STDERR='{result.StandardError}'.");

            _output.WriteLine($"Non-.NET stack image mdfetch check OK on {NonDotnetStackImageTag} (DOTNET_ROOT={MinimalDotnetRuntimePath}).");
        }
        finally
        {
            await RemoveContainerBestEffortAsync(ctx, targetOpts, containerName);
        }
    }

    private static async Task<LiveDockerContext> CreateLiveContextAsync()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var defaultExecOptions = Options.Create(new ExecutionEnvironmentProviderOptions());
        var wslMetadata = new WslMetadataService(runner, defaultExecOptions, NullLogger<WslMetadataService>.Instance);
        var useWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var distro = useWsl ? wslMetadata.GetDefaultDistributionName() : null;
        var wslExecutable = ContainerRuntimeDetector.DefaultWslExecutable;

        var executionOptions = Options.Create(new ExecutionEnvironmentProviderOptions
        {
            DefaultWslDistribution = distro,
            WslExecutable = wslExecutable
        });
        var securityValue = new SecurityOptions { AirGappedMode = false };
        var securityOptions = Options.Create(securityValue);
        var securityOptionsMonitor = new StaticOptionsMonitor<SecurityOptions>(securityValue);

        var runtimeDetector = new ContainerRuntimeDetector(runner, executionOptions, NullLogger<ContainerRuntimeDetector>.Instance);
        var runtime = await runtimeDetector.DetectAsync(useWsl, distro, wslExecutable);
        var pathResolver = new WorkspacePathResolver(wslMetadata, executionOptions);
        var stackImageBuilder = new ContainerStackImageBuilder(runner, executionOptions, pathResolver, NullLogger<ContainerStackImageBuilder>.Instance);
        var acpProvisioner = new ContainerAcpProvisioner(runner, stackImageBuilder, executionOptions, NullLogger<ContainerAcpProvisioner>.Instance);
        var androidSdkProvisioner = new ContainerAndroidSdkProvisioner(runner, stackImageBuilder, executionOptions, NullLogger<ContainerAndroidSdkProvisioner>.Instance);
        var toolchainProvisioner = new ContainerToolchainProvisioner(acpProvisioner, androidSdkProvisioner);
        var userIdentityResolver = new HostUserIdentityResolver(runner, NullLogger<HostUserIdentityResolver>.Instance);

        return new LiveDockerContext(
            useWsl,
            distro,
            wslExecutable,
            runtime,
            runner,
            wslMetadata,
            executionOptions,
            securityOptions,
            securityOptionsMonitor,
            runtimeDetector,
            pathResolver,
            stackImageBuilder,
            acpProvisioner,
            androidSdkProvisioner,
            toolchainProvisioner,
            userIdentityResolver);
    }

    private static async Task EnsureManagedImageReadyAsync(LiveDockerContext ctx, string imageTag)
    {
        var spec = ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(imageTag, ctx.Runtime)
            ?? throw new InvalidOperationException($"Image '{imageTag}' is not a recognized managed catalog image.");

        await ctx.StackImageBuilder.EnsureImageReadyAsync(
            spec,
            ctx.UseWsl,
            ctx.Distro,
            ctx.WslExecutable,
            ctx.Runtime.ContainerCliExecutable,
            airGappedMode: false);
    }

    private static ContainerExecutorOptions BuildTargetDockerOptions(LiveDockerContext ctx) => new()
    {
        UseWsl = ctx.UseWsl,
        WslDistribution = ctx.Distro,
        WslExecutable = ctx.WslExecutable,
        ShellExecutable = ctx.Runtime.ContainerCliExecutable
    };

    private static string BuildEphemeralContainerName(string suffix) =>
        $"{EphemeralContainerPrefix}{suffix}-{Guid.NewGuid().ToString("N")[..ContainerSuffixLength]}";

    private static async Task<string> ResolveHostOrWslHomeDirectoryAsync(LiveDockerContext ctx)
    {
        if (!ctx.UseWsl)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                throw new InvalidOperationException("Failed to resolve host user profile directory.");
            }

            return home;
        }

        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(ctx.Distro))
        {
            args.AddRange(["-d", ctx.Distro]);
        }
        args.AddRange(["--exec", "sh", "-c", "printf '%s' \"$HOME\""]);

        var result = await ctx.Runner.RunAsync(new ProcessStartSpec
        {
            FileName = ctx.WslExecutable,
            ArgumentList = args,
            TimeoutSeconds = ShortCliTimeoutSeconds
        });

        var resolved = result.StandardOutput.Trim();
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(resolved))
        {
            throw new InvalidOperationException(
                $"Failed to resolve WSL2 $HOME directory (exit {result.ExitCode}): {result.StandardError}");
        }

        return resolved;
    }

    private static async Task<(string WorkspaceRoot, string CloneDir, string TmpDir, string RefDir)> CreateEphemeralWorkspaceAndRefAsync(
        LiveDockerContext ctx,
        string workspaceRoot,
        string refDir,
        string markerContent)
    {
        if (ctx.UseWsl)
        {
            var cloneDir = $"{workspaceRoot}/{CloneSubDirectoryName}";
            var tmpDir = $"{workspaceRoot}/{TmpSubDirectoryName}";
            var markerPath = $"{refDir}/{ReferenceMarkerFileName}";

            var script =
                $"set -e; mkdir -p {ShellQuoting.QuotePosix(cloneDir)} {ShellQuoting.QuotePosix(tmpDir)} {ShellQuoting.QuotePosix(refDir)}; " +
                $"printf '%s' {ShellQuoting.QuotePosix(markerContent)} > {ShellQuoting.QuotePosix(markerPath)}";

            var args = new List<string>();
            if (!string.IsNullOrWhiteSpace(ctx.Distro))
            {
                args.AddRange(["-d", ctx.Distro]);
            }
            args.AddRange(["--exec", "sh", "-c", script]);

            var result = await ctx.Runner.RunAsync(new ProcessStartSpec
            {
                FileName = ctx.WslExecutable,
                ArgumentList = args,
                TimeoutSeconds = ShortCliTimeoutSeconds
            });

            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to create ephemeral WSL workspace/reference dirs (exit {result.ExitCode}): {result.StandardError}");
            }

            return (workspaceRoot, cloneDir, tmpDir, refDir);
        }

        var localClone = Path.Combine(workspaceRoot, CloneSubDirectoryName);
        var localTmp = Path.Combine(workspaceRoot, TmpSubDirectoryName);

        Directory.CreateDirectory(localClone);
        Directory.CreateDirectory(localTmp);
        Directory.CreateDirectory(refDir);
        await File.WriteAllTextAsync(Path.Combine(refDir, ReferenceMarkerFileName), markerContent, Encoding.UTF8);

        return (workspaceRoot, localClone, localTmp, refDir);
    }

    private static string ToHostAccessiblePath(LiveDockerContext ctx, string path)
    {
        if (!ctx.UseWsl)
        {
            return path;
        }

        var resolved = !string.IsNullOrWhiteSpace(ctx.Distro)
            ? ctx.PathResolver.ToHostPath(path, ctx.Distro)
            : ctx.PathResolver.ToHostPath(path);
        return string.IsNullOrWhiteSpace(resolved) ? path : resolved;
    }

    private async Task RemoveContainerBestEffortAsync(
        LiveDockerContext ctx,
        ContainerExecutorOptions targetOpts,
        string containerName)
    {
        try
        {
            var spec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
                targetOpts,
                ["rm", "-f", containerName],
                timeoutSeconds: ShortCliTimeoutSeconds);
            var result = await ctx.Runner.RunAsync(spec);
            var combined = $"{result.StandardError} {result.StandardOutput}";
            if (result.ExitCode != 0 &&
                !combined.Contains(NoSuchContainerMarker, StringComparison.OrdinalIgnoreCase) &&
                !combined.Contains(NoSuchObjectMarker, StringComparison.OrdinalIgnoreCase))
            {
                _output.WriteLine($"Cleanup warning: docker rm -f {containerName} exited {result.ExitCode}: {combined.Trim()}");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"Cleanup warning: failed to remove ephemeral container '{containerName}': {ex.Message}");
        }
    }

    private async Task RemoveEphemeralDirectoriesBestEffortAsync(
        LiveDockerContext ctx,
        string workspaceRoot,
        string refDir)
    {
        if (ctx.UseWsl)
        {
            try
            {
                var args = new List<string>();
                if (!string.IsNullOrWhiteSpace(ctx.Distro))
                {
                    args.AddRange(["-d", ctx.Distro]);
                }
                args.AddRange([
                    "--exec", "sh", "-c",
                    $"rm -rf {ShellQuoting.QuotePosix(workspaceRoot)} {ShellQuoting.QuotePosix(refDir)}"
                ]);

                var result = await ctx.Runner.RunAsync(new ProcessStartSpec
                {
                    FileName = ctx.WslExecutable,
                    ArgumentList = args,
                    TimeoutSeconds = ShortCliTimeoutSeconds
                });
                if (result.ExitCode != 0)
                {
                    _output.WriteLine(
                        $"Cleanup warning: failed to remove WSL temp dirs '{workspaceRoot}' / '{refDir}' (exit {result.ExitCode}): {result.StandardError}");
                }
            }
            catch (Exception ex)
            {
                _output.WriteLine($"Cleanup warning: exception removing WSL temp dirs '{workspaceRoot}' / '{refDir}': {ex.Message}");
            }

            return;
        }

        foreach (var dir in new[] { workspaceRoot, refDir })
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                _output.WriteLine($"Cleanup warning: failed to delete temp dir '{dir}': {ex.Message}");
            }
        }
    }

    private static string ComputeSha256HexLower(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record LiveDockerContext(
        bool UseWsl,
        string? Distro,
        string WslExecutable,
        ContainerRuntimeCapabilities Runtime,
        SystemProcessRunner Runner,
        WslMetadataService WslMetadata,
        IOptions<ExecutionEnvironmentProviderOptions> ExecutionOptions,
        IOptions<SecurityOptions> SecurityOptions,
        IOptionsMonitor<SecurityOptions> SecurityOptionsMonitor,
        ContainerRuntimeDetector RuntimeDetector,
        WorkspacePathResolver PathResolver,
        ContainerStackImageBuilder StackImageBuilder,
        ContainerAcpProvisioner AcpProvisioner,
        ContainerAndroidSdkProvisioner AndroidSdkProvisioner,
        ContainerToolchainProvisioner ToolchainProvisioner,
        HostUserIdentityResolver UserIdentityResolver);
}
