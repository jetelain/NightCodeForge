using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Services.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public sealed class MarkdownFetchSafetyServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly MarkdownFetchSafetyService _sut;

    public MarkdownFetchSafetyServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-mdfetch-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, MarkdownFetchSafetyConstants.ConfigFileName);
        _sut = new MarkdownFetchSafetyService(_configPath, NullLogger<MarkdownFetchSafetyService>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DefaultConfig_HasOptInWhitelistDisabled_AndExpectedDefaults()
    {
        var config = await _sut.GetConfigAsync();

        Assert.False(config.EnforceWhitelist);
        Assert.Empty(config.AllowedUrlPatterns);
        Assert.Contains("169.254.169.254/32", config.BlockedCidrRanges);
        Assert.Contains("127.0.0.0/8", config.BlockedCidrRanges);
        Assert.False(config.AllowPrivateIpAccess);
        Assert.True(config.SanitizeMarkdown);
        Assert.Equal(2 * 1024 * 1024, config.MaxContentLengthBytes);
    }

    [Theory]
    [InlineData("https://learn.microsoft.com/en-us/dotnet/")]
    [InlineData("https://docs.corp.internal/api/v1")]
    [InlineData("http://wiki.lan/home")]
    public async Task DefaultPolicy_AllowsStandardHttpAndHttpsUrls(string url)
    {
        var result = await _sut.EvaluateUrlAsync(url);

        Assert.True(result.IsAllowed, result.Reason);
        Assert.True(await _sut.IsUrlAllowedAsync(url));
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("https://169.254.169.254/")]
    [InlineData("http://169.254.169.254./latest/meta-data/")]
    [InlineData("http://[::ffff:169.254.169.254]/latest/meta-data/")]
    [InlineData("http://[::ffff:a9fe:a9fe]/latest/meta-data/")]
    [InlineData("http://[0:0:0:0:0:ffff:169.254.169.254]/latest/meta-data/")]
    [InlineData("http://[::ffff:169.254.169.254%25eth0]/latest/meta-data/")]
    [InlineData("http://2852039166/latest/meta-data/")]
    [InlineData("http://0xa9fea9fe/latest/meta-data/")]
    [InlineData("http://0251.0376.0251.0376/latest/meta-data/")]
    [InlineData("http://169.254.43518/latest/meta-data/")]
    [InlineData("http://[fd00:ec2::254]/latest/meta-data/")]
    [InlineData("http://100.100.100.200/latest/meta-data/")]
    [InlineData("http://[64:ff9b::169.254.169.254]/latest/meta-data/")]
    [InlineData("http://[2002:a9fe:a9fe::]/latest/meta-data/")]
    public async Task CloudMetadata_IsAlwaysBlocked_EvenWhenWildcardAndPrivateIpAllowedAndCidrEmpty(string url)
    {
        await _sut.SaveConfigAsync(new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = true,
            AllowedUrlPatterns = ["http://*", "https://*"],
            BlockedCidrRanges = [],
            AllowPrivateIpAccess = true
        });

        var result = await _sut.EvaluateUrlAsync(url);

        Assert.False(result.IsAllowed, $"Expected metadata URL '{url}' to be blocked.");
        Assert.Contains("metadata", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://docs.corp.internal/public/%2e%2e/admin/secret")]
    [InlineData("https://docs.corp.internal/public/..%2fadmin/secret")]
    [InlineData("https://docs.corp.internal/public/%2e%2e%2fadmin%2fsecret")]
    [InlineData("https://docs.corp.internal/public/%252e%252e/admin")]
    [InlineData("https://docs.corp.internal/public//../admin/secret")]
    [InlineData("https://docs.corp.internal/public/..\\admin/secret")]
    public async Task WhitelistPathTraversalAndEncodedSeparators_AreAlwaysBlocked(string url)
    {
        await _sut.SaveConfigAsync(new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = true,
            AllowedUrlPatterns = ["https://docs.corp.internal/public/*"]
        });

        var result = await _sut.EvaluateUrlAsync(url);

        Assert.False(result.IsAllowed, $"Expected traversal URL '{url}' to be blocked.");
        Assert.Equal("hard-deny:path-traversal", result.MatchedRule);
    }

    [Fact]
    public async Task WildcardPortPattern_MatchesNonDefaultPorts()
    {
        await _sut.SaveConfigAsync(new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = true,
            AllowedUrlPatterns = ["https://docs.corp.internal:*/*"]
        });

        Assert.True((await _sut.EvaluateUrlAsync("https://docs.corp.internal/guide")).IsAllowed);
        Assert.True((await _sut.EvaluateUrlAsync("https://docs.corp.internal:8443/guide")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("http://docs.corp.internal:8443/guide")).IsAllowed);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://127.0.0.1:70/1")]
    [InlineData("ftp://example.com/file.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hello")]
    [InlineData("/relative/path")]
    [InlineData("")]
    public async Task NonHttpSchemesAndInvalidUrls_AreAlwaysBlocked(string url)
    {
        var result = await _sut.EvaluateUrlAsync(url);

        Assert.False(result.IsAllowed);
    }

    [Theory]
    [InlineData("http://docs.corp.internal@evil.com/secret")]
    [InlineData("https://user:pass@docs.corp.internal/secret")]
    public async Task UserinfoInUrl_IsAlwaysBlockedToPreventSpoofing(string url)
    {
        await _sut.SaveConfigAsync(new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = true,
            AllowedUrlPatterns = ["http://docs.corp.internal/*", "https://docs.corp.internal/*"]
        });

        var result = await _sut.EvaluateUrlAsync(url);

        Assert.False(result.IsAllowed);
        Assert.Contains("userinfo", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WhitelistEnforcement_SupportsWildcardsAndRejectsSubdomainSpoofs()
    {
        await _sut.SaveConfigAsync(new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = true,
            AllowPrivateIpAccess = true,
            BlockedCidrRanges = ["169.254.169.254/32"],
            AllowedUrlPatterns =
            [
                "https://docs.corp.internal/*",
                "https://*.internal-domain.com/*",
                "http://localhost:8080/api/*"
            ]
        });

        Assert.True((await _sut.EvaluateUrlAsync("https://docs.corp.internal/guide/intro")).IsAllowed);
        Assert.True((await _sut.EvaluateUrlAsync("https://api.internal-domain.com/v2/spec")).IsAllowed);
        Assert.True((await _sut.EvaluateUrlAsync("https://a.b.internal-domain.com/docs")).IsAllowed);
        Assert.True((await _sut.EvaluateUrlAsync("http://localhost:8080/api/items?page=1")).IsAllowed);

        // Spoofs and misses must be rejected
        Assert.False((await _sut.EvaluateUrlAsync("https://docs.corp.internal.evil.com/guide")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("https://evil-internal-domain.com/v2")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("https://internal-domain.com/v2")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("https://docs.corp.internal:9443/guide")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("http://localhost:9090/api/items")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("http://localhost:8080/admin")).IsAllowed);
        Assert.False((await _sut.EvaluateUrlAsync("https://example.com/docs")).IsAllowed);
    }

    [Theory]
    [InlineData("http://10.0.0.1/internal")]
    [InlineData("http://172.16.0.5/internal")]
    [InlineData("http://192.168.1.10/router")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("http://0.0.0.0/status")]
    [InlineData("http://[::1]:8080/admin")]
    [InlineData("http://[fc00::1]/internal")]
    [InlineData("http://[fe80::1]/link-local")]
    [InlineData("http://localhost:8080/admin")]
    public async Task PrivateAndLoopbackIps_RespectAllowPrivateIpAccessAndBlockedCidrs(string url)
    {
        var blockedByDefault = await _sut.EvaluateUrlAsync(url);
        Assert.False(blockedByDefault.IsAllowed);

        await _sut.SaveConfigAsync(new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = false,
            AllowPrivateIpAccess = true,
            BlockedCidrRanges = ["169.254.169.254/32"]
        });

        var allowedWhenOptedIn = await _sut.EvaluateUrlAsync(url);
        Assert.True(allowedWhenOptedIn.IsAllowed, allowedWhenOptedIn.Reason);
    }

    [Fact]
    public async Task SaveConfigAsync_PersistsAtomicallyWithoutTempFiles()
    {
        var config = new MarkdownFetchSafetyConfig
        {
            EnforceWhitelist = true,
            AllowedUrlPatterns = [" https://docs.corp.internal/* ", "HTTPS://DOCS.CORP.INTERNAL/*"],
            BlockedCidrRanges = ["169.254.169.254/32", "10.0.0.0/8"],
            AllowPrivateIpAccess = false,
            SanitizeMarkdown = false,
            MaxContentLengthBytes = 512 * 1024
        };

        await _sut.SaveConfigAsync(config);

        Assert.True(File.Exists(_configPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        var reloaded = await _sut.GetConfigAsync();
        Assert.True(reloaded.EnforceWhitelist);
        Assert.Single(reloaded.AllowedUrlPatterns);
        Assert.Equal("https://docs.corp.internal/*", reloaded.AllowedUrlPatterns[0]);
        Assert.False(reloaded.SanitizeMarkdown);
        Assert.Equal(512 * 1024, reloaded.MaxContentLengthBytes);
    }

    [Fact]
    public async Task GetConfigAsync_MalformedJson_ThrowsMarkdownFetchSafetyConfigurationException()
    {
        await File.WriteAllTextAsync(_configPath, "{ not valid json");

        await Assert.ThrowsAsync<MarkdownFetchSafetyConfigurationException>(() => _sut.GetConfigAsync());
    }

    [Fact]
    public void ValidateConfig_RejectsInvalidValues()
    {
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() => _sut.ValidateConfig(null!));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { MaxContentLengthBytes = 0 }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { BlockedCidrRanges = ["not-a-cidr"] }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { BlockedCidrRanges = ["10.0.0.0/33"] }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { AllowedUrlPatterns = ["   "] }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { AllowedUrlPatterns = ["file:///*"] }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { AllowedUrlPatterns = ["https://bad*host.com/*"] }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { AllowedUrlPatterns = ["https://user@host.com/*"] }));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            _sut.ValidateConfig(new MarkdownFetchSafetyConfig { AllowedUrlPatterns = ["https://docs.corp.internal/*#section"] }));
    }

    [Fact]
    public void MarkdownFetchCommandBuilder_InjectsSafetyConfigAndQuotesSafely()
    {
        var args = MarkdownFetchCommandBuilder.BuildArguments(
            "https://docs.corp.internal/guide",
            "/etc/nightcodeforge/mdfetch-safety.json",
            ["--raw"]);

        Assert.Equal(
            ["https://docs.corp.internal/guide", "--safety-config", "/etc/nightcodeforge/mdfetch-safety.json", "--raw"],
            args);

        var cmd = MarkdownFetchCommandBuilder.BuildShellCommand(
            "https://example.com/a'b",
            "/etc/nightcodeforge/mdfetch-safety.json");

        Assert.Equal(
            "mdfetch 'https://example.com/a'\\''b' '--safety-config' '/etc/nightcodeforge/mdfetch-safety.json'",
            cmd);

        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            MarkdownFetchCommandBuilder.BuildArguments("", "/etc/nightcodeforge/mdfetch-safety.json"));
        Assert.Throws<MarkdownFetchSafetyConfigurationException>(() =>
            MarkdownFetchCommandBuilder.BuildArguments("https://example.com", ""));
    }
}
