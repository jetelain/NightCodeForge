using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Tailscale;

namespace NightCodeForge.Infrastructure.Tailscale;

/// <summary><see cref="ITailscaleCliRunner"/> backed by <see cref="IProcessRunner"/> (no shell, argument list).</summary>
public class TailscaleCliRunner : ITailscaleCliRunner
{
    public const string ExecutableName = "tailscale";

    private readonly IProcessRunner _processRunner;

    public TailscaleCliRunner(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task<TailscaleCliResult> RunAsync(
        IReadOnlyList<string> arguments,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var result = await _processRunner.RunAsync(
            new ProcessStartSpec
            {
                FileName = ExecutableName,
                ArgumentList = arguments,
                TimeoutSeconds = timeoutSeconds
            },
            cancellationToken).ConfigureAwait(false);

        return new TailscaleCliResult(result.ExitCode, result.StandardOutput, result.StandardError);
    }
}
