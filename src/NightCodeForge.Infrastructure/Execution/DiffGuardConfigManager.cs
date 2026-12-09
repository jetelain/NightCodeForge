using System.Text.Json;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Execution;

/// <summary>
/// Generates and cleans up runtime <c>.diffguard.json</c> configuration files in a host-accessible
/// scratch directory outside the Git worktree to prevent workspace pollution and <c>BD-CONFIG-001</c> tampering alerts.
/// </summary>
public class DiffGuardConfigManager : IDiffGuardConfigManager
{
    private const string TempSubdirectory = "ncf-diffguard";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _scratchDirectory;
    private readonly ILogger<DiffGuardConfigManager> _logger;

    public DiffGuardConfigManager(ILogger<DiffGuardConfigManager> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scratchDirectory = Path.Combine(Path.GetTempPath(), TempSubdirectory);
    }

    public string SerializeConfig(SecurityGuardrailOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var payload = new
        {
            scanners = new
            {
                enablePromptInjectionRules = false,
                enableTestTolerance = options.EnableTestTolerance,
                flagPrivateNetworkIps = options.FlagPrivateNetworkIps,
                allowUnverifiedImageExtensionsWhenStreamUnavailable = options.AllowUnverifiedImageExtensionsWhenStreamUnavailable
            },
            thresholds = new
            {
                maxCodebaseImpactPercent = options.MaxCodebaseImpactPercent,
                maxFileImpactPercent = options.MaxFileImpactPercent,
                maxChangedFiles = options.MaxChangedFiles,
                maxChangedLines = options.MaxChangedLines,
                shannonEntropyThreshold = options.ShannonEntropyThreshold,
                entropyMinStringLength = options.EntropyMinStringLength,
                minSuspiciousBase64Length = options.MinSuspiciousBase64Length,
                minSuspiciousHexLength = options.MinSuspiciousHexLength,
                maxLineLength = options.MaxLineLength
            },
            allowlists = new
            {
                replaceDefaults = true,
                wellKnownSafeDomains = NormalizeList(options.WellKnownSafeDomains),
                allowedIpAddresses = NormalizeList(options.AllowedIpAddresses),
                wellKnownSafePackages = NormalizeList(options.WellKnownSafePackages),
                wellKnownSafeTestPackages = NormalizeList(options.WellKnownSafeTestPackages),
                allowedImageExtensions = NormalizeList(options.AllowedImageExtensions),
                maxLineLengthExcludedExtensions = NormalizeList(options.MaxLineLengthExcludedExtensions),
                excludedFileGlobs = NormalizeList(options.ExcludedFileGlobs),
                testFileGlobs = NormalizeList(options.TestFileGlobs)
            },
            llmJudge = new
            {
                maxChunkBytes = options.MaxJudgeChunkBytes,
                filterDeletedLines = options.FilterDeletedLines,
                maxConsecutiveDeletedLines = options.MaxConsecutiveDeletedLines,
                failClosedOnError = options.FailClosedOnError
            }
        };

        return JsonSerializer.Serialize(payload, SerializerOptions);
    }

    public async Task<string> WriteScratchConfigAsync(
        SecurityGuardrailOptions options,
        int taskId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        Directory.CreateDirectory(_scratchDirectory);
        var path = Path.Combine(_scratchDirectory, $"diffguard-config-{taskId}-{Guid.NewGuid():N}.json");
        var json = SerializeConfig(options);
        await File.WriteAllTextAsync(path, json, cancellationToken).ConfigureAwait(false);
        return path;
    }

    public void DeleteScratchConfig(string? scratchConfigPath)
    {
        if (string.IsNullOrWhiteSpace(scratchConfigPath))
        {
            return;
        }

        try
        {
            if (File.Exists(scratchConfigPath))
            {
                File.Delete(scratchConfigPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to delete temporary DiffGuard scratch config file '{ConfigPath}'.", scratchConfigPath);
        }
    }

    private static List<string> NormalizeList(IEnumerable<string>? items)
    {
        if (items == null)
        {
            return [];
        }

        return items
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
