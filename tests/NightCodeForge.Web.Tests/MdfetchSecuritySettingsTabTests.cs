using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class MdfetchSecuritySettingsTabTests : BunitContext, IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly MarkdownFetchSafetyService _safetyService;

    public MdfetchSecuritySettingsTabTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-mdfetch-web-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, MarkdownFetchSafetyConstants.ConfigFileName);
        _safetyService = new MarkdownFetchSafetyService(_configPath, NullLogger<MarkdownFetchSafetyService>.Instance);

        Services.AddSingleton<IMarkdownFetchSafetyService>(_safetyService);
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);
    }

    public new void Dispose()
    {
        base.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void InitialRender_ShowsOptInToggleUnchecked_AndCloudMetadataLockedChecked()
    {
        var cut = Render<MdfetchSecuritySettingsTab>();

        var whitelistToggle = cut.Find("#mdfetch-enforce-whitelist-toggle");
        Assert.False(whitelistToggle.HasAttribute("checked"));

        var metadataToggle = cut.Find("#mdfetch-block-metadata-toggle");
        Assert.True(metadataToggle.HasAttribute("checked"));
        Assert.True(metadataToggle.HasAttribute("disabled"));

        Assert.Contains("Broad Access (Default)", cut.Find("#mdfetch-mode-badge").TextContent);
        Assert.Equal(_configPath, cut.Find("#mdfetch-config-filepath").TextContent);
    }

    [Fact]
    public async Task AddRemovePattern_TestUrl_AndSaveRoundTrip_WorkCorrectly()
    {
        var cut = Render<MdfetchSecuritySettingsTab>();

        // Enable whitelist and add a pattern
        cut.Find("#mdfetch-enforce-whitelist-toggle").Change(true);
        cut.Find("#mdfetch-new-pattern-input").Input("https://docs.corp.internal/*");
        cut.Find("#mdfetch-add-pattern-btn").Click();

        Assert.Contains("https://docs.corp.internal/*", cut.Find("#mdfetch-patterns-table").TextContent);

        // Test URL: allowed pattern
        cut.Find("#mdfetch-test-url-input").Input("https://docs.corp.internal/getting-started");
        cut.Find("#mdfetch-test-url-btn").Click();
        Assert.Equal("Allowed", cut.Find("#mdfetch-test-result-badge").TextContent.Trim());

        // Test URL: cloud metadata blocked
        cut.Find("#mdfetch-test-url-input").Input("http://169.254.169.254/latest/meta-data/");
        cut.Find("#mdfetch-test-url-btn").Click();
        Assert.Equal("Blocked by Policy", cut.Find("#mdfetch-test-result-badge").TextContent.Trim());

        // Test URL: non-HTTP scheme blocked
        cut.Find("#mdfetch-test-url-input").Input("file:///etc/passwd");
        cut.Find("#mdfetch-test-url-btn").Click();
        Assert.Equal("Blocked by Policy", cut.Find("#mdfetch-test-result-badge").TextContent.Trim());

        // Toggle Sanitize Markdown off & set Max Content Size (KB)
        cut.Find("#mdfetch-sanitize-markdown-toggle").Change(false);
        cut.Find("#mdfetch-max-size-kb-input").Change("1024");
        cut.Find("#btn-save-mdfetch-settings").Click();

        var saved = await _safetyService.GetConfigAsync();
        Assert.True(saved.EnforceWhitelist);
        Assert.Equal(["https://docs.corp.internal/*"], saved.AllowedUrlPatterns);
        Assert.False(saved.SanitizeMarkdown);
        Assert.Equal(1024 * 1024, saved.MaxContentLengthBytes);

        // Remove pattern
        cut.Find("button[data-remove-pattern='https://docs.corp.internal/*']").Click();
        Assert.Empty(cut.FindAll("#mdfetch-patterns-table"));
        Assert.NotNull(cut.Find("#mdfetch-patterns-empty"));
    }

    [Fact]
    public void AddPattern_InvalidPattern_ShowsValidationError()
    {
        var cut = Render<MdfetchSecuritySettingsTab>();

        cut.Find("#mdfetch-new-pattern-input").Input("ftp://internal.local/*");
        cut.Find("#mdfetch-add-pattern-btn").Click();

        var error = cut.Find("#mdfetch-settings-error");
        Assert.Contains("http and https", error.TextContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CorruptJsonOnDisk_DisablesSaveUntilExplicitReset()
    {
        await File.WriteAllTextAsync(_configPath, "{ invalid json");

        var cut = Render<MdfetchSecuritySettingsTab>();

        cut.WaitForState(() => cut.FindAll("#mdfetch-corrupt-config-banner").Count == 1);
        Assert.NotNull(cut.Find("#mdfetch-corrupt-config-banner"));
        Assert.True(cut.Find("#btn-save-mdfetch-settings").HasAttribute("disabled"));

        // Explicit reset unlocks Save and persists fresh defaults intentionally
        cut.Find("#btn-reset-corrupt-mdfetch-config").Click();
        cut.WaitForState(() => cut.FindAll("#mdfetch-corrupt-config-banner").Count == 0);
        Assert.Empty(cut.FindAll("#mdfetch-corrupt-config-banner"));
        Assert.False(cut.Find("#btn-save-mdfetch-settings").HasAttribute("disabled"));

        cut.Find("#btn-save-mdfetch-settings").Click();
        var reloaded = await _safetyService.GetConfigAsync();
        Assert.False(reloaded.EnforceWhitelist);
    }

    [Fact]
    public void ChangingInputs_ClearsStaleTestResult_AndRejectsKbOverflow()
    {
        var cut = Render<MdfetchSecuritySettingsTab>();

        cut.Find("#mdfetch-test-url-input").Input("https://learn.microsoft.com/en-us/dotnet/");
        cut.Find("#mdfetch-test-url-btn").Click();
        var resultEl = cut.Find("#mdfetch-test-result");
        Assert.Equal("status", resultEl.GetAttribute("role"));
        Assert.Equal("polite", resultEl.GetAttribute("aria-live"));

        // Modifying a policy toggle clears stale result
        cut.Find("#mdfetch-enforce-whitelist-toggle").Change(true);
        Assert.Empty(cut.FindAll("#mdfetch-test-result"));

        // Overflowing KB value fails validation instead of wrapping silently
        cut.Find("#mdfetch-max-size-kb-input").Change("99999999999999999");
        cut.Find("#btn-save-mdfetch-settings").Click();
        Assert.NotNull(cut.Find("#mdfetch-settings-error"));
    }
}
