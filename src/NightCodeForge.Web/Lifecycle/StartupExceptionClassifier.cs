namespace NightCodeForge.Web.Lifecycle;

using System.Net.Sockets;
using Microsoft.AspNetCore.Connections;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Lifecycle;

/// <summary>
/// Classifies non-recoverable startup/configuration exceptions that must fail fast with
/// <see cref="HostExitCodes.ExitCodeConfigurationError"/> rather than entering a launcher restart loop.
/// </summary>
public static class StartupExceptionClassifier
{
    public const string WindowsGitDownloadUrl = "https://git-scm.com/download/win";
    public const string CrossPlatformGitDownloadUrl = "https://git-scm.com/downloads";

    public static bool TryClassifyNonRecoverableStartupError(
        Exception? exception,
        out int exitCode,
        out string diagnosticMessage) =>
        TryClassifyNonRecoverableStartupError(
            exception,
            OperatingSystem.IsWindows(),
            out exitCode,
            out diagnosticMessage);

    internal static bool TryClassifyNonRecoverableStartupError(
        Exception? exception,
        bool isWindows,
        out int exitCode,
        out string diagnosticMessage)
    {
        if (exception is null)
        {
            exitCode = HostExitCodes.ExitCodeSuccess;
            diagnosticMessage = string.Empty;
            return false;
        }

        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            if (current is GitPrerequisiteException gitEx)
            {
                var downloadUrl = isWindows ? WindowsGitDownloadUrl : CrossPlatformGitDownloadUrl;
                exitCode = HostExitCodes.ExitCodeConfigurationError;
                diagnosticMessage =
                    $"Fatal startup prerequisite error: {gitEx.Message} Install Git ({downloadUrl}) and ensure 'git' is available on PATH.";
                return true;
            }

            if (current is AddressInUseException addressInUseEx)
            {
                exitCode = HostExitCodes.ExitCodeConfigurationError;
                diagnosticMessage =
                    $"Fatal startup error: the configured listening address/port is already in use ({addressInUseEx.Message}). Stop the conflicting process or change 'Urls' in config/config.json.";
                return true;
            }

            if (current is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } socketEx)
            {
                exitCode = HostExitCodes.ExitCodeConfigurationError;
                diagnosticMessage =
                    $"Fatal startup error: the configured listening port is already in use ({socketEx.Message}). Stop the conflicting process or change 'Urls' in config/config.json.";
                return true;
            }

            if (current is AggregateException aggregateEx)
            {
                foreach (var inner in aggregateEx.InnerExceptions)
                {
                    if (inner is not null)
                    {
                        queue.Enqueue(inner);
                    }
                }
            }

            if (current.InnerException is not null)
            {
                queue.Enqueue(current.InnerException);
            }
        }

        exitCode = HostExitCodes.ExitCodeSuccess;
        diagnosticMessage = string.Empty;
        return false;
    }
}
