using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class DiffGuardConfigManagerTests
{
    [Fact]
    public void SerializeConfig_ProducesExpectedDiffGuardSchemaWithPromptInjectionDisabled()
    {
        var manager = new DiffGuardConfigManager(NullLogger<DiffGuardConfigManager>.Instance);
        var options = new SecurityGuardrailOptions
        {
            MaxCodebaseImpactPercent = 12.5,
            MaxChangedFiles = 40,
            EnableTestTolerance = false,
            FlagPrivateNetworkIps = true,
            AllowUnverifiedImageExtensionsWhenStreamUnavailable = true,
            MaxJudgeChunkBytes = 90_000,
            FilterDeletedLines = true,
            MaxConsecutiveDeletedLines = 5,
            FailClosedOnError = false,
            WellKnownSafeDomains = ["localhost", "pmad.net"],
            WellKnownSafePackages = ["Pmad.*"]
        };

        var json = manager.SerializeConfig(options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var scanners = root.GetProperty("scanners");
        Assert.False(scanners.GetProperty("enablePromptInjectionRules").GetBoolean());
        Assert.False(scanners.GetProperty("enableTestTolerance").GetBoolean());
        Assert.True(scanners.GetProperty("flagPrivateNetworkIps").GetBoolean());
        Assert.True(scanners.GetProperty("allowUnverifiedImageExtensionsWhenStreamUnavailable").GetBoolean());

        var thresholds = root.GetProperty("thresholds");
        Assert.Equal(12.5, thresholds.GetProperty("maxCodebaseImpactPercent").GetDouble());
        Assert.Equal(40, thresholds.GetProperty("maxChangedFiles").GetInt32());
        Assert.Equal(4.95, thresholds.GetProperty("shannonEntropyThreshold").GetDouble());

        var allowlists = root.GetProperty("allowlists");
        Assert.True(allowlists.GetProperty("replaceDefaults").GetBoolean());
        Assert.Equal<string>(["localhost", "pmad.net"], allowlists.GetProperty("wellKnownSafeDomains").EnumerateArray().Select(e => e.GetString()!).ToArray());
        Assert.Equal<string>(["Pmad.*"], allowlists.GetProperty("wellKnownSafePackages").EnumerateArray().Select(e => e.GetString()!).ToArray());

        var llmJudge = root.GetProperty("llmJudge");
        Assert.Equal(90_000, llmJudge.GetProperty("maxChunkBytes").GetInt32());
        Assert.True(llmJudge.GetProperty("filterDeletedLines").GetBoolean());
        Assert.Equal(5, llmJudge.GetProperty("maxConsecutiveDeletedLines").GetInt32());
        Assert.False(llmJudge.GetProperty("failClosedOnError").GetBoolean());
    }

    [Fact]
    public async Task WriteAndDeleteScratchConfigAsync_WritesOutsideRepoAndCleansUp()
    {
        var manager = new DiffGuardConfigManager(NullLogger<DiffGuardConfigManager>.Instance);
        var path = await manager.WriteScratchConfigAsync(new SecurityGuardrailOptions(), taskId: 42);

        try
        {
            Assert.True(File.Exists(path));
            Assert.StartsWith(Path.GetTempPath(), path, StringComparison.OrdinalIgnoreCase);
            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("\"enablePromptInjectionRules\": false", text);
        }
        finally
        {
            manager.DeleteScratchConfig(path);
        }

        Assert.False(File.Exists(path));
    }
}
