using System.Diagnostics;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Web.Tests.E2E;

/// <summary>
/// Resolved LLM provider and model settings applied to E2E test web hosts.
/// </summary>
public sealed record E2ELlmSettings(
    LlmProviderType ProviderType,
    string Endpoint,
    string ModelId,
    string ExpertHarnessId);

/// <summary>
/// Centralized, single-place LLM configuration for E2E tests.
/// Ensures E2E runs target local <see cref="LlmProviderType.OllamaRouter"/> with
/// <see cref="DefaultModelId"/> across all agent roles instead of falling back to cloud models
/// when shipping appsettings.json omits a default model.
/// </summary>
public static class E2ELlmConfiguration
{
    public const LlmProviderType DefaultProviderType = LlmProviderType.OllamaRouter;
    public const string DefaultEndpoint = LlmProviderOptions.DefaultEndpoint;
    public const string DefaultModelId = "Qwen4-35B-A3B:latest";
    public const string DefaultExpertHarnessId = StandardHarnessIds.Crucible;

    public const string ProviderTypeEnvironmentVariable = "NCF_E2E_LLM_PROVIDER";
    public const string EndpointEnvironmentVariable = "NCF_E2E_LLM_ENDPOINT";
    public const string ModelIdEnvironmentVariable = "NCF_E2E_LLM_MODEL";

    private const string EnvSeparator = "__";
    private const string ColonSeparator = ":";

    /// <summary>
    /// Resolves effective E2E LLM settings from centralized defaults and optional
    /// <c>NCF_E2E_LLM_*</c> environment overrides.
    /// </summary>
    public static E2ELlmSettings Resolve(Func<string, string?>? environmentReader = null)
    {
        var readEnv = environmentReader ?? Environment.GetEnvironmentVariable;

        var providerType = DefaultProviderType;
        var rawProvider = readEnv(ProviderTypeEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(rawProvider))
        {
            if (!Enum.TryParse<LlmProviderType>(rawProvider.Trim(), ignoreCase: true, out var parsedProvider) ||
                !Enum.IsDefined(parsedProvider))
            {
                var validValues = string.Join(", ", Enum.GetNames<LlmProviderType>());
                throw new InvalidOperationException(
                    $"Invalid value '{rawProvider}' for environment variable '{ProviderTypeEnvironmentVariable}'. Valid values: {validValues}.");
            }

            providerType = parsedProvider;
        }

        var rawEndpoint = readEnv(EndpointEnvironmentVariable);
        var endpoint = !string.IsNullOrWhiteSpace(rawEndpoint) ? rawEndpoint.Trim() : DefaultEndpoint;

        var rawModel = readEnv(ModelIdEnvironmentVariable);
        var modelId = !string.IsNullOrWhiteSpace(rawModel) ? rawModel.Trim() : DefaultModelId;

        return new E2ELlmSettings(
            ProviderType: providerType,
            Endpoint: endpoint,
            ModelId: modelId,
            ExpertHarnessId: DefaultExpertHarnessId);
    }

    /// <summary>
    /// Strips any inherited <c>LlmProvider</c> environment overrides and applies the resolved
    /// E2E LLM configuration onto <paramref name="processStartInfo"/>.
    /// </summary>
    public static E2ELlmSettings ApplyTo(ProcessStartInfo processStartInfo, E2ELlmSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(processStartInfo);
        var effectiveSettings = settings ?? Resolve();
        ApplyToEnvironment(processStartInfo.Environment, effectiveSettings);
        return effectiveSettings;
    }

    /// <summary>
    /// Strips any inherited <c>LlmProvider</c> environment overrides and applies the resolved
    /// E2E LLM configuration onto <paramref name="environment"/>.
    /// </summary>
    public static void ApplyToEnvironment(IDictionary<string, string?> environment, E2ELlmSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var effectiveSettings = settings ?? Resolve();

        var envPrefix = $"{LlmProviderOptions.SectionName}{EnvSeparator}";
        var colonPrefix = $"{LlmProviderOptions.SectionName}{ColonSeparator}";
        var inheritedKeys = environment.Keys
            .Where(key =>
                key.StartsWith(envPrefix, StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith(colonPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var key in inheritedKeys)
        {
            environment.Remove(key);
        }

        environment[$"{envPrefix}{nameof(LlmProviderOptions.ProviderType)}"] = effectiveSettings.ProviderType.ToString();
        environment[$"{envPrefix}{nameof(LlmProviderOptions.Endpoint)}"] = effectiveSettings.Endpoint;
        environment[$"{envPrefix}{nameof(LlmProviderOptions.DefaultModelId)}"] = effectiveSettings.ModelId;
        environment[$"{envPrefix}{nameof(LlmProviderOptions.CoderModelId)}"] = effectiveSettings.ModelId;
        environment[$"{envPrefix}{nameof(LlmProviderOptions.ArchitectModelId)}"] = effectiveSettings.ModelId;
        environment[$"{envPrefix}{nameof(LlmProviderOptions.ExpertModelId)}"] = effectiveSettings.ModelId;
        environment[$"{envPrefix}{nameof(LlmProviderOptions.ExpertHarnessId)}"] = effectiveSettings.ExpertHarnessId;
    }

    /// <summary>
    /// Formats a concise single-line summary of the active E2E LLM settings for test logs.
    /// </summary>
    public static string Describe(E2ELlmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return $"ProviderType={settings.ProviderType}, Endpoint={settings.Endpoint}, Model={settings.ModelId}, ExpertHarness={settings.ExpertHarnessId}";
    }
}
