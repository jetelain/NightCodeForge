using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests.E2E;

public class E2ELlmConfigurationTests
{
    [Fact]
    public void Resolve_WithNoOverrides_DefaultsToOllamaRouterAndQwen4Model()
    {
        var settings = E2ELlmConfiguration.Resolve(_ => null);

        Assert.Equal(LlmProviderType.OllamaRouter, settings.ProviderType);
        Assert.Equal("http://localhost:11434", settings.Endpoint);
        Assert.Equal("Qwen4-35B-A3B:latest", settings.ModelId);
        Assert.Equal(StandardHarnessIds.Crucible, settings.ExpertHarnessId);
    }

    [Fact]
    public void Resolve_WithEnvironmentOverrides_AppliesCustomValues()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [E2ELlmConfiguration.ProviderTypeEnvironmentVariable] = "Ollama",
            [E2ELlmConfiguration.EndpointEnvironmentVariable] = "  http://127.0.0.1:22434  ",
            [E2ELlmConfiguration.ModelIdEnvironmentVariable] = "  qwen3:32b  "
        };

        var settings = E2ELlmConfiguration.Resolve(key => env.TryGetValue(key, out var val) ? val : null);

        Assert.Equal(LlmProviderType.Ollama, settings.ProviderType);
        Assert.Equal("http://127.0.0.1:22434", settings.Endpoint);
        Assert.Equal("qwen3:32b", settings.ModelId);
        Assert.Equal(StandardHarnessIds.Crucible, settings.ExpertHarnessId);
    }

    [Fact]
    public void Resolve_WithInvalidProviderOverride_ThrowsInvalidOperationException()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            [E2ELlmConfiguration.ProviderTypeEnvironmentVariable] = "NotARealProvider"
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            E2ELlmConfiguration.Resolve(key => env.TryGetValue(key, out var val) ? val : null));

        Assert.Contains(E2ELlmConfiguration.ProviderTypeEnvironmentVariable, ex.Message);
    }

    [Fact]
    public void ApplyToEnvironment_StripsInheritedLlmProviderSettingsAndSetsAllRoles()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["LlmProvider__ProviderType"] = "OpenAiCompatible",
            ["LlmProvider__OpenAiCompatible__ApiKey"] = "sk-secret",
            ["LlmProvider__OpenAiCompatible__Endpoint"] = "https://openrouter.ai/api/v1",
            ["LlmProvider__ModelId"] = "glm-5.3-flash:cloud",
            ["LlmProvider:ExpertHarnessId"] = "acp"
        };

        var settings = E2ELlmConfiguration.Resolve(_ => null);
        E2ELlmConfiguration.ApplyToEnvironment(env, settings);

        Assert.Equal("Development", env["ASPNETCORE_ENVIRONMENT"]);
        Assert.False(env.ContainsKey("LlmProvider__OpenAiCompatible__ApiKey"));
        Assert.False(env.ContainsKey("LlmProvider__OpenAiCompatible__Endpoint"));
        Assert.False(env.ContainsKey("LlmProvider__ModelId"));
        Assert.False(env.ContainsKey("LlmProvider:ExpertHarnessId"));

        Assert.Equal("OllamaRouter", env["LlmProvider__ProviderType"]);
        Assert.Equal("http://localhost:11434", env["LlmProvider__Endpoint"]);
        Assert.Equal("Qwen4-35B-A3B:latest", env["LlmProvider__DefaultModelId"]);
        Assert.Equal("Qwen4-35B-A3B:latest", env["LlmProvider__CoderModelId"]);
        Assert.Equal("Qwen4-35B-A3B:latest", env["LlmProvider__ArchitectModelId"]);
        Assert.Equal("Qwen4-35B-A3B:latest", env["LlmProvider__ExpertModelId"]);
        Assert.Equal(StandardHarnessIds.Crucible, env["LlmProvider__ExpertHarnessId"]);
    }

    [Fact]
    public async Task BoundConfigurationLayeredOverShippingAppsettings_SeedsAllGlobalProfilesWithE2EModelAndSkipsCatalogDefaultPick()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var appsettingsPath = Path.Combine(repoRoot, "src", "NightCodeForge.Web", "appsettings.json");
        Assert.True(File.Exists(appsettingsPath), $"Expected appsettings.json at {appsettingsPath}");

        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var settings = E2ELlmConfiguration.Resolve(_ => null);
        E2ELlmConfiguration.ApplyToEnvironment(env, settings);

        var translatedEnvConfig = env.ToDictionary(
            kvp => kvp.Key.Replace("__", ":", StringComparison.Ordinal),
            kvp => kvp.Value,
            StringComparer.OrdinalIgnoreCase);

        var config = new ConfigurationBuilder()
            .AddJsonFile(appsettingsPath, optional: false)
            .AddInMemoryCollection(translatedEnvConfig)
            .Build();

        var llmOptions = config.GetSection(LlmProviderOptions.SectionName).Get<LlmProviderOptions>();
        Assert.NotNull(llmOptions);
        Assert.Equal(LlmProviderType.OllamaRouter, llmOptions.ProviderType);
        Assert.Equal("http://localhost:11434", llmOptions.Endpoint);
        Assert.Equal("Qwen4-35B-A3B:latest", llmOptions.DefaultModelId);
        Assert.Equal("Qwen4-35B-A3B:latest", llmOptions.CoderModelId);
        Assert.Equal("Qwen4-35B-A3B:latest", llmOptions.ArchitectModelId);
        Assert.Equal("Qwen4-35B-A3B:latest", llmOptions.ExpertModelId);
        Assert.Equal(StandardHarnessIds.Crucible, llmOptions.ExpertHarnessId);

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetDefaultModelAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AvailableModelInfo("glm-5.3-flash:cloud", "GLM 5.3 Flash", 131072, ProviderType: LlmProviderType.OllamaRouter));

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        await using var sp = services.BuildServiceProvider();

        await LlmStartupWarmupCoordinator.WarmupCatalogAndResolveDefaultsAsync(
            sp,
            llmOptions,
            NullLogger.Instance);

        catalogMock.Verify(c => c.GetDefaultModelAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("Qwen4-35B-A3B:latest", llmOptions.DefaultModelId);

        var profiles = AgentProfile.CreateStandardGlobalProfiles(llmOptions);
        Assert.Equal(5, profiles.Count);
        Assert.Contains(profiles, p => p.Id == StandardStageIds.Triage);
        Assert.Contains(profiles, p => p.Id == StandardStageIds.Ideation);
        Assert.Contains(profiles, p => p.Id == StandardStageIds.TaskReview);
        Assert.Contains(profiles, p => p.Id == StandardStageIds.Implementation);
        Assert.Contains(profiles, p => p.Id == StandardStageIds.CodeReviewAndFix);

        foreach (var profile in profiles)
        {
            Assert.Equal("Qwen4-35B-A3B:latest", profile.ModelName);
            if (profile.DifficultyOverrides != null)
            {
                foreach (var (_, stageOverride) in profile.DifficultyOverrides)
                {
                    Assert.NotNull(stageOverride);
                    Assert.Equal("Qwen4-35B-A3B:latest", stageOverride.ModelName);
                    Assert.Equal(StandardHarnessIds.Crucible, stageOverride.HarnessId);
                }
            }
        }
    }
}
