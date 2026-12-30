using System.Runtime.InteropServices;
using NightCodeForge.Benchmark.Cli.Models;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Benchmark.Cli.Verification;

/// <summary>
/// Validates container runtime and managed image readiness before provisioning or executing benchmark
/// instances in <see cref="ExecutionMode.ContainerSandbox"/> mode.
/// </summary>
public sealed class BenchmarkToolchainPreflightValidator : IBenchmarkToolchainPreflightValidator
{
    private const string DefaultWslExecutable = "wsl.exe";

    private readonly IContainerRuntimeDetector _runtimeDetector;
    private readonly IContainerStackImageBuilder _stackImageBuilder;
    private readonly IContainerEnvironmentFactory _containerFactory;
    private readonly IBenchmarkCustomImageBuilder _customImageBuilder;

    public BenchmarkToolchainPreflightValidator(
        IContainerRuntimeDetector runtimeDetector,
        IContainerStackImageBuilder stackImageBuilder,
        IContainerEnvironmentFactory containerFactory,
        IBenchmarkCustomImageBuilder customImageBuilder)
    {
        _runtimeDetector = runtimeDetector ?? throw new ArgumentNullException(nameof(runtimeDetector));
        _stackImageBuilder = stackImageBuilder ?? throw new ArgumentNullException(nameof(stackImageBuilder));
        _containerFactory = containerFactory ?? throw new ArgumentNullException(nameof(containerFactory));
        _customImageBuilder = customImageBuilder ?? throw new ArgumentNullException(nameof(customImageBuilder));
    }

    public async Task<string?> ValidateAsync(
        BenchmarkInstance instance,
        BenchmarkProblemCategory category,
        ExecutionMode executionMode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (executionMode != ExecutionMode.ContainerSandbox)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(instance.CustomContainerImage) &&
            _customImageBuilder.IsManagedBenchmarkImage(instance.CustomContainerImage))
        {
            try
            {
                await _customImageBuilder
                    .EnsureImageAsync(instance.CustomContainerImage, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (BenchmarkException ex)
            {
                return ex.Message;
            }

            return null;
        }

        if (!string.IsNullOrWhiteSpace(instance.CustomContainerImage) &&
            !_stackImageBuilder.IsManagedStackImage(instance.CustomContainerImage))
        {
            return null;
        }

        var useWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var distro = useWsl ? _containerFactory.DefaultWslDistribution : null;

        try
        {
            var runtime = await _runtimeDetector
                .DetectAsync(useWsl, distro, DefaultWslExecutable, cancellationToken)
                .ConfigureAwait(false);

            var normalizedLang = BenchmarkLanguages.Normalize(instance.Language);
            var scope = SandboxScopeDescriptor.ForNightwatch(
                hostNcfLogsPath: null,
                wslNcfLogsPath: null,
                hostSkillsPath: null,
                wslSkillsPath: null,
                executionMode: executionMode,
                securityTier: SandboxSecurityTier.Standard,
                wslDistribution: distro,
                containerImage: instance.CustomContainerImage);

            var resolvedSpec = _stackImageBuilder.ResolveStackImage(scope, runtime);
            if (resolvedSpec.IsBaseImage && !string.IsNullOrWhiteSpace(normalizedLang))
            {
                var mappedStack = CodeStack.NormalizeStack(normalizedLang);
                if (!string.Equals(mappedStack, CodeStack.Universal, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedSpec = resolvedSpec with
                    {
                        ImageTag = $"ncf-agent-{mappedStack}:{ContainerStackImageBuilder.StackImageVersionTag}",
                        Stacks = [mappedStack],
                        IsBaseImage = false
                    };
                }
            }

            await _stackImageBuilder
                .EnsureImageReadyAsync(
                    resolvedSpec,
                    useWsl,
                    distro,
                    DefaultWslExecutable,
                    runtime.ContainerCliExecutable,
                    airGappedMode: false,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DockerUnavailableException or ContainerImageBuildException or InvalidOperationException)
        {
            return $"Pre-flight container toolchain check failed for '{instance.InstanceId}': {ex.Message}";
        }
    }
}
