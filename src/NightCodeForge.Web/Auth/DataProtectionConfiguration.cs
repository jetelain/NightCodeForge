using Microsoft.AspNetCore.DataProtection;
using NightCodeForge.Infrastructure.Configuration;

namespace NightCodeForge.Web.Auth;

/// <summary>
/// Configures persistent ASP.NET Core Data Protection keys under <c>&lt;ContentRoot&gt;/config/dataprotection-keys</c>
/// with platform-appropriate at-rest protection (DPAPI CurrentUser on Windows; <c>0700</c>/<c>0600</c> on Unix).
/// </summary>
public static class DataProtectionConfiguration
{
    public const string ApplicationName = "NightCodeForge";

    public static string GetKeysDirectoryPath(string configDirectory) =>
        Path.Combine(configDirectory, HostConfigurationSources.DataProtectionKeysDirectoryName);

    public static IDataProtectionBuilder AddNightCodeForgeDataProtection(
        this IServiceCollection services,
        string configDirectory,
        ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);

        var keysDirectory = new DirectoryInfo(GetKeysDirectoryPath(configDirectory));
        EnsureKeysDirectoryWithOwnerPermissions(keysDirectory, logger);

        var builder = services.AddDataProtection()
            .SetApplicationName(ApplicationName)
            .PersistKeysToFileSystem(keysDirectory);

        if (OperatingSystem.IsWindows())
        {
            builder.ProtectKeysWithDpapi(protectToLocalMachine: false);
        }

        return builder;
    }

    internal static void EnsureKeysDirectoryWithOwnerPermissions(DirectoryInfo keysDirectory, ILogger? logger)
    {
        if (!keysDirectory.Exists)
        {
            keysDirectory.Create();
        }

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                keysDirectory.FullName,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            foreach (var file in keysDirectory.EnumerateFiles())
            {
                File.SetUnixFileMode(file.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            logger?.LogWarning(
                ex,
                "Could not enforce owner-only permissions on Data Protection key directory '{Directory}'.",
                keysDirectory.FullName);
        }
    }
}
