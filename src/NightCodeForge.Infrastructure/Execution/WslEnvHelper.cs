using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Helper for forwarding Win32 environment variables across <c>wsl.exe</c> via <c>WSLENV</c>.
/// </summary>
internal static class WslEnvHelper
{
    /// <summary>
    /// Merges <paramref name="baseEnvironmentVariables"/> with per-call <paramref name="overrideEnvironmentVariables"/>
    /// without mutating either input dictionary or the host process environment.
    /// Per-call entries take precedence on key collision.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? MergeEnvironmentVariables(
        IReadOnlyDictionary<string, string>? baseEnvironmentVariables,
        IReadOnlyDictionary<string, string>? overrideEnvironmentVariables,
        StringComparer comparer)
    {
        var hasBase = baseEnvironmentVariables is { Count: > 0 };
        var hasOverrides = overrideEnvironmentVariables is { Count: > 0 };
        if (!hasBase && !hasOverrides)
        {
            return null;
        }

        if (!hasBase)
        {
            return overrideEnvironmentVariables;
        }

        if (!hasOverrides)
        {
            return baseEnvironmentVariables;
        }

        var merged = new Dictionary<string, string>(baseEnvironmentVariables!, comparer);
        foreach (var (key, value) in overrideEnvironmentVariables!)
        {
            merged[key] = value;
        }

        return merged;
    }

    /// <summary>
    /// Copies <paramref name="environmentVariables"/> and ensures each non-<c>WSLENV</c> key is
    /// included in <c>WSLENV</c> for Win32-to-WSL forwarding (<c>/u</c>).
    /// </summary>
    public static IReadOnlyDictionary<string, string>? BuildForwardedEnvironment(
        IReadOnlyDictionary<string, string>? environmentVariables,
        string? existingWslEnvOverride = null)
    {
        if (environmentVariables == null || environmentVariables.Count == 0)
        {
            return environmentVariables;
        }

        var env = new Dictionary<string, string>(environmentVariables, StringComparer.Ordinal);
        string? existingWslEnvKey = null;
        string? wslEnv = null;
        foreach (var kvp in env)
        {
            if (string.Equals(kvp.Key, SecurityConstants.WslEnvEnvironmentVariable, StringComparison.OrdinalIgnoreCase))
            {
                existingWslEnvKey = kvp.Key;
                wslEnv = kvp.Value;
                break;
            }
        }

        if (existingWslEnvKey == null)
        {
            wslEnv = existingWslEnvOverride ?? Environment.GetEnvironmentVariable(SecurityConstants.WslEnvEnvironmentVariable);
        }
        else if (!string.Equals(existingWslEnvKey, SecurityConstants.WslEnvEnvironmentVariable, StringComparison.Ordinal))
        {
            env.Remove(existingWslEnvKey);
        }

        var hasKeysToForward = false;
        foreach (var key in env.Keys)
        {
            if (string.IsNullOrWhiteSpace(key) ||
                string.Equals(key, SecurityConstants.WslEnvEnvironmentVariable, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            wslEnv = AppendWslEnvVariable(wslEnv, $"{key}/u");
            hasKeysToForward = true;
        }

        if (hasKeysToForward && !string.IsNullOrWhiteSpace(wslEnv))
        {
            env[SecurityConstants.WslEnvEnvironmentVariable] = wslEnv;
        }

        return env;
    }

    public static string AppendWslEnvVariable(string? existingWslEnv, string entry)
    {
        if (string.IsNullOrWhiteSpace(existingWslEnv))
        {
            return entry;
        }

        var parts = existingWslEnv
            .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var keyPrefix = entry.Split('/')[0];
        var matchIndex = parts.FindIndex(p =>
            string.Equals(p.Split('/')[0], keyPrefix, StringComparison.Ordinal));
        if (matchIndex < 0)
        {
            parts.Add(entry);
        }
        else
        {
            parts[matchIndex] = EnsureWin32ToWslForwarding(parts[matchIndex], keyPrefix);
        }

        return string.Join(':', parts);
    }

    public static string EnsureWin32ToWslForwarding(string existingPart, string keyPrefix)
    {
        var slashIndex = existingPart.IndexOf('/');
        if (slashIndex < 0)
        {
            return existingPart;
        }

        var flagsSegment = existingPart[(slashIndex + 1)..];
        var hasWin32ToWsl = flagsSegment.Contains('u', StringComparison.OrdinalIgnoreCase);
        var hasWslToWin32Only = flagsSegment.Contains('w', StringComparison.OrdinalIgnoreCase);
        if (!hasWslToWin32Only || hasWin32ToWsl)
        {
            return existingPart;
        }

        // Removing 'w' (WSL->Win32 only) makes the variable bidirectional while preserving other flags (e.g. /p, /l).
        var cleanedFlags = string.Join(
            '/',
            flagsSegment
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(segment => new string(segment.Where(c => c is not ('w' or 'W')).ToArray()))
                .Where(segment => segment.Length > 0));

        return string.IsNullOrEmpty(cleanedFlags)
            ? keyPrefix
            : $"{keyPrefix}/{cleanedFlags}";
    }
}
