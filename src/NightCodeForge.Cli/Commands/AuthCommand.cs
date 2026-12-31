using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Server;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Commands;

public sealed class AuthOtpOptions
{
    public string? InstallDir { get; set; }
    public string ReturnUrl { get; set; } = "/";
    public IReadOnlyList<string>? AllowedNetworks { get; set; }
    public int? KeyValidForHours { get; set; }
    public bool NoOpen { get; set; }
    public bool NoStart { get; set; }
    public int? TimeoutSeconds { get; set; }
}

/// <summary>
/// Implements <c>ncf auth otp</c>: mints a single-use 5-minute browser pairing OTP against
/// <c>POST /api/companion/auth/otp</c> and prints or opens the <c>/auth/otp?otp=...</c> URL.
/// </summary>
public sealed class AuthCommand
{
    public const string DefaultKeyNamePrefix = "cli-otp";

    private readonly IProcessLivenessChecker _livenessChecker;
    private readonly IServerHealthClient _healthClient;
    private readonly ServerCommand _serverCommand;
    private readonly ICompanionOtpClient _otpClient;
    private readonly IBrowserLauncher _browserLauncher;
    private readonly Func<string, string?> _getEnv;
    private readonly string? _workingDirectory;
    private readonly Func<string?>? _registryInstallLocationLookup;

    public AuthCommand(
        IProcessLivenessChecker livenessChecker,
        IServerHealthClient healthClient,
        ServerCommand serverCommand,
        ICompanionOtpClient otpClient,
        IBrowserLauncher browserLauncher,
        Func<string, string?> getEnv,
        string? workingDirectory,
        Func<string?>? registryInstallLocationLookup)
    {
        _livenessChecker = livenessChecker ?? throw new ArgumentNullException(nameof(livenessChecker));
        _healthClient = healthClient ?? throw new ArgumentNullException(nameof(healthClient));
        _serverCommand = serverCommand ?? throw new ArgumentNullException(nameof(serverCommand));
        _otpClient = otpClient ?? throw new ArgumentNullException(nameof(otpClient));
        _browserLauncher = browserLauncher ?? throw new ArgumentNullException(nameof(browserLauncher));
        _getEnv = getEnv ?? throw new ArgumentNullException(nameof(getEnv));
        _workingDirectory = workingDirectory;
        _registryInstallLocationLookup = registryInstallLocationLookup;
    }

    public static AuthCommand CreateDefault() => new(
        new SystemProcessLivenessChecker(),
        new HttpServerHealthClient(HttpServerHealthClient.SharedHttpClient),
        ServerCommand.CreateDefault(),
        new HttpCompanionOtpClient(),
        new SystemBrowserLauncher(),
        Environment.GetEnvironmentVariable,
        workingDirectory: null,
        registryInstallLocationLookup: null);

    public async Task<int> ExecuteOtpAsync(
        AuthOtpOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        CliResolvedInstance instance;
        try
        {
            instance = CliInstanceResolver.Resolve(
                options.InstallDir,
                _getEnv,
                _workingDirectory,
                _registryInstallLocationLookup);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or ArgumentException or NotSupportedException or FormatException)
        {
            writeError($"[ncf] Error: {ex.Message}");
            return WebConstants.ExitCodeUsageOrConfigError;
        }

        using (instance)
        {
            var store = new InstanceLifecycleStateStore(instance.LifecycleStateFilePath, _livenessChecker);
            store.IsLiveInstanceRunning(Environment.ProcessId, out var liveState);
            var baseUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, liveState, _getEnv);

            var health = await _healthClient.ProbeHealthAsync(
                baseUrl,
                TimeSpan.FromSeconds(ServerConstants.HealthProbeTimeoutSeconds),
                cancellationToken).ConfigureAwait(false);

            if (!health.IsHealthy)
            {
                if (options.NoStart)
                {
                    writeError(
                        $"[ncf] NightCodeForge server is not running or healthy at {baseUrl}. " +
                        "Start it with 'ncf server start' or omit '--no-start'.");
                    return WebConstants.ExitCodeFailure;
                }

                var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds ?? ServerConstants.DefaultStartTimeoutSeconds);
                var startExit = await _serverCommand.StartAndWaitAsync(
                    instance,
                    timeout,
                    noWait: false,
                    foreground: false,
                    writeError,
                    writeError,
                    cancellationToken).ConfigureAwait(false);

                if (startExit != ServerConstants.ExitCodeSuccess)
                {
                    return startExit;
                }

                store.IsLiveInstanceRunning(Environment.ProcessId, out liveState);
                baseUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, liveState, _getEnv);
            }

            var returnUrl = string.IsNullOrWhiteSpace(options.ReturnUrl) || !options.ReturnUrl.StartsWith('/')
                ? "/"
                : options.ReturnUrl.Trim();

            var otpResult = await _otpClient.TryIssueOtpAsync(
                instance.ConfigDirectory,
                baseUrl,
                new CompanionOtpIssueRequest(
                    ReturnUrl: returnUrl,
                    AllowedNetworks: options.AllowedNetworks,
                    KeyValidForHours: options.KeyValidForHours,
                    KeyNamePrefix: DefaultKeyNamePrefix),
                cancellationToken).ConfigureAwait(false);

            if (!otpResult.IsSuccess || string.IsNullOrWhiteSpace(otpResult.Response?.ExchangePath))
            {
                var reason = !string.IsNullOrWhiteSpace(otpResult.ErrorMessage)
                    ? otpResult.ErrorMessage
                    : $"Ensure '{Path.Combine(instance.ConfigDirectory, "default-key.dat")}' exists and is readable by the current user.";
                writeError($"[ncf] Failed to mint pairing OTP from {baseUrl}. {reason}");
                return WebConstants.ExitCodeFailure;
            }

            var pairingUrl = $"{baseUrl.TrimEnd('/')}{otpResult.Response.ExchangePath}";
            writeLine(pairingUrl);

            if (options.NoOpen)
            {
                return WebConstants.ExitCodeSuccess;
            }

            if (!_browserLauncher.TryOpen(pairingUrl, out var openError))
            {
                writeError($"[ncf] {openError ?? "Failed to open browser."}");
                return WebConstants.ExitCodeFailure;
            }

            return WebConstants.ExitCodeSuccess;
        }
    }
}
