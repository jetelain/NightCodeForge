using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Cohesive facade grouping container ACP and Android SDK named volume provisioners.
/// </summary>
public sealed class ContainerToolchainProvisioner : IContainerToolchainProvisioner
{
    public ContainerToolchainProvisioner(
        IContainerAcpProvisioner acpProvisioner,
        IContainerAndroidSdkProvisioner androidSdkProvisioner)
    {
        Acp = acpProvisioner ?? throw new ArgumentNullException(nameof(acpProvisioner));
        AndroidSdk = androidSdkProvisioner ?? throw new ArgumentNullException(nameof(androidSdkProvisioner));
    }

    public IContainerAcpProvisioner Acp { get; }

    public IContainerAndroidSdkProvisioner AndroidSdk { get; }
}
