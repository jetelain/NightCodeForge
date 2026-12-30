using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Core.Services.Security;

/// <summary>
/// DB-free singleton persisting opt-in container egress configuration atomically to
/// <c>~/.nightcodeforge/container-egress.json</c>.
/// </summary>
public sealed class ContainerEgressSettingsService : IContainerEgressSettingsService
{
    private const string TempFileExtension = ".tmp";
    private const int WriteBufferSize = 4096;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _configFilePath;
    private readonly ContainerEgressOptions _defaults;
    private readonly IEnvoyConfigGenerator _configGenerator;
    private readonly ILogger<ContainerEgressSettingsService> _logger;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private ContainerEgressOptions? _cachedConfig;

    public event Action<ContainerEgressOptions>? OnConfigChanged;

    public ContainerEgressSettingsService(
        IOptions<ContainerEgressOptions> defaults,
        IEnvoyConfigGenerator configGenerator,
        ILogger<ContainerEgressSettingsService> logger)
        : this(ResolveDefaultConfigFilePath(), defaults, configGenerator, logger)
    {
    }

    internal ContainerEgressSettingsService(
        string configFilePath,
        IOptions<ContainerEgressOptions> defaults,
        IEnvoyConfigGenerator configGenerator,
        ILogger<ContainerEgressSettingsService> logger)
    {
        if (string.IsNullOrWhiteSpace(configFilePath))
        {
            throw new ContainerEgressConfigurationException("Container egress config file path cannot be empty.");
        }

        _configFilePath = Path.GetFullPath(configFilePath);
        _defaults = (defaults ?? throw new ArgumentNullException(nameof(defaults))).Value
            ?? throw new ContainerEgressConfigurationException("ContainerEgressOptions value cannot be null.");
        _configGenerator = configGenerator ?? throw new ArgumentNullException(nameof(configGenerator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _configGenerator.ValidateOptions(_defaults);
    }

    public string GetConfigFilepath() => _configFilePath;

    public ContainerEgressOptions GetConfig()
    {
        _ioLock.Wait();
        try
        {
            if (_cachedConfig is not null)
            {
                return _cachedConfig.Clone();
            }

            var loaded = ReadConfigUnlocked();
            _cachedConfig = loaded.Clone();
            return loaded;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<ContainerEgressOptions> GetConfigAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedConfig is not null)
            {
                return _cachedConfig.Clone();
            }

            var loaded = await ReadConfigUnlockedAsync(ct).ConfigureAwait(false);
            _cachedConfig = loaded.Clone();
            return loaded;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveConfigAsync(ContainerEgressOptions config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        _configGenerator.ValidateOptions(config);

        var normalized = NormalizeConfig(config);
        var json = JsonSerializer.Serialize(normalized, SerializerOptions);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_configFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = $"{_configFilePath}.{Guid.NewGuid():N}{TempFileExtension}";
            try
            {
                await using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: WriteBufferSize,
                    useAsync: true))
                await using (var writer = new StreamWriter(stream))
                {
                    await writer.WriteAsync(json.AsMemory(), ct).ConfigureAwait(false);
                    await writer.FlushAsync(ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _configFilePath, overwrite: true);
                _cachedConfig = normalized.Clone();
                _logger.LogInformation(
                    "Saved container egress configuration to '{ConfigPath}' (Enabled={Enabled}, Profile={Profile}, Mode={Mode}, CustomDomainCount={DomainCount}).",
                    _configFilePath,
                    normalized.Enabled,
                    normalized.Profile,
                    normalized.RedirectionMode,
                    normalized.AllowedDomains.Count);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                throw;
            }
        }
        finally
        {
            _ioLock.Release();
        }

        OnConfigChanged?.Invoke(normalized.Clone());
    }

    private ContainerEgressOptions ReadConfigUnlocked()
    {
        if (!File.Exists(_configFilePath))
        {
            return _defaults.Clone();
        }

        string json;
        try
        {
            json = File.ReadAllText(_configFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ContainerEgressConfigurationException(
                $"Failed to read container egress configuration file '{_configFilePath}': {ex.Message}",
                ex);
        }

        return DeserializeAndValidate(json);
    }

    private async Task<ContainerEgressOptions> ReadConfigUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_configFilePath))
        {
            return _defaults.Clone();
        }

        string json;
        try
        {
            json = await File.ReadAllTextAsync(_configFilePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ContainerEgressConfigurationException(
                $"Failed to read container egress configuration file '{_configFilePath}': {ex.Message}",
                ex);
        }

        return DeserializeAndValidate(json);
    }

    private ContainerEgressOptions DeserializeAndValidate(string json)
    {
        ContainerEgressOptions? config;
        try
        {
            config = JsonSerializer.Deserialize<ContainerEgressOptions>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new ContainerEgressConfigurationException(
                $"Malformed JSON in container egress configuration file '{_configFilePath}': {ex.Message}",
                ex);
        }

        if (config is null)
        {
            throw new ContainerEgressConfigurationException(
                $"Container egress configuration file '{_configFilePath}' deserialized to null.");
        }

        _configGenerator.ValidateOptions(config);
        return config;
    }

    private static ContainerEgressOptions NormalizeConfig(ContainerEgressOptions config) => new()
    {
        Enabled = config.Enabled,
        Profile = config.Profile,
        RedirectionMode = config.RedirectionMode,
        AllowedDomains = config.AllowedDomains
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(),
        EnterpriseIntranetDomains = config.EnterpriseIntranetDomains
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(),
        EnvoyImage = config.EnvoyImage.Trim(),
        IptablesInitImage = string.IsNullOrWhiteSpace(config.IptablesInitImage) ? null : config.IptablesInitImage.Trim()
    };

    private static string ResolveDefaultConfigFilePath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            throw new ContainerEgressConfigurationException(
                "Unable to resolve user profile directory for container-egress.json.");
        }

        return Path.Combine(
            userProfile,
            ContainerEgressConstants.ConfigDirectoryName,
            ContainerEgressConstants.ConfigFileName);
    }

    private void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Failed to clean up temporary container egress config file '{TempPath}'.", tempPath);
        }
    }
}
