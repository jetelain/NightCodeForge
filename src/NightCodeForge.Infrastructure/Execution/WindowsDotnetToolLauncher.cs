namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Resolves native Windows <c>%USERPROFILE%\.dotnet\tools</c> executables, <c>PATH</c> environment overrides,
/// and tilde-prefixed host paths for <c>BareHost</c> security runners without shell wrappers.
/// </summary>
internal static class WindowsDotnetToolLauncher
{
    public static string? GetUserDotnetToolsDirectory(string? userProfileOverride = null)
    {
        var userProfile = string.IsNullOrWhiteSpace(userProfileOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userProfileOverride.Trim();

        return string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.Combine(userProfile, ".dotnet", "tools");
    }

    public static string ResolveToolExecutable(
        string toolCommand,
        string? userProfileOverride = null,
        Func<string, bool>? fileExists = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolCommand);

        var trimmedCommand = toolCommand.Trim();
        var toolsDir = GetUserDotnetToolsDirectory(userProfileOverride);
        if (!string.IsNullOrWhiteSpace(toolsDir))
        {
            var exeFileName = trimmedCommand.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? trimmedCommand
                : $"{trimmedCommand}.exe";
            var candidateExe = Path.Combine(toolsDir, exeFileName);
            if ((fileExists ?? File.Exists)(candidateExe))
            {
                return candidateExe;
            }
        }

        return trimmedCommand;
    }

    public static string BuildPrependedPath(string toolsDirectory, string? existingPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolsDirectory);

        var trimmedToolsDir = toolsDirectory.Trim();
        if (string.IsNullOrWhiteSpace(existingPath))
        {
            return trimmedToolsDir;
        }

        var firstSeparator = existingPath.IndexOf(';');
        var firstSegment = (firstSeparator >= 0 ? existingPath[..firstSeparator] : existingPath).Trim();
        var normalizedFirst = firstSegment.Trim('"').TrimEnd('\\', '/');
        var normalizedToolsDir = trimmedToolsDir.TrimEnd('\\', '/');

        if (string.Equals(normalizedFirst, normalizedToolsDir, StringComparison.OrdinalIgnoreCase))
        {
            return existingPath;
        }

        return $"{trimmedToolsDir};{existingPath}";
    }

    public static Dictionary<string, string>? BuildWindowsEnvironmentVariables(
        string? userProfileOverride = null,
        string? existingPathOverride = null)
    {
        var toolsDir = GetUserDotnetToolsDirectory(userProfileOverride);
        if (string.IsNullOrWhiteSpace(toolsDir))
        {
            return null;
        }

        var existingPath = existingPathOverride ?? Environment.GetEnvironmentVariable("PATH");
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = BuildPrependedPath(toolsDir, existingPath)
        };
    }

    public static string? ExpandTildePath(string? path, string? userProfileOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (path == "~" ||
            path.StartsWith("~/", StringComparison.Ordinal) ||
            path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var userProfile = string.IsNullOrWhiteSpace(userProfileOverride)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : userProfileOverride.Trim();

            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                if (path.Length == 1)
                {
                    return userProfile;
                }

                var relative = path[2..].TrimStart('/', '\\');
                return string.IsNullOrEmpty(relative)
                    ? userProfile
                    : Path.Combine(
                        userProfile,
                        relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
            }
        }

        return path;
    }
}
