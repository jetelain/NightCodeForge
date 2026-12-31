using NightCodeForge.Cli.Common;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Cli.ControlPlane;

/// <summary>
/// Result of resolving the target base URL and API key for a control-plane HTTP call.
/// </summary>
public sealed record ResolvedControlPlaneTarget(
    bool Success,
    string? BaseUrl,
    string? ApiKey,
    string? CredentialSource,
    int ExitCode,
    string? ErrorMessage);

/// <summary>
/// Resolves target URL and API key credentials following strict loopback safety and precedence:
/// <c>--api-key-file</c> → <c>--api-key-stdin</c> → <c>NCF_API_KEY</c> → loopback-only <c>default-key.dat</c>.
/// Never loads or sends <c>default-key.dat</c> to a non-loopback host.
/// </summary>
public static class ControlPlaneCredentialResolver
{
    public const string ApiKeyEnvironmentVariable = "NCF_API_KEY";
    public const string DefaultKeyFileName = "default-key.dat";

    public static ResolvedControlPlaneTarget Resolve(
        ControlPlaneConnectionOptions options,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string?>? readStdin = null,
        Func<string, string?>? readDefaultKey = null,
        string? currentDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var envLookup = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var stdinReader = readStdin ?? (() => Console.In.ReadToEnd());
        var defaultKeyReader = readDefaultKey ?? ReadDefaultKeyFromInstallDir;

        if (options.ApiKeyStdin && !string.IsNullOrWhiteSpace(options.ApiKeyFile))
        {
            return Fail(ControlPlaneExitCodes.UsageError, "Cannot combine '--api-key-file' with '--api-key-stdin'.");
        }

        string? baseUrl;
        string? installRootForKey = null;

        if (!string.IsNullOrWhiteSpace(options.Url))
        {
            if (!CliInstanceResolver.TryNormalizeHttpUrl(options.Url, out baseUrl) || baseUrl is null)
            {
                return Fail(ControlPlaneExitCodes.UsageError, $"Invalid --url value '{options.Url}'. Expected an absolute http:// or https:// URL.");
            }

            if (!string.IsNullOrWhiteSpace(options.InstallDir))
            {
                installRootForKey = options.InstallDir;
            }
        }
        else
        {
            try
            {
                using var instance = CliInstanceResolver.Resolve(options.InstallDir, envLookup, currentDirectory);
                installRootForKey = instance.InstallRoot;
                CliInstanceResolver.IsLiveWebInstanceRunning(instance, out var liveState);
                baseUrl = CliInstanceResolver.ResolveWebBaseUrl(instance, liveState, envLookup);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or InvalidOperationException)
            {
                return Fail(ControlPlaneExitCodes.RuntimeError, ex.Message);
            }
        }

        var isLoopback = CliInstanceResolver.IsExplicitLoopbackUri(baseUrl);
        if (!isLoopback &&
            Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !options.AllowInsecureHttp)
        {
            return Fail(
                ControlPlaneExitCodes.UsageError,
                $"Refusing to send API credentials over plaintext HTTP to non-loopback host '{baseUrl}'. " +
                "Use https:// or pass '--allow-insecure-http' explicitly.");
        }

        // Strict precedence: --api-key-file -> --api-key-stdin -> NCF_API_KEY -> loopback-only default-key.dat
        if (!string.IsNullOrWhiteSpace(options.ApiKeyFile))
        {
            var fullPath = Path.GetFullPath(options.ApiKeyFile.Trim());
            if (!File.Exists(fullPath))
            {
                return Fail(ControlPlaneExitCodes.UsageError, $"API key file '{fullPath}' does not exist.");
            }

            string keyFromFile;
            try
            {
                keyFromFile = File.ReadAllText(fullPath).Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(ControlPlaneExitCodes.RuntimeError, $"Failed to read API key file '{fullPath}': {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(keyFromFile))
            {
                return Fail(ControlPlaneExitCodes.UsageError, $"API key file '{fullPath}' is empty.");
            }

            return Ok(baseUrl, keyFromFile, "api-key-file");
        }

        if (options.ApiKeyStdin)
        {
            var keyFromStdin = stdinReader()?.Trim();
            if (string.IsNullOrWhiteSpace(keyFromStdin))
            {
                return Fail(ControlPlaneExitCodes.UsageError, "No API key received on standard input for '--api-key-stdin'.");
            }

            return Ok(baseUrl, keyFromStdin, "api-key-stdin");
        }

        var envKey = envLookup(ApiKeyEnvironmentVariable)?.Trim();
        if (!string.IsNullOrWhiteSpace(envKey))
        {
            return Ok(baseUrl, envKey, ApiKeyEnvironmentVariable);
        }

        if (!isLoopback)
        {
            return Fail(
                ControlPlaneExitCodes.UsageError,
                $"Refusing to load local '{DefaultKeyFileName}' for non-loopback URL '{baseUrl}'. " +
                $"Provide explicit credentials via '--api-key-file', '--api-key-stdin', or {ApiKeyEnvironmentVariable}.");
        }

        // Loopback-only default-key.dat fallback
        var lookupDir = installRootForKey;
        if (string.IsNullOrWhiteSpace(lookupDir))
        {
            try
            {
                using var instance = CliInstanceResolver.Resolve(explicitInstallDir: null, envLookup, currentDirectory);
                lookupDir = instance.InstallRoot;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or InvalidOperationException)
            {
                // Justification: When --url targets loopback explicitly without a discoverable install root,
                // report the actionable missing-key error below instead of failing with a path error.
                _ = ex;
                lookupDir = null;
            }
        }

        var defaultKey = !string.IsNullOrWhiteSpace(lookupDir)
            ? defaultKeyReader(lookupDir)
            : null;

        if (string.IsNullOrWhiteSpace(defaultKey))
        {
            return Fail(
                ControlPlaneExitCodes.RuntimeError,
                $"Could not find an API key for loopback server '{baseUrl}'. " +
                $"Start the server once to generate '{DefaultKeyFileName}', or supply '--api-key-file', '--api-key-stdin', or {ApiKeyEnvironmentVariable}.");
        }

        return Ok(baseUrl, defaultKey.Trim(), DefaultKeyFileName);
    }

    private static string? ReadDefaultKeyFromInstallDir(string installDirectory)
    {
        var trimmedDir = installDirectory.Trim();
        // Scope DefaultKeyReader strictly to the resolved install directory so an explicit --install-dir
        // missing default-key.dat never silently falls back to another installation's platform default path.
        var reader = new DefaultKeyReader([
            Path.Combine(trimmedDir, "config", DefaultKeyFileName),
            Path.Combine(trimmedDir, DefaultKeyFileName)
        ]);

        return reader.ReadDefaultKey();
    }

    private static ResolvedControlPlaneTarget Ok(string baseUrl, string apiKey, string source) =>
        new(true, baseUrl.TrimEnd('/'), apiKey, source, ControlPlaneExitCodes.Success, null);

    private static ResolvedControlPlaneTarget Fail(int exitCode, string message) =>
        new(false, null, null, null, exitCode, message);
}
