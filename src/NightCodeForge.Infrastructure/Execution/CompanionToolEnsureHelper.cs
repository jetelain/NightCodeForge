using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Single-flight helper ensuring companion tools are provisioned at most once per stack/target key.
/// </summary>
internal static class CompanionToolEnsureHelper
{
    internal static async Task EnsureToolsOnceAsync(
        ICompanionToolInstaller installer,
        ConcurrentDictionary<(string, bool, string), bool> verifiedCache,
        SemaphoreSlim gate,
        ILogger logger,
        string detectedStack,
        bool useWsl,
        string? targetDistro,
        string targetContext,
        CancellationToken cancellationToken)
    {
        var key = (detectedStack.ToLowerInvariant(), useWsl, (targetDistro ?? string.Empty).ToLowerInvariant());
        if (verifiedCache.ContainsKey(key))
        {
            return;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (verifiedCache.ContainsKey(key))
            {
                return;
            }

            try
            {
                await installer.EnsureToolsInstalledAsync(detectedStack, useWsl, targetDistro, cancellationToken);
                verifiedCache[key] = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to auto-install companion tools for {TargetContext} {Stack}", targetContext, detectedStack);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
