using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Infrastructure.Inference;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public class NoOpModelPreloadServiceTests
{
    [Fact]
    public async Task PreloadModelAsync_ReturnsTrueWithoutNetworkCall()
    {
        var service = new NoOpModelPreloadService();
        var result = await service.PreloadModelAsync("test-model", new ModelPreloadOptions());
        Assert.True(result.Success);
        Assert.True(result.LoadAccepted);
    }

    [Theory]
    [InlineData(LlmProviderType.Ollama, typeof(OllamaModelPreloadService))]
    [InlineData(LlmProviderType.OllamaRouter, typeof(OllamaRouterModelPreloadService))]
    [InlineData(LlmProviderType.OpenAiCompatible, typeof(NoOpModelPreloadService))]
    public void AddNightCodeForgeInference_RegistersExpectedPreloadServiceForProvider(LlmProviderType providerType, Type expectedImplementationType)
    {
        var services = CreateInferenceServices(providerType);

        using var provider = services.BuildServiceProvider();
        var preloadService = provider.GetRequiredService<ILlmModelPreloadService>();

        Assert.IsType(expectedImplementationType, preloadService);
    }

    [Theory]
    [InlineData(LlmProviderType.Ollama, typeof(OllamaModelPreloadService))]
    [InlineData(LlmProviderType.OllamaRouter, typeof(OllamaRouterModelPreloadService))]
    public void AddNightCodeForgeInference_ConfiguresExtendedTimeoutOnPreloadHttpClient(LlmProviderType providerType, Type expectedImplementationType)
    {
        var services = CreateInferenceServices(providerType);
        HttpClient? capturedClient = null;
        services.AddHttpClient(nameof(ILlmModelPreloadService))
            .ConfigureHttpClient(client => capturedClient = client);

        using var provider = services.BuildServiceProvider();
        var preloadService = provider.GetRequiredService<ILlmModelPreloadService>();

        Assert.IsType(expectedImplementationType, preloadService);
        Assert.NotNull(capturedClient);
        Assert.Equal(TimeSpan.FromMinutes(10), capturedClient.Timeout);
        Assert.Equal(InferenceServiceCollectionExtensions.ModelPreloadHttpTimeout, capturedClient.Timeout);
    }

    [Theory]
    [InlineData(LlmProviderType.Ollama, 20.0, 20.0)]
    [InlineData(LlmProviderType.OllamaRouter, 20.0, 20.0)]
    [InlineData(LlmProviderType.Ollama, 0.5, 1.0)]
    [InlineData(LlmProviderType.OllamaRouter, 0.0, 10.0)]
    [InlineData(LlmProviderType.Ollama, -5.0, 10.0)]
    [InlineData(LlmProviderType.OllamaRouter, double.NaN, 10.0)]
    [InlineData(LlmProviderType.Ollama, double.PositiveInfinity, 10.0)]
    [InlineData(LlmProviderType.OllamaRouter, 100_000.0, 35_791.0)]
    public void AddNightCodeForgeInference_HonorsConfiguredRequestTimeoutMinutesOnPreloadHttpClient(
        LlmProviderType providerType,
        double configuredMinutes,
        double expectedMinutes)
    {
        var services = CreateInferenceServices(providerType);
        services.Configure<LlmEndpointOptions>(options => options.RequestTimeoutMinutes = configuredMinutes);

        HttpClient? capturedClient = null;
        services.AddHttpClient(nameof(ILlmModelPreloadService))
            .ConfigureHttpClient(client => capturedClient = client);

        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<ILlmModelPreloadService>();

        Assert.NotNull(capturedClient);
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), capturedClient.Timeout);
    }

    [Theory]
    [InlineData(LlmProviderType.Ollama)]
    [InlineData(LlmProviderType.OllamaRouter)]
    public async Task AddNightCodeForgeInference_PreloadHttpPipelineRetriesTransientErrorsAndIgnoresGlobalPerAttemptTimeout(
        LlmProviderType providerType)
    {
        var perAttemptTimeout = TimeSpan.FromSeconds(15);
        var timeProvider = new RejectPerAttemptTimerTimeProvider(perAttemptTimeout);
        var services = CreateInferenceServices(providerType, timeProvider);
        services.Configure<RetryPolicyOptions>(options =>
        {
            options.MaxRetries = 2;
            options.BaseDelay = TimeSpan.Zero;
            options.MaxDelay = TimeSpan.Zero;
            options.PerAttemptTimeout = perAttemptTimeout;
        });

        int attempts = 0;
        services.AddHttpClient(nameof(ILlmModelPreloadService))
            .ConfigurePrimaryHttpMessageHandler(() => new StubHttpHandler(_ =>
            {
                attempts++;
                if (attempts == 1)
                {
                    return StubHttpHandler.Status(HttpStatusCode.BadGateway);
                }

                return providerType == LlmProviderType.OllamaRouter
                    ? StubHttpHandler.Json("""{"model":"test-model","loadAccepted":true,"selectedTarget":"node-1"}""")
                    : StubHttpHandler.Status(HttpStatusCode.OK);
            }));

        using var provider = services.BuildServiceProvider();
        var preloadService = provider.GetRequiredService<ILlmModelPreloadService>();

        var result = await preloadService.PreloadModelAsync("test-model");

        Assert.True(result.Success);
        Assert.Equal(2, attempts);
        Assert.Equal(perAttemptTimeout, provider.GetRequiredService<IOptions<RetryPolicyOptions>>().Value.PerAttemptTimeout);
    }

    private static ServiceCollection CreateInferenceServices(LlmProviderType providerType, TimeProvider? timeProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(timeProvider ?? TimeProvider.System);
        services.AddSingleton(new Mock<IOperationsControlService>().Object);
        services.AddSingleton(new Mock<IAgentActivityStreamer>().Object);
        services.AddSingleton(new Mock<IOperationsTelemetryService>().Object);
        services.AddNightCodeForgeInference(providerType);
        return services;
    }

    private sealed class RejectPerAttemptTimerTimeProvider(TimeSpan forbiddenDueTime) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == forbiddenDueTime)
            {
                throw new InvalidOperationException($"Global PerAttemptTimeout ({forbiddenDueTime}) must not be armed on the preload HTTP client.");
            }

            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}

