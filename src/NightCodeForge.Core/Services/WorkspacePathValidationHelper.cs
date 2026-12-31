using System.Runtime.InteropServices;

namespace NightCodeForge.Core.Services;

/// <summary>
/// Canonicalizes and validates host repository directory paths for workspace probing and registration.
/// Rejects empty, relative, root drive/filesystem, and malformed paths.
/// </summary>
public static class WorkspacePathValidationHelper
{
    public static string CanonicalizeAndValidateHostPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Repository path is required.", nameof(rawPath));
        }

        var trimmed = rawPath.Trim();

        if (!IsStrictlyRootedHostPath(trimmed))
        {
            throw new ArgumentException(
                $"Repository path '{trimmed}' must be an absolute path.",
                nameof(rawPath));
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException(
                $"Repository path '{trimmed}' is malformed: {ex.Message}",
                nameof(rawPath),
                ex);
        }

        var normalized = Path.TrimEndingDirectorySeparator(fullPath);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException(
                $"Repository path '{trimmed}' cannot be a filesystem root directory.",
                nameof(rawPath));
        }

        string? root;
        try
        {
            root = Path.GetPathRoot(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException(
                $"Repository path '{trimmed}' is malformed: {ex.Message}",
                nameof(rawPath),
                ex);
        }

        if (!string.IsNullOrEmpty(root))
        {
            var normalizedRoot = Path.TrimEndingDirectorySeparator(root);
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException(
                    $"Repository path '{trimmed}' cannot be a root drive or filesystem root.",
                    nameof(rawPath));
            }
        }

        return normalized;
    }

    public static bool ArePathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        string normLeft;
        string normRight;
        try
        {
            normLeft = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Trim()));
            normRight = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normLeft = left.Trim().TrimEnd('/', '\\');
            normRight = right.Trim().TrimEnd('/', '\\');
        }

        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(normLeft, normRight, comparison);
    }

    private static bool IsStrictlyRootedHostPath(string path)
    {
        // On Windows, Path.IsPathRooted("\foo") and Path.IsPathRooted("C:foo") return true
        // even though they are drive-relative; require Path.IsPathFullyQualified when available.
        if (!Path.IsPathRooted(path))
        {
            return false;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Path.IsPathFullyQualified(path);
        }

        return path.StartsWith('/');
    }
}
