using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.Compaction;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests.Services;

public class LlmStartupWarmupCoordinatorTests
{
    [Fact]
    public async Task WarmupCatalogAndResolveDefaultsAsync_WhenOpenAiCompatibleWithDefaultModelSet_StillWarmsAllowlistCache()
    {
        var cache = new OpenAiModelAllowlistCache();
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var models = new List<AvailableModelInfo>
                {
                    new("openai/gpt-4o", "GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible)
                };
                cache.SetDiscoveredModels(models);
                return models;
            });

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        using var sp = services.BuildServiceProvider();

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o"
        };

        await LlmStartupWarmupCoordinator.WarmupCatalogAndResolveDefaultsAsync(
            sp,
            options,
            NullLogger.Instance);

        catalogMock.Verify(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(cache.IsModelAllowed("openai/gpt-4o"));
    }

    [Fact]
    public async Task WarmupCatalogAndResolveDefaultsAsync_WhenDefaultModelSetAndCatalogDoesNotMutateCache_PopulatesAllowlistCache()
    {
        var cache = new OpenAiModelAllowlistCache();
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<AvailableModelInfo>
            {
                new("openai/gpt-4o", "GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible)
            });

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        services.AddSingleton<IOpenAiModelAllowlistCache>(cache);
        using var sp = services.BuildServiceProvider();

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o"
        };

        await LlmStartupWarmupCoordinator.WarmupCatalogAndResolveDefaultsAsync(
            sp,
            options,
            NullLogger.Instance);

        Assert.True(cache.IsModelAllowed("openai/gpt-4o"));
    }

    [Fact]
    public async Task WarmupCatalogAndResolveDefaultsAsync_WhenDefaultModelUnset_ResolvesDefaultAndWarmsCache()
    {
        var cache = new OpenAiModelAllowlistCache();
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetDefaultModelAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var model = new AvailableModelInfo("deepseek/deepseek-chat", "DeepSeek Chat", 65536, ProviderType: LlmProviderType.OpenAiCompatible);
                cache.SetDiscoveredModels([model]);
                return model;
            });

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        using var sp = services.BuildServiceProvider();

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = null
        };

        await LlmStartupWarmupCoordinator.WarmupCatalogAndResolveDefaultsAsync(
            sp,
            options,
            NullLogger.Instance);

        Assert.Equal("deepseek/deepseek-chat", options.DefaultModelId);
        Assert.True(cache.IsModelAllowed("deepseek/deepseek-chat"));
    }

    [Fact]
    public async Task WarmupCatalogAndResolveDefaultsAsync_WhenEndpointUnreachable_LogsWarningWithoutCrashing()
    {
        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Remote endpoint unreachable"));

        var services = new ServiceCollection();
        services.AddSingleton(catalogMock.Object);
        using var sp = services.BuildServiceProvider();

        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o"
        };

        var exception = await Record.ExceptionAsync(() =>
            LlmStartupWarmupCoordinator.WarmupCatalogAndResolveDefaultsAsync(
                sp,
                options,
                NullLogger.Instance));

        Assert.Null(exception);
    }

    [Fact]
    public void ShippingAppsettingsAndDefaultOptions_ContainNoDeveloperLocalModelOrOversizedContext()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var appsettingsPath = Path.Combine(repoRoot, "src", "NightCodeForge.Web", "appsettings.json");
        Assert.True(File.Exists(appsettingsPath), $"Expected appsettings.json at {appsettingsPath}");

        var json = File.ReadAllText(appsettingsPath);
        Assert.DoesNotContain("Qwen4-35B-A3B", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("225280", json, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(json);
        var llmProvider = doc.RootElement.GetProperty("LlmProvider");
        Assert.False(llmProvider.TryGetProperty("ModelId", out _));
        Assert.False(llmProvider.TryGetProperty("DefaultModelId", out _));
        Assert.Equal(32768, llmProvider.GetProperty("ContextWindowTokens").GetInt32());

        Assert.Equal(32768, LlmProviderOptions.DefaultContextWindowTokens);
        Assert.Equal(32768, new OpenAiCompatibleOptions().DefaultDiscoveredContextTokens);
        Assert.Equal(32768, new CrucibleCompactionOptions().ContextWindowTokens);
    }
}
