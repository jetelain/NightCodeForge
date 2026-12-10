using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Handoff;

/// <summary>
/// Verifies that the target WSL2 distribution (or local Unix environment) is reachable,
/// has <c>git</c> installed, and can write to <c>~/.nightcodeforge/wks/</c>.
/// </summary>
public sealed class HandoffWslPreflightVerifier : IHandoffWslPreflightVerifier
{
    private const int PreflightTimeoutSeconds = 15;
    private const string WslProbeScript = "command -v git >/dev/null 2>&1 && mkdir -p ~/.nightcodeforge/wks && test -w ~/.nightcodeforge/wks";

    private readonly IWslMetadataService _wslMetadataService;
    private readonly IProcessRunner _processRunner;
    private readonly ILogger<HandoffWslPreflightVerifier> _logger;
    private readonly bool _isWindows;

    [ActivatorUtilitiesConstructor]
    public HandoffWslPreflightVerifier(
        IWslMetadataService wslMetadataService,
        IProcessRunner processRunner,
        ILogger<HandoffWslPreflightVerifier> logger)
        : this(wslMetadataService, processRunner, logger, RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
    {
    }

    internal HandoffWslPreflightVerifier(
        IWslMetadataService wslMetadataService,
        IProcessRunner processRunner,
        ILogger<HandoffWslPreflightVerifier> logger,
        bool isWindows)
    {
        _wslMetadataService = wslMetadataService ?? throw new ArgumentNullException(nameof(wslMetadataService));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _isWindows = isWindows;
    }

    public async Task VerifyWslDistributionAsync(string? distributionName, CancellationToken cancellationToken = default)
    {
        if (!_isWindows)
        {
            await VerifyLocalUnixEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var distro = string.IsNullOrWhiteSpace(distributionName)
            ? _wslMetadataService.GetDefaultDistributionName()
            : distributionName.Trim();

        if (string.IsNullOrWhiteSpace(distro))
        {
            throw new HandoffWslUnavailableException(
                string.Empty,
                "No WSL2 distribution is configured or available on this machine.");
        }

        ProcessExecutionResult result;
        try
        {
            result = await _processRunner.RunAsync(
                new ProcessStartSpec
                {
                    FileName = "wsl.exe",
                    ArgumentList = ["-d", distro, "--exec", "sh", "-c", WslProbeScript],
                    TimeoutSeconds = PreflightTimeoutSeconds
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "WSL2 pre-flight reachability check threw for distribution '{Distro}'.", distro);
            throw new HandoffWslUnavailableException(
                distro,
                $"WSL2 distribution '{distro}' is unreachable or uninitialized: {ex.Message}",
                ex);
        }

        if (result.ExitCode != 0)
        {
            var errDetail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new HandoffWslUnavailableException(
                distro,
                $"WSL2 distribution '{distro}' failed pre-flight verification (git executable and writable ~/.nightcodeforge/wks required; exit code {result.ExitCode}): {errDetail}");
        }
    }

    private async Task VerifyLocalUnixEnvironmentAsync(CancellationToken cancellationToken)
    {
        ProcessExecutionResult gitCheck;
        try
        {
            gitCheck = await _processRunner.RunAsync(
                new ProcessStartSpec
                {
                    FileName = "git",
                    ArgumentList = ["--version"],
                    TimeoutSeconds = PreflightTimeoutSeconds
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new HandoffWslUnavailableException("local", $"Git executable is not available: {ex.Message}", ex);
        }

        if (gitCheck.ExitCode != 0)
        {
            throw new HandoffWslUnavailableException(
                "local",
                $"Git executable check exited with code {gitCheck.ExitCode}: {gitCheck.StandardError}");
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var wksDir = Path.Combine(userProfile, ".nightcodeforge", "wks");
            Directory.CreateDirectory(wksDir);
        }
    }
}
