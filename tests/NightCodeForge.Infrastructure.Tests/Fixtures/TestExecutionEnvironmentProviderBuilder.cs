using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Fixtures;

public class TestExecutionEnvironmentProviderBuilder
{
    public IWslMetadataService WslMetadataService { get; set; } = new Mock<IWslMetadataService>().Object;
    public IProcessRunner ProcessRunner { get; set; } = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
    public IWorkspacePathResolver PathResolver { get; set; } = new WorkspacePathResolver(
        new Mock<IWslMetadataService>().Object,
        Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions()));
    public BareHostExecutionEnvironment? BareHost { get; set; }
    public IOptions<ExecutionEnvironmentProviderOptions> Options { get; set; } = Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions());
    public IOptions<SecurityOptions> SecurityOptions { get; set; } = Microsoft.Extensions.Options.Options.Create(new SecurityOptions());
    public IContainerRuntimeDetector RuntimeDetector { get; set; } = CreateDefaultRuntimeDetector();
    public IContainerStackImageBuilder StackImageBuilder { get; set; } = CreateDefaultStackImageBuilder();
    public IContainerAcpProvisioner AcpProvisioner { get; set; } = CreateDefaultAcpProvisioner();
    public IContainerAndroidSdkProvisioner AndroidSdkProvisioner { get; set; } = CreateDefaultAndroidSdkProvisioner();
    public IContainerToolchainProvisioner? ToolchainProvisioner { get; set; }
    public IGitWorkspaceManager GitWorkspaceManager { get; set; } = new Mock<IGitWorkspaceManager>().Object;
    public IHostUserIdentityResolver UserIdentityResolver { get; set; } = CreateDefaultIdentityResolver();
    public IOperationsTelemetryService TelemetryService { get; set; } = new Mock<IOperationsTelemetryService>().Object;
    public ICompanionToolInstaller CompanionToolInstaller { get; set; } = new Mock<ICompanionToolInstaller>().Object;
    public IServiceScopeFactory? ServiceScopeFactory { get; set; }
    public ISandboxCustomizationResolver? SandboxCustomizationResolver { get; set; }
    public ILogger<NightCodeForgeContainerExecutor> Logger { get; set; } = NullLogger<NightCodeForgeContainerExecutor>.Instance;
    public ILogger<ExecutionEnvironmentProvider> ProviderLogger { get; set; } = NullLogger<ExecutionEnvironmentProvider>.Instance;
    public bool? IsWindowsOverride { get; set; }

    public static IServiceScopeFactory CreateScopeFactory(ISandboxCustomizationResolver resolver)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => resolver);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    public static IServiceScopeFactory CreateNoOpScopeFactory() =>
        CreateScopeFactory(NoOpSandboxCustomizationResolver.Instance);

    public static IContainerRuntimeDetector CreateDefaultRuntimeDetector()
    {
        var mock = new Mock<IContainerRuntimeDetector>();
        mock.Setup(d => d.DetectAsync(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false));
        mock.Setup(d => d.Detect(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(new ContainerRuntimeCapabilities(
                ContainerRuntimeFlavor.DockerRootfulLinux,
                "docker",
                "amd64",
                IsRootless: false,
                IsSelinuxEnforcing: false));
        return mock.Object;
    }

    public static IContainerStackImageBuilder CreateDefaultStackImageBuilder()
    {
        var mock = new Mock<IContainerStackImageBuilder>();
        mock.Setup(b => b.IsManagedStackImage(It.IsAny<string?>()))
            .Returns<string?>(img => ContainerMountAndDriftBuilder.IsManagedBaseImage(img));
        mock.Setup(b => b.ResolveStackImage(It.IsAny<SandboxScopeDescriptor>(), It.IsAny<ContainerRuntimeCapabilities>()))
            .Returns(new ContainerStackImageSpec(
                ContainerStackImageBuilder.BaseImageTag,
                [],
                new Dictionary<string, string>(),
                [],
                false,
                false,
                null,
                "amd64",
                null,
                true,
                [],
                new Dictionary<string, string>()));
        mock.Setup(b => b.EnsureImageReadyAsync(It.IsAny<ContainerStackImageSpec>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return mock.Object;
    }

    public static IContainerAcpProvisioner CreateDefaultAcpProvisioner()
    {
        var mock = new Mock<IContainerAcpProvisioner>();
        mock.Setup(p => p.GetAcpToolsVolumeName(It.IsAny<string>()))
            .Returns<string>(arch => $"ncf-acp-tools-{arch}");
        return mock.Object;
    }

    public static IContainerAndroidSdkProvisioner CreateDefaultAndroidSdkProvisioner()
    {
        var mock = new Mock<IContainerAndroidSdkProvisioner>();
        mock.Setup(p => p.GetAndroidSdkVolumeName(It.IsAny<string>()))
            .Returns<string>(arch => $"ncf-android-sdk-{arch}");
        mock.Setup(p => p.ProbeAndroidSdkAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerAndroidSdkStatus(false, false, false, false, [], null));
        mock.Setup(p => p.EnsureAndroidSdkProvisionedAsync(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ContainerRuntimeCapabilities rt, bool _, string? _, string? _, string? _, IReadOnlyList<string>? apis, string? _, bool _, CancellationToken _) =>
                new ContainerAndroidSdkProvisionResult(true, $"ncf-android-sdk-{rt.ContainerArchitecture}", rt.ContainerArchitecture, new ContainerAndroidSdkStatus(true, true, true, true, apis ?? ["android-36"], null), null));
        return mock.Object;
    }

    public static IContainerToolchainProvisioner CreateDefaultToolchainProvisioner() =>
        new ContainerToolchainProvisioner(CreateDefaultAcpProvisioner(), CreateDefaultAndroidSdkProvisioner());

    private static IHostUserIdentityResolver CreateDefaultIdentityResolver()
    {
        var mock = new Mock<IHostUserIdentityResolver>();
        mock.Setup(r => r.ResolveUserIdentity(It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns("1000:1000");
        mock.Setup(r => r.ResolveUserIdentity(It.IsAny<ContainerRuntimeCapabilities>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns<ContainerRuntimeCapabilities, bool, bool, string?, string?>((rt, ro, _, _, _) =>
                !ro && rt.RuntimeFlavor == ContainerRuntimeFlavor.DockerRootlessLinux ? null : "1000:1000");
        return mock.Object;
    }

    public static IContainerNetworkSafetyConfigurator CreateNetworkSafetyConfigurator(
        IOptions<SecurityOptions> securityOptions,
        ContainerEgressOptions? egressOptions = null,
        IEnvoyEgressProxyManager? egressProxyManager = null)
    {
        var mock = new Mock<IContainerNetworkSafetyConfigurator>();
        mock.SetupGet(n => n.SecurityOptions).Returns(securityOptions.Value);
        mock.SetupGet(n => n.EgressOptions).Returns(egressOptions ?? new ContainerEgressOptions());
        mock.SetupGet(n => n.EnvoyEgressProxyManager).Returns(egressProxyManager ?? Mock.Of<IEnvoyEgressProxyManager>());
        mock.Setup(n => n.EnsureMdfetchSafetyConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(("/tmp/mdfetch-safety.json", "test-sha256"));
        return mock.Object;
    }

    public IContainerEnvironmentFactory BuildContainerFactory() =>
        new ContainerEnvironmentFactory(
            ProcessRunner,
            Options,
            CreateNetworkSafetyConfigurator(SecurityOptions),
            PathResolver,
            RuntimeDetector,
            StackImageBuilder,
            ToolchainProvisioner ?? new ContainerToolchainProvisioner(AcpProvisioner, AndroidSdkProvisioner),
            UserIdentityResolver,
            TelemetryService,
            Logger)
        {
            IsWindowsOverride = IsWindowsOverride
        };

    public ExecutionEnvironmentProvider Build()
    {
        var bareHost = BareHost ?? new BareHostExecutionEnvironment(ProcessRunner, PathResolver);
        var containerFactory = BuildContainerFactory();
        var scopeFactory = ServiceScopeFactory ??
            (SandboxCustomizationResolver != null
                ? CreateScopeFactory(SandboxCustomizationResolver)
                : CreateNoOpScopeFactory());
        return new ExecutionEnvironmentProvider(
            bareHost,
            ProcessRunner,
            GitWorkspaceManager,
            containerFactory,
            WslMetadataService,
            CompanionToolInstaller,
            scopeFactory,
            ProviderLogger);
    }
}
