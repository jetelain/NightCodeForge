using System.Globalization;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Configuration.Memory;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Web.Lifecycle;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Showcase;

/// <summary>
/// Configures isolated configuration precedence, SQLite paths, log directories, and overlay loading
/// when Frozen Showcase Host Mode is enabled.
/// </summary>
public static class ShowcaseHostConfigurator
{
    private const string DefaultConnectionKey = "ConnectionStrings:DefaultConnection";
    private const string HangfireConnectionKey = "ConnectionStrings:HangfireConnection";
    private const string TailscaleAutoServeKey = $"{TailscaleOptions.SectionName}:{nameof(TailscaleOptions.AutoServe)}";
    private const string LlmMaxConcurrentKey = $"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.MaxConcurrentInferenceTasks)}";
    private const string LlmProviderTypeKey = $"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.ProviderType)}";
    private const string LlmEndpointKey = $"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.Endpoint)}";
    private const string LlmOpenAiEndpointKey = $"{LlmProviderOptions.SectionName}:{nameof(LlmProviderOptions.OpenAiCompatible)}:{nameof(OpenAiCompatibleOptions.Endpoint)}";

    public static IShowcaseOverlayProvider ConfigureShowcase(WebApplicationBuilder builder, string[] args)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(args);
        return ConfigureShowcase(builder.Configuration, args, builder.Environment.EnvironmentName);
    }

    public static IShowcaseOverlayProvider ConfigureShowcase(
        IConfigurationBuilder configuration,
        string[] args,
        string? environmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(args);

        var cliValues = ShowcaseCommandLine.ToConfiguration(args);
        var currentConfig = (configuration as IConfiguration) ?? configuration.Build();

        var explicitEnabled = TryResolveBool(cliValues, currentConfig, ShowcaseCommandLine.EnabledConfigKey);
        if (explicitEnabled == false)
        {
            return ShowcaseOverlayProvider.Disabled;
        }

        var rawDirectory = ResolveString(cliValues, currentConfig, ShowcaseCommandLine.DirectoryConfigKey);
        var rawOverlayPath = ResolveString(cliValues, currentConfig, ShowcaseCommandLine.OverlayPathConfigKey);
        if (explicitEnabled != true &&
            string.IsNullOrWhiteSpace(rawDirectory) &&
            string.IsNullOrWhiteSpace(rawOverlayPath))
        {
            return ShowcaseOverlayProvider.Disabled;
        }

        var showcaseDirectory = !string.IsNullOrWhiteSpace(rawDirectory)
            ? Path.GetFullPath(rawDirectory)
            : null;

        var overlayPath = !string.IsNullOrWhiteSpace(rawOverlayPath)
            ? Path.GetFullPath(rawOverlayPath)
            : (showcaseDirectory != null
                ? Path.Combine(showcaseDirectory, ShowcaseOptions.DefaultOverlayFileName)
                : null);

        if (!string.IsNullOrWhiteSpace(rawOverlayPath) && !File.Exists(overlayPath))
        {
            throw new FileNotFoundException($"Explicit showcase overlay file was not found: '{overlayPath}'.", overlayPath);
        }

        var rawConfigPath = ResolveString(cliValues, currentConfig, ShowcaseCommandLine.ConfigPathConfigKey);
        var overlay = ShowcaseOverlayLoader.LoadIfExists(overlayPath);

        // Layer showcase defaults and optional explicit showcase config right after appsettings.{Env}.json
        // in a single batch so showcaseConfig overrides showcaseDefaults while env vars and CLI still win.
        var showcaseDefaults = BuildShowcaseDefaults(showcaseDirectory, overlayPath, overlay);
        var layeredSources = new List<IConfigurationSource>
        {
            new MemoryConfigurationSource { InitialData = showcaseDefaults }
        };

        if (!string.IsNullOrWhiteSpace(rawConfigPath))
        {
            var fullConfigPath = Path.GetFullPath(rawConfigPath);
            if (!File.Exists(fullConfigPath))
            {
                throw new FileNotFoundException($"Explicit showcase configuration file was not found: '{fullConfigPath}'.", fullConfigPath);
            }

            var configSource = new JsonConfigurationSource
            {
                Path = fullConfigPath,
                Optional = false,
                ReloadOnChange = false
            };
            configSource.ResolveFileProvider();
            layeredSources.Add(configSource);
        }

        HostConfigurationSources.InsertAfterAppsettingsAnchor(
            configuration,
            layeredSources,
            environmentName);

        if (cliValues.Count > 0)
        {
            configuration.AddInMemoryCollection(cliValues);
        }

        return new ShowcaseOverlayProvider(
            isShowcaseEnabled: true,
            showcaseDirectory: showcaseDirectory,
            overlayPath: overlayPath,
            currentOverlay: overlay);
    }

    private static Dictionary<string, string?> BuildShowcaseDefaults(
        string? showcaseDirectory,
        string? overlayPath,
        ShowcaseOverlay? overlay)
    {
        var defaults = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [ShowcaseCommandLine.EnabledConfigKey] = bool.TrueString,
            [TailscaleAutoServeKey] = bool.FalseString
        };

        if (showcaseDirectory != null)
        {
            var mainDbPath = Path.Combine(showcaseDirectory, ShowcaseOptions.DefaultMainDbFileName);
            var hangfireDbPath = Path.Combine(showcaseDirectory, ShowcaseOptions.DefaultHangfireDbFileName);
            var logsPath = Path.Combine(showcaseDirectory, ShowcaseOptions.DefaultLogsDirectoryName);

            defaults[ShowcaseCommandLine.DirectoryConfigKey] = showcaseDirectory;
            defaults[DefaultConnectionKey] = $"Data Source={mainDbPath};Default Timeout={AppDbContext.SqliteBusyTimeoutSeconds};";
            defaults[HangfireConnectionKey] = $"Data Source={hangfireDbPath};";
            defaults[HostLoggingConfigurator.LogsDirectoryConfigKey] = logsPath;
        }
        else
        {
            defaults[HostLoggingConfigurator.LogsDirectoryConfigKey] = Path.Combine(
                Path.GetTempPath(),
                ShowcaseOptions.DefaultTempFolderName,
                $"run-{Environment.ProcessId}-{Guid.NewGuid():N}",
                ShowcaseOptions.DefaultLogsDirectoryName);
        }

        if (!string.IsNullOrWhiteSpace(overlayPath))
        {
            defaults[ShowcaseCommandLine.OverlayPathConfigKey] = overlayPath;
        }

        if (overlay?.Worker?.ConfiguredWorkerCount is int workerCount && workerCount > 0)
        {
            defaults[LlmMaxConcurrentKey] = workerCount.ToString(CultureInfo.InvariantCulture);
        }

        if (overlay?.Gateway?.ProviderType is { } providerType)
        {
            defaults[LlmProviderTypeKey] = providerType.ToString();
        }

        if (!string.IsNullOrWhiteSpace(overlay?.Gateway?.BaseUrl))
        {
            defaults[LlmEndpointKey] = overlay.Gateway.BaseUrl;
            if (overlay.Gateway.ProviderType == LlmProviderType.OpenAiCompatible)
            {
                defaults[LlmOpenAiEndpointKey] = overlay.Gateway.BaseUrl;
            }
        }

        return defaults;
    }

    private static bool? TryResolveBool(IReadOnlyDictionary<string, string?> cliValues, IConfiguration config, string key)
    {
        if (cliValues.TryGetValue(key, out var cliVal) && bool.TryParse(cliVal, out var parsedCli))
        {
            return parsedCli;
        }

        return bool.TryParse(config[key], out var parsedConfig) ? parsedConfig : null;
    }

    private static string? ResolveString(IReadOnlyDictionary<string, string?> cliValues, IConfiguration config, string key)
    {
        if (cliValues.TryGetValue(key, out var cliVal) && !string.IsNullOrWhiteSpace(cliVal))
        {
            return cliVal;
        }

        var configVal = config[key];
        return string.IsNullOrWhiteSpace(configVal) ? null : configVal;
    }
}
