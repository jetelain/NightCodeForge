using System.Globalization;

namespace NightCodeForge.Showcase.Cli.Cli;

/// <summary>
/// Lightweight argument parser for <c>ncf-showcase</c> subcommands.
/// </summary>
public static class ShowcaseCliArgumentParser
{
    public static SnapshotCommandOptions? ParseSnapshotOptions(string[] args, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        var seenFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? sourceDb = null;
        string? outDir = null;
        string? recipePath = null;
        string? attachmentsDir = null;
        string? gatewayUrl = null;
        DateTime? referenceNow = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagSourceDb, seenFlags, out var val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagSourceDb, out sourceDb, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagOutDir, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagOutDir, out outDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagRecipe, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagRecipe, out recipePath, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagAttachmentsDir, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagAttachmentsDir, out attachmentsDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagGatewayUrl, seenFlags, out val, out error))
            {
                if (!TryValidateHttpUrl(val!, ShowcaseCliConstants.FlagGatewayUrl, out gatewayUrl, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagReferenceNow, seenFlags, out val, out error))
            {
                if (!TryParseUtcTimestamp(val!, out var parsedRef))
                {
                    error = $"Invalid ISO-8601 timestamp for {ShowcaseCliConstants.FlagReferenceNow}: '{val}'.";
                    return null;
                }
                referenceNow = parsedRef;
            }
            else if (error != null) return null;
            else
            {
                error = $"Unknown or unexpected argument '{arg}' for '{ShowcaseCliConstants.CommandSnapshot}'.";
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(sourceDb))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagSourceDb}'.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(outDir))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagOutDir}'.";
            return null;
        }

        error = null;
        return new SnapshotCommandOptions(
            SourceDbPath: sourceDb,
            OutputDirectory: outDir,
            RecipePath: recipePath,
            AttachmentsDirectory: attachmentsDir,
            GatewayUrl: gatewayUrl,
            ReferenceNowUtc: referenceNow);
    }

    public static CaptureCommandOptions? ParseCaptureOptions(string[] args, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        var seenFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? bundleDir = null;
        string? outDir = null;
        string? shotsPath = null;
        string? webDll = null;
        string? webProject = null;
        int? port = null;
        bool headed = false;
        int timeoutSeconds = ShowcaseCliConstants.DefaultShotTimeoutSeconds;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagBundle, seenFlags, out var val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagBundle, out bundleDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagOut, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagOut, out outDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagShots, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagShots, out shotsPath, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagWebDll, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagWebDll, out webDll, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagWebProject, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagWebProject, out webProject, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagPort, seenFlags, out val, out error))
            {
                if (!TryParsePort(val!, out var parsedPort, out error)) return null;
                port = parsedPort;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagTimeout, seenFlags, out val, out error))
            {
                if (!TryParseTimeout(val!, out var parsedTimeout, out error)) return null;
                timeoutSeconds = parsedTimeout;
            }
            else if (error != null) return null;
            else if (string.Equals(arg, ShowcaseCliConstants.FlagHeaded, StringComparison.OrdinalIgnoreCase))
            {
                if (!seenFlags.Add(ShowcaseCliConstants.FlagHeaded))
                {
                    error = $"Duplicate option '{ShowcaseCliConstants.FlagHeaded}'.";
                    return null;
                }
                headed = true;
            }
            else
            {
                error = $"Unknown or unexpected argument '{arg}' for '{ShowcaseCliConstants.CommandCapture}'.";
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(bundleDir))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagBundle}'.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(outDir))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagOut}'.";
            return null;
        }

        error = null;
        return new CaptureCommandOptions(
            BundleDirectory: bundleDir,
            OutputDirectory: outDir,
            ShotsManifestPath: shotsPath,
            WebDllPath: webDll,
            WebProjectPath: webProject,
            Port: port,
            Headed: headed,
            TimeoutSeconds: timeoutSeconds);
    }

    public static ServeCommandOptions? ParseServeOptions(string[] args, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        var seenFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? bundleDir = null;
        string? webDll = null;
        string? webProject = null;
        int? port = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagBundle, seenFlags, out var val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagBundle, out bundleDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagWebDll, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagWebDll, out webDll, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagWebProject, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagWebProject, out webProject, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagPort, seenFlags, out val, out error))
            {
                if (!TryParsePort(val!, out var parsedPort, out error)) return null;
                port = parsedPort;
            }
            else if (error != null) return null;
            else
            {
                error = $"Unknown or unexpected argument '{arg}' for '{ShowcaseCliConstants.CommandServe}'.";
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(bundleDir))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagBundle}'.";
            return null;
        }

        error = null;
        return new ServeCommandOptions(
            BundleDirectory: bundleDir,
            WebDllPath: webDll,
            WebProjectPath: webProject,
            Port: port);
    }

    public static RunCommandOptions? ParseRunOptions(string[] args, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);

        var seenFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? sourceDb = null;
        string? outDir = null;
        string? recipePath = null;
        string? attachmentsDir = null;
        string? gatewayUrl = null;
        DateTime? referenceNow = null;
        string? bundleDir = null;
        string? shotsPath = null;
        string? webDll = null;
        string? webProject = null;
        int? port = null;
        bool headed = false;
        bool keepBundle = false;
        int timeoutSeconds = ShowcaseCliConstants.DefaultShotTimeoutSeconds;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagSourceDb, seenFlags, out var val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagSourceDb, out sourceDb, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagOut, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagOut, out outDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagRecipe, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagRecipe, out recipePath, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagAttachmentsDir, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagAttachmentsDir, out attachmentsDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagGatewayUrl, seenFlags, out val, out error))
            {
                if (!TryValidateHttpUrl(val!, ShowcaseCliConstants.FlagGatewayUrl, out gatewayUrl, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagReferenceNow, seenFlags, out val, out error))
            {
                if (!TryParseUtcTimestamp(val!, out var parsedRef))
                {
                    error = $"Invalid ISO-8601 timestamp for {ShowcaseCliConstants.FlagReferenceNow}: '{val}'.";
                    return null;
                }
                referenceNow = parsedRef;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagBundle, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagBundle, out bundleDir, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagShots, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagShots, out shotsPath, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagWebDll, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagWebDll, out webDll, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagWebProject, seenFlags, out val, out error))
            {
                if (!TryNormalizePath(val!, ShowcaseCliConstants.FlagWebProject, out webProject, out error)) return null;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagPort, seenFlags, out val, out error))
            {
                if (!TryParsePort(val!, out var parsedPort, out error)) return null;
                port = parsedPort;
            }
            else if (error != null) return null;
            else if (TryReadUniqueValue(args, ref i, ShowcaseCliConstants.FlagTimeout, seenFlags, out val, out error))
            {
                if (!TryParseTimeout(val!, out var parsedTimeout, out error)) return null;
                timeoutSeconds = parsedTimeout;
            }
            else if (error != null) return null;
            else if (string.Equals(arg, ShowcaseCliConstants.FlagHeaded, StringComparison.OrdinalIgnoreCase))
            {
                if (!seenFlags.Add(ShowcaseCliConstants.FlagHeaded))
                {
                    error = $"Duplicate option '{ShowcaseCliConstants.FlagHeaded}'.";
                    return null;
                }
                headed = true;
            }
            else if (string.Equals(arg, ShowcaseCliConstants.FlagKeepBundle, StringComparison.OrdinalIgnoreCase))
            {
                if (!seenFlags.Add(ShowcaseCliConstants.FlagKeepBundle))
                {
                    error = $"Duplicate option '{ShowcaseCliConstants.FlagKeepBundle}'.";
                    return null;
                }
                keepBundle = true;
            }
            else
            {
                error = $"Unknown or unexpected argument '{arg}' for '{ShowcaseCliConstants.CommandRun}'.";
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(sourceDb))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagSourceDb}'.";
            return null;
        }

        if (string.IsNullOrWhiteSpace(outDir))
        {
            error = $"Missing required option '{ShowcaseCliConstants.FlagOut}'.";
            return null;
        }

        error = null;
        return new RunCommandOptions(
            SourceDbPath: sourceDb,
            OutputDirectory: outDir,
            RecipePath: recipePath,
            AttachmentsDirectory: attachmentsDir,
            GatewayUrl: gatewayUrl,
            ReferenceNowUtc: referenceNow,
            BundleDirectory: bundleDir,
            ShotsManifestPath: shotsPath,
            WebDllPath: webDll,
            WebProjectPath: webProject,
            Port: port,
            Headed: headed,
            TimeoutSeconds: timeoutSeconds,
            KeepBundle: keepBundle || !string.IsNullOrWhiteSpace(bundleDir));
    }

    private static bool TryReadUniqueValue(
        string[] args,
        ref int index,
        string flagName,
        HashSet<string> seenFlags,
        out string? value,
        out string? error)
    {
        var current = args[index];
        if (string.Equals(current, flagName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = null;
                error = $"Option '{flagName}' requires a value.";
                return false;
            }

            if (!seenFlags.Add(flagName))
            {
                value = null;
                error = $"Duplicate option '{flagName}'.";
                return false;
            }

            value = args[++index];
            error = null;
            return true;
        }

        var prefix = flagName + "=";
        if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var raw = current[prefix.Length..];
            if (string.IsNullOrWhiteSpace(raw))
            {
                value = null;
                error = $"Option '{flagName}' requires a non-empty value.";
                return false;
            }

            if (!seenFlags.Add(flagName))
            {
                value = null;
                error = $"Duplicate option '{flagName}'.";
                return false;
            }

            value = raw;
            error = null;
            return true;
        }

        value = null;
        error = null;
        return false;
    }

    private static bool TryNormalizePath(string raw, string flagName, out string? normalized, out string? error)
    {
        try
        {
            normalized = Path.GetFullPath(raw.Trim());
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalized = null;
            error = $"Invalid path for {flagName} ('{raw}'): {ex.Message}";
            return false;
        }
    }

    private static bool TryValidateHttpUrl(string raw, string flagName, out string? normalized, out string? error)
    {
        var trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            normalized = null;
            error = $"Invalid URL for {flagName}: '{raw}' (expected absolute http:// or https:// URL).";
            return false;
        }

        normalized = trimmed;
        error = null;
        return true;
    }

    private static bool TryParsePort(string raw, out int port, out string? error)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
            port < ShowcaseCliConstants.MinPort ||
            port > ShowcaseCliConstants.MaxPort)
        {
            error = $"Invalid port for {ShowcaseCliConstants.FlagPort}: '{raw}' (expected {ShowcaseCliConstants.MinPort}..{ShowcaseCliConstants.MaxPort}).";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseTimeout(string raw, out int timeoutSeconds, out string? error)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out timeoutSeconds) ||
            timeoutSeconds < ShowcaseCliConstants.MinShotTimeoutSeconds ||
            timeoutSeconds > ShowcaseCliConstants.MaxShotTimeoutSeconds)
        {
            error = $"Invalid timeout for {ShowcaseCliConstants.FlagTimeout}: '{raw}' (expected {ShowcaseCliConstants.MinShotTimeoutSeconds}..{ShowcaseCliConstants.MaxShotTimeoutSeconds} seconds).";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseUtcTimestamp(string raw, out DateTime utcDateTime)
    {
        if (DateTimeOffset.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            utcDateTime = parsed.UtcDateTime;
            return true;
        }

        utcDateTime = default;
        return false;
    }
}
