using Microsoft.Extensions.Logging;

namespace NightCodeForge.Infrastructure.Git;

/// <summary>
/// Helper for safely deleting native host directories (e.g., Windows NTFS repositories/worktrees)
/// containing read-only Git pack/object files or transient file locks.
/// </summary>
internal static class DirectoryCleanupHelper
{
    private static readonly int[] RetryDelaysMs = [100, 250, 500];

    public static async Task DeleteDirectoryWithReadOnlyClearAndRetryAsync(
        string directoryPath,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        var maxAttempts = RetryDelaysMs.Length + 1;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                ClearReadOnlyAttributes(directoryPath, logger);
                Directory.Delete(directoryPath, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == maxAttempts)
                {
                    logger.LogWarning(ex, "Failed to delete directory '{DirectoryPath}' after {Attempts} attempts.", directoryPath, maxAttempts);
                    return;
                }

                logger.LogDebug(
                    ex,
                    "Transient lock or access error deleting '{DirectoryPath}' (attempt {Attempt}/{MaxAttempts}); retrying...",
                    directoryPath,
                    attempt,
                    maxAttempts);

                await Task.Delay(RetryDelaysMs[attempt - 1], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to delete directory '{DirectoryPath}'", directoryPath);
                return;
            }
        }
    }

    private static void ClearReadOnlyAttributes(string directoryPath, ILogger logger)
    {
        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            TryClearAttributes(file, logger);
        }

        foreach (var dir in Directory.EnumerateDirectories(directoryPath, "*", SearchOption.AllDirectories))
        {
            TryClearAttributes(dir, logger);
        }

        TryClearAttributes(directoryPath, logger);
    }

    private static void TryClearAttributes(string path, ILogger logger)
    {
        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed to clear attributes on '{Path}'", path);
        }
    }
}
