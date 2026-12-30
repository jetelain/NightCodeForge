namespace NightCodeForge.Core.Interfaces;

/// <summary>
/// Cohesive facade grouping architecture-qualified named container toolchain volume provisioners.
/// </summary>
public interface IContainerToolchainProvisioner
{
    /// <summary>
    /// Provisioner for the <c>ncf-acp-tools-{arch}</c> volume hosting the Linux Antigravity ACP (<c>agy</c>) binary.
    /// </summary>
    IContainerAcpProvisioner Acp { get; }

    /// <summary>
    /// Provisioner for the <c>ncf-android-sdk-{arch}</c> volume hosting Android SDK command-line tools, platforms, and licenses.
    /// </summary>
    IContainerAndroidSdkProvisioner AndroidSdk { get; }
}
