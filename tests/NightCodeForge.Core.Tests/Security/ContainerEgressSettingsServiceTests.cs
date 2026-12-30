using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services.Security;
using Xunit;

namespace NightCodeForge.Core.Tests.Security;

public sealed class ContainerEgressSettingsServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly EnvoyConfigGenerator _generator = new();

    public ContainerEgressSettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-egress-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, ContainerEgressConstants.ConfigFileName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetConfigAsync_ReturnsSeededDisabledUnrestrictedDefaultsWhenFileMissing()
    {
        var sut = CreateSut();

        var config = await sut.GetConfigAsync();

        Assert.False(config.Enabled);
        Assert.Equal(EgressProfile.Unrestricted, config.Profile);
        Assert.Equal(EgressRedirectionMode.Transparent, config.RedirectionMode);
        Assert.False(config.IsFilteringActive);
        Assert.Equal(_configPath, sut.GetConfigFilepath());
    }

    [Fact]
    public async Task SaveConfigAsync_PersistsAtomicallyNormalizesAndRaisesOnConfigChanged()
    {
        var sut = CreateSut();
        ContainerEgressOptions? notified = null;
        sut.OnConfigChanged += cfg => notified = cfg;

        var updated = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            RedirectionMode = EgressRedirectionMode.ExplicitProxy,
            AllowedDomains = ["  GitHub.com. ", "*.NUGET.ORG", "github.com"],
            IptablesInitImage = "  alpine/iptables:3.20  "
        };

        await sut.SaveConfigAsync(updated);

        Assert.True(File.Exists(_configPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        var loaded = await sut.GetConfigAsync();
        Assert.True(loaded.Enabled);
        Assert.True(loaded.IsFilteringActive);
        Assert.Equal(EgressProfile.Custom, loaded.Profile);
        Assert.Equal(EgressRedirectionMode.ExplicitProxy, loaded.RedirectionMode);
        Assert.Equal(["github.com", "*.nuget.org"], loaded.AllowedDomains);
        Assert.Equal("alpine/iptables:3.20", loaded.IptablesInitImage);

        // Mutating the returned copy must not corrupt the in-memory cache.
        loaded.AllowedDomains.Add("mutated.example");
        var cachedCopy = sut.GetConfig();
        Assert.Equal(["github.com", "*.nuget.org"], cachedCopy.AllowedDomains);

        Assert.NotNull(notified);
        Assert.Equal(EgressProfile.Custom, notified!.Profile);
    }

    [Fact]
    public async Task GetConfig_ThrowsContainerEgressConfigurationExceptionOnCorruptJson()
    {
        await File.WriteAllTextAsync(_configPath, "{ not valid json");
        var sut = CreateSut();

        Assert.Throws<ContainerEgressConfigurationException>(() => sut.GetConfig());
        await Assert.ThrowsAsync<ContainerEgressConfigurationException>(() => sut.GetConfigAsync());
    }

    [Fact]
    public async Task SaveConfigAsync_RejectsInvalidDomainPatternAndDoesNotWriteFile()
    {
        var sut = CreateSut();
        var invalid = new ContainerEgressOptions
        {
            Enabled = true,
            Profile = EgressProfile.Custom,
            AllowedDomains = ["https://evil.com/path"]
        };

        await Assert.ThrowsAsync<ContainerEgressConfigurationException>(() => sut.SaveConfigAsync(invalid));
        Assert.False(File.Exists(_configPath));
    }

    private ContainerEgressSettingsService CreateSut() => new(
        _configPath,
        Options.Create(new ContainerEgressOptions()),
        _generator,
        NullLogger<ContainerEgressSettingsService>.Instance);
}
