using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Server;
using NightCodeForge.Cli.Web;
using NightCodeForge.Core.Lifecycle;
using NightCodeForge.Infrastructure.Lifecycle;

namespace NightCodeForge.Cli.Commands;

/// <summary>
/// Implements <c>ncf web [page]</c> (aliases <c>ui</c>, <c>open</c>) with context-aware
/// repository workspace deep-linking, optional auto-start, and WSL2-safe browser launch.
/// </summary>
public sealed class WebCommand
{
    private readonly IProcessLivenessChecker _livenessChecker;
    private readonly IServerHealthClient _healthClient;
    private readonly ServerCommand _serverCommand;
    private readonly IBrowserLauncher _browserLauncher;
    private readonly ICompanionOtpClient _otpClient;
    private readonly Func<string, string?> _getEnv;
    private readonly string? _workingDirectory;
    private readonly Func<string?>? _registryInstallLocationLookup;

    public WebCommand(
        IProcessLivenessChecker livenessChecker,
        IServerHealthClient healthClient,
        ServerCommand serverCommand,
        IBrowserLauncher browserLauncher,
        Func<string, string?> getEnv,
        string? workingDirectory,
        Func<string?>? registryInstallLocationLookup)
        : this(
            livenessChecker,
            healthClient,
            serverCommand,
            browserLauncher,
            new HttpCompanionOtpClient(),
            getEnv,
            workingDirectory,
            registryInstallLocationLookup)
    {
    }

    public WebCommand(
        IProcessLivenessChecker livenessChecker,
        IServerHealthClient healthClient,
        ServerCommand serverCommand,
        IBrowserLauncher browserLauncher,
        ICompanionOtpClient otpClient,
        Func<string, string?> getEnv,
        string? workingDirectory,
        Func<string?>? registryInstallLocationLookup)
    {
        _livenessChecker = livenessChecker ?? throw new ArgumentNullException(nameof(livenessChecker));
        _healthClient = healthClient ?? throw new ArgumentNullException(nameof(healthClient));
        _serverCommand = serverCommand ?? throw new ArgumentNullException(nameof(serverCommand));
        _browserLauncher = browserLauncher ?? throw new ArgumentNullException(nameof(browserLauncher));
        _otpClient = otpClient ?? throw new ArgumentNullException(nameof(otpClient));
        _getEnv = getEnv ?? throw new ArgumentNullException(nameof(getEnv));
        _workingDirectory = workingDirectory;
        _registryInstallLocationLookup = registryInstallLocationLookup;
    }

    public static WebCommand CreateDefault() => new(
        new SystemProcessLivenessChecker(),
        new HttpServerHealthClient(HttpServerHealthClient.SharedHttpClient),
        ServerCommand.CreateDefault(),
        new SystemBrowserLauncher(),
        Environment.GetEnvironmentVariable,
        workingDirectory: null,
        registryInstallLocationLookup: null);

    public async Task<int> ExecuteAsync(
        WebOptions options,
        Action<string> writeLine,
        Action<string> writeError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writeLine);
        ArgumentNullException.ThrowIfNull(writeError);

        if (!WebPageCatalog.TryResolve(options.Page, out var pageTarget))
        {
            writeError(
                $"[ncf] Unknown page '{options.Page}'. Supported pages: {string.Join(", ", WebPageCatalog.SupportedPageNames)}.");
            return WebConstants.ExitCodeUsageOrConfigError;
        }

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
                // Keep stdout strictly clean for the resolved URL (especially with --print-url / --no-open).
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

            int? workspaceId = null;
            if (!options.Root && !pageTarget.IsGlobalOnly)
            {
                var cwd = string.IsNullOrWhiteSpace(_workingDirectory)
                    ? Directory.GetCurrentDirectory()
                    : _workingDirectory;
                workspaceId = WorkspaceContextDetector.TryDetectWorkspaceId(instance, cwd);
            }

            var routePath = WebPageCatalog.BuildRoutePath(pageTarget, workspaceId);
            var finalUrl = $"{baseUrl}{routePath}";
            try
            {
                SystemBrowserLauncher.ValidateHttpOrHttpsUrl(finalUrl);
            }
            catch (ArgumentException ex)
            {
                writeError($"[ncf] {ex.Message}");
                return WebConstants.ExitCodeFailure;
            }

            if (options.NoOpen)
            {
                writeLine(finalUrl);
                return WebConstants.ExitCodeSuccess;
            }

            var launchUrl = finalUrl;
            var otpResult = await _otpClient.TryIssueOtpAsync(
                instance.ConfigDirectory,
                baseUrl,
                new CompanionOtpIssueRequest(
                    ReturnUrl: routePath,
                    AllowedNetworks: null,
                    KeyValidForHours: null,
                    KeyNamePrefix: "cli-ui"),
                cancellationToken).ConfigureAwait(false);

            if (otpResult.IsSuccess && !string.IsNullOrWhiteSpace(otpResult.Response?.ExchangePath) && otpResult.Response.ExchangePath.StartsWith('/'))
            {
                launchUrl = $"{baseUrl.TrimEnd('/')}{otpResult.Response.ExchangePath}";
            }
            else if (otpResult.StatusCode.HasValue && !string.IsNullOrWhiteSpace(otpResult.ErrorMessage))
            {
                writeError($"[ncf] Warning: Could not mint pairing OTP ({otpResult.ErrorMessage}); opening plain URL.");
            }

            writeLine(finalUrl);

            if (!_browserLauncher.TryOpen(launchUrl, out var openError))
            {
                writeError($"[ncf] {openError ?? "Failed to open browser."}");
                return WebConstants.ExitCodeFailure;
            }

            return WebConstants.ExitCodeSuccess;
        }
    }
}
