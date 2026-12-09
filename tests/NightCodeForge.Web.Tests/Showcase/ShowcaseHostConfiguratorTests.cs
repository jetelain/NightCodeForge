using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Web.Lifecycle;
using NightCodeForge.Web.Showcase;
using NightCodeForge.Web.Tailscale;
using Xunit;

namespace NightCodeForge.Web.Tests.Showcase;

public class ShowcaseHostConfiguratorTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseHostConfiguratorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-web-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigureShowcase_WhenFlagsAbsent_ReturnsDisabledProvider()
    {
        var builder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Data Source=nightcodeforge.db;"
            });

        var provider = ShowcaseHostConfigurator.ConfigureShowcase(builder, Array.Empty<string>(), "Development");
        var config = builder.Build();

        Assert.False(provider.IsShowcaseEnabled);
        Assert.Equal("Data Source=nightcodeforge.db;", config["ConnectionStrings:DefaultConnection"]);
    }

    [Fact]
    public void ConfigureShowcase_WithShowcaseDirAndOverlay_OverridesAppsettingsAndYieldsToCliOverrides()
    {
        var showcaseDir = Path.Combine(_tempDir, "bundle");
        Directory.CreateDirectory(showcaseDir);
        File.WriteAllText(Path.Combine(showcaseDir, ShowcaseOptions.DefaultOverlayFileName), """
        {
          "schemaVersion": 1,
          "worker": { "configuredWorkerCount": 3 },
          "gateway": { "providerType": "Ollama", "baseUrl": "http://showcase-ollama:11434" }
        }
        """);

        var appsettingsPath = Path.Combine(_tempDir, "appsettings.json");
        File.WriteAllText(appsettingsPath, """
        {
          "Logging": { "LogsDirectory": "logs" },
          "ConnectionStrings": {
            "DefaultConnection": "Data Source=nightcodeforge.db;",
            "HangfireConnection": "Data Source=nightcodeforge_hangfire.db;"
          },
          "Tailscale": { "AutoServe": true }
        }
        """);

        var args = new[]
        {
            "--showcase-dir", showcaseDir,
            "--ConnectionStrings:HangfireConnection=Data Source=explicit_hangfire.db;"
        };

        var builder = new ConfigurationBuilder()
            .SetBasePath(_tempDir)
            .AddJsonFile("appsettings.json", optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:HangfireConnection"] = "Data Source=explicit_hangfire.db;"
            });

        var provider = ShowcaseHostConfigurator.ConfigureShowcase(builder, args, "Production");
        var config = builder.Build();

        Assert.True(provider.IsShowcaseEnabled);
        Assert.Equal(Path.GetFullPath(showcaseDir), provider.ShowcaseDirectory);
        Assert.NotNull(provider.CurrentOverlay);

        // Overrides appsettings.json defaults
        Assert.Contains(Path.Combine(showcaseDir, ShowcaseOptions.DefaultMainDbFileName), config["ConnectionStrings:DefaultConnection"]);
        Assert.Equal(Path.Combine(showcaseDir, ShowcaseOptions.DefaultLogsDirectoryName), config[HostLoggingConfigurator.LogsDirectoryConfigKey]);
        Assert.Equal("False", config[$"{TailscaleOptions.SectionName}:{nameof(TailscaleOptions.AutoServe)}"]);
        Assert.Equal("3", config[$"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.MaxConcurrentInferenceTasks)}"]);
        Assert.Equal(nameof(LlmProviderType.Ollama), config[$"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.ProviderType)}"]);
        Assert.Equal("http://showcase-ollama:11434", config[$"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.Endpoint)}"]);

        // Explicit CLI / higher-precedence source wins over --showcase-dir
        Assert.Equal("Data Source=explicit_hangfire.db;", config["ConnectionStrings:HangfireConnection"]);
    }

    [Fact]
    public void ConfigureShowcase_WithoutDirectory_IsolatesLogsDirectoryToTemp()
    {
        var builder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogsDirectory"] = "logs"
            });

        var provider = ShowcaseHostConfigurator.ConfigureShowcase(builder, ["--showcase"], "Development");
        var config = builder.Build();

        Assert.True(provider.IsShowcaseEnabled);
        Assert.Null(provider.ShowcaseDirectory);
        var logsDir = config[HostLoggingConfigurator.LogsDirectoryConfigKey];
        Assert.False(string.IsNullOrWhiteSpace(logsDir));
        Assert.StartsWith(Path.GetTempPath(), logsDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConfigureShowcase_WithExplicitConfigPath_LoadsShowcaseConfigAndThrowsIfMissing()
    {
        var customConfigPath = Path.Combine(_tempDir, "showcase-config.json");
        File.WriteAllText(customConfigPath, """
        {
          "LlmProvider": { "DefaultModelId": "showcase-model-7b" }
        }
        """);

        var builder = new ConfigurationBuilder();
        var provider = ShowcaseHostConfigurator.ConfigureShowcase(
            builder,
            ["--showcase", "--showcase-config", customConfigPath],
            "Development");
        var config = builder.Build();

        Assert.True(provider.IsShowcaseEnabled);
        Assert.Equal("showcase-model-7b", config[$"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.DefaultModelId)}"]);

        var missingBuilder = new ConfigurationBuilder();
        Assert.Throws<FileNotFoundException>(() =>
            ShowcaseHostConfigurator.ConfigureShowcase(
                missingBuilder,
                ["--showcase", $"--showcase-config={Path.Combine(_tempDir, "missing.json")}"],
                "Development"));
    }

    [Fact]
    public void ConfigureShowcase_ExplicitConfigOverridesShowcaseDefaults_WhileCliWinsOverBoth()
    {
        var showcaseDir = Path.Combine(_tempDir, "bundle");
        Directory.CreateDirectory(showcaseDir);
        File.WriteAllText(Path.Combine(showcaseDir, ShowcaseOptions.DefaultOverlayFileName), """
        {
          "schemaVersion": 1,
          "gateway": { "providerType": "OllamaRouter", "baseUrl": "http://overlay-default:11434" }
        }
        """);

        File.WriteAllText(Path.Combine(_tempDir, "appsettings.json"), """
        {
          "Logging": { "LogsDirectory": "factory-logs" },
          "ConnectionStrings": { "DefaultConnection": "Data Source=nightcodeforge.db;" }
        }
        """);

        var customLogs = Path.Combine(_tempDir, "custom-showcase-logs");
        var customDb = Path.Combine(_tempDir, "custom-showcase.db");
        var customConfigPath = Path.Combine(_tempDir, "showcase-override.json");
        File.WriteAllText(customConfigPath, $$"""
        {
          "Logging": { "LogsDirectory": "{{customLogs.Replace("\\", "\\\\")}}" },
          "ConnectionStrings": { "DefaultConnection": "Data Source={{customDb.Replace("\\", "\\\\")}};" },
          "LlmProvider": { "Endpoint": "http://config-override:11434", "DefaultModelId": "from-showcase-config" }
        }
        """);

        var builder = new ConfigurationBuilder()
            .SetBasePath(_tempDir)
            .AddJsonFile("appsettings.json", optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LlmProvider:DefaultModelId"] = "from-cli-override"
            });

        ShowcaseHostConfigurator.ConfigureShowcase(
            builder,
            ["--showcase-dir", showcaseDir, "--showcase-config", customConfigPath],
            "Production");
        var config = builder.Build();

        // --showcase-config must override showcaseDefaults (LogsDirectory, DefaultConnection, Endpoint)
        Assert.Equal(customLogs, config[HostLoggingConfigurator.LogsDirectoryConfigKey]);
        Assert.Equal($"Data Source={customDb};", config["ConnectionStrings:DefaultConnection"]);
        Assert.Equal("http://config-override:11434", config[$"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.Endpoint)}"]);

        // Higher-precedence CLI / env overrides still win over --showcase-config
        Assert.Equal("from-cli-override", config[$"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.DefaultModelId)}"]);
    }

    [Fact]
    public void ConfigureShowcase_WithOverlayPathOptIn_AndExplicitDisabled_HonorsEnabledFlagAndValidatesExplicitOverlay()
    {
        var overlayPath = Path.Combine(_tempDir, "custom-overlay.json");
        File.WriteAllText(overlayPath, """
        {
          "schemaVersion": 1,
          "gateway": { "providerType": "OpenAiCompatible", "baseUrl": "https://showcase-openai.example/v1" }
        }
        """);

        // Showcase:OverlayPath alone activates showcase mode and populates OpenAiCompatible:Endpoint
        var optInBuilder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ShowcaseCommandLine.OverlayPathConfigKey] = overlayPath
            });

        var optInProvider = ShowcaseHostConfigurator.ConfigureShowcase(optInBuilder, Array.Empty<string>(), "Development");
        var optInConfig = optInBuilder.Build();
        var boundLlmOptions = optInConfig.GetSection(LlmProviderOptions.SectionName).Get<LlmProviderOptions>();

        Assert.True(optInProvider.IsShowcaseEnabled);
        Assert.Equal(LlmProviderType.OpenAiCompatible, boundLlmOptions!.ProviderType);
        Assert.Equal("https://showcase-openai.example/v1", boundLlmOptions.EffectiveEndpoint);

        // Explicit Showcase:Enabled = false keeps showcase mode disabled even if OverlayPath is set
        var disabledBuilder = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ShowcaseCommandLine.EnabledConfigKey] = "false",
                [ShowcaseCommandLine.OverlayPathConfigKey] = overlayPath
            });
        var disabledProvider = ShowcaseHostConfigurator.ConfigureShowcase(disabledBuilder, Array.Empty<string>(), "Development");
        Assert.False(disabledProvider.IsShowcaseEnabled);

        // Explicit missing --showcase-overlay fails fast with FileNotFoundException
        var missingOverlayBuilder = new ConfigurationBuilder();
        Assert.Throws<FileNotFoundException>(() =>
            ShowcaseHostConfigurator.ConfigureShowcase(
                missingOverlayBuilder,
                ["--showcase-overlay", Path.Combine(_tempDir, "missing-overlay.json")],
                "Development"));
    }

    [Theory]
    [InlineData("--showcase-dir")]
    [InlineData("--showcase-overlay")]
    [InlineData("--showcase-config")]
    public void ShowcaseCommandLine_WithMissingOrFlagLikePathValue_ThrowsArgumentException(string flag)
    {
        Assert.Throws<ArgumentException>(() => ShowcaseCommandLine.ToConfiguration([flag]));
        Assert.Throws<ArgumentException>(() => ShowcaseCommandLine.ToConfiguration([flag, "   "]));
        Assert.Throws<ArgumentException>(() => ShowcaseCommandLine.ToConfiguration([flag, "--urls", "http://127.0.0.1:5000"]));
        Assert.Throws<ArgumentException>(() => ShowcaseCommandLine.ToConfiguration([$"{flag}="]));
    }

    [Fact]
    public void ShowcaseCommandLine_StripArguments_RemovesCustomFlagsAndPreservesHostUrlsWithUnixPaths()
    {
        var strippedLinux = ShowcaseCommandLine.StripArguments(
        [
            "--showcase",
            "--showcase-dir", "/tmp/ncf-showcase-host/bundle",
            "--showcase-overlay=/tmp/ncf-showcase-host/overlay.json",
            "--showcase-config", "/tmp/ncf-showcase-host/config.json",
            "--urls", "http://127.0.0.1:42231",
            "--contentRoot", "/tmp/ncf-content"
        ]);

        Assert.Equal(
            ["--urls", "http://127.0.0.1:42231", "--contentRoot", "/tmp/ncf-content"],
            strippedLinux);

        var linuxConfig = new ConfigurationBuilder()
            .AddCommandLine(strippedLinux)
            .Build();
        Assert.Equal("http://127.0.0.1:42231", linuxConfig["urls"]);
        Assert.Equal("/tmp/ncf-content", linuxConfig["contentRoot"]);

        var strippedFlagBeforeUrls = ShowcaseCommandLine.StripArguments(
            ["--showcase", "--urls", "http://127.0.0.1:5005"]);
        var flagBeforeUrlsConfig = new ConfigurationBuilder()
            .AddCommandLine(strippedFlagBeforeUrls)
            .Build();
        Assert.Equal("http://127.0.0.1:5005", flagBeforeUrlsConfig["urls"]);
    }

    [Fact]
    public void ShowcaseCommandLine_StripArguments_HandlesMissingValuesCaseInsensitivityAndCombinedTailscaleFlags()
    {
        var stripped = TailscaleCommandLine.StripArguments(ShowcaseCommandLine.StripArguments(
        [
            "--SHOWCASE",
            "--Showcase-Dir", "--urls", "http://127.0.0.1:5005",
            "--showcase-overlay=",
            "--Tailscale-Service=svc:demo",
            "--tailscale-port", "8443",
            "--contentRoot", "/tmp/ncf-content"
        ]));

        Assert.Equal(
            ["--urls", "http://127.0.0.1:5005", "--contentRoot", "/tmp/ncf-content"],
            stripped);

        var config = new ConfigurationBuilder()
            .AddCommandLine(stripped)
            .Build();
        Assert.Equal("http://127.0.0.1:5005", config["urls"]);
        Assert.Equal("/tmp/ncf-content", config["contentRoot"]);
    }

    [Fact]
    public void ShowcaseCommandLine_NullArgs_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ShowcaseCommandLine.ToConfiguration(null!));
        Assert.Throws<ArgumentNullException>(() => ShowcaseCommandLine.StripArguments(null!));
    }

    [Fact]
    public async Task ShowcaseTailscaleConfigurationWriter_BlocksWrites()
    {
        var writer = new ShowcaseTailscaleConfigurationWriter(NullLogger<ShowcaseTailscaleConfigurationWriter>.Instance);
        await Assert.ThrowsAsync<ShowcaseReadOnlyOperationException>(() =>
            writer.SaveTailscaleOptionsAsync(new TailscaleOptions { AutoServe = true }));
    }
}
