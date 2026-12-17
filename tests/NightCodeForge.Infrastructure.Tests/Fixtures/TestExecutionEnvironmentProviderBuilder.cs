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
    public IHostSdkDiscoveryService SdkDiscoveryService { get; set; } = new Mock<IHostSdkDiscoveryService>().Object;
    public IGitWorkspaceManager GitWorkspaceManager { get; set; } = new Mock<IGitWorkspaceManager>().Object;
    public IHostUserIdentityResolver UserIdentityResolver { get; set; } = new Mock<IHostUserIdentityResolver>().Object;
    public IOperationsTelemetryService TelemetryService { get; set; } = new Mock<IOperationsTelemetryService>().Object;
    public ICompanionToolInstaller CompanionToolInstaller { get; set; } = new Mock<ICompanionToolInstaller>().Object;
    public ILogger<NightCodeForgeContainerExecutor> Logger { get; set; } = NullLogger<NightCodeForgeContainerExecutor>.Instance;
    public ILogger<ExecutionEnvironmentProvider> ProviderLogger { get; set; } = NullLogger<ExecutionEnvironmentProvider>.Instance;
    public bool? IsWindowsOverride { get; set; }

    public IContainerEnvironmentFactory BuildContainerFactory() =>
        new ContainerEnvironmentFactory(
            ProcessRunner,
            Options,
            SecurityOptions,
            PathResolver,
            SdkDiscoveryService,
            UserIdentityResolver,
            TelemetryService,
            CompanionToolInstaller,
            Logger)
        {
            IsWindowsOverride = IsWindowsOverride
        };

    public ExecutionEnvironmentProvider Build()
    {
        var bareHost = BareHost ?? new BareHostExecutionEnvironment(ProcessRunner, PathResolver);
        var containerFactory = BuildContainerFactory();
        return new ExecutionEnvironmentProvider(
            bareHost,
            ProcessRunner,
            GitWorkspaceManager,
            containerFactory,
            WslMetadataService,
            CompanionToolInstaller,
            ProviderLogger);
    }
}
