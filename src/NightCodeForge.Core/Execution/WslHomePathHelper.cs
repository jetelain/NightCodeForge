namespace NightCodeForge.Core.Execution;

/// <summary>
/// Resolves Linux home directories and expands leading tilde (<c>~</c>) paths consistently
/// for both regular WSL2 users (<c>/home/&lt;user&gt;</c>) and <c>root</c> (<c>/root</c>).
/// </summary>
public static class WslHomePathHelper
{
    public const string RootUserName = "root";
    public const string RootHomeDirectory = "/root";

    /// <summary>
    /// Returns the Linux home directory for <paramref name="userName"/>
    /// (<c>/root</c> for <c>root</c>, otherwise <c>/home/&lt;user&gt;</c>).
    /// </summary>
    public static string GetLinuxHomeDirectory(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return "/home/";
        }

        var trimmed = userName.Trim();
        return string.Equals(trimmed, RootUserName, StringComparison.OrdinalIgnoreCase)
            ? RootHomeDirectory
            : $"/home/{trimmed}";
    }

    /// <summary>
    /// Returns the relative WSL UNC home segment for <paramref name="userName"/>
    /// (<c>root</c> for <c>root</c>, otherwise <c>home/&lt;user&gt;</c>).
    /// </summary>
    public static string GetWslUncHomeRelativePath(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return "home/";
        }

        var trimmed = userName.Trim();
        return string.Equals(trimmed, RootUserName, StringComparison.OrdinalIgnoreCase)
            ? RootUserName
            : $"home/{trimmed}";
    }

    /// <summary>
    /// Expands a leading <c>~</c>, <c>~/...</c>, or <c>~\...</c> path using <paramref name="userName"/>.
    /// Non-tilde paths are returned unchanged.
    /// </summary>
    public static string ExpandPosixTilde(string path, string? userName)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            string.IsNullOrWhiteSpace(userName) ||
            (path != "~" && !path.StartsWith("~/", StringComparison.Ordinal) && !path.StartsWith("~\\", StringComparison.Ordinal)))
        {
            return path;
        }

        var homeDir = GetLinuxHomeDirectory(userName);
        if (path.Length == 1)
        {
            return homeDir;
        }

        var rel = path[1..].TrimStart('/', '\\').Replace('\\', '/');
        return string.IsNullOrEmpty(rel) ? homeDir : $"{homeDir}/{rel}";
    }
}
