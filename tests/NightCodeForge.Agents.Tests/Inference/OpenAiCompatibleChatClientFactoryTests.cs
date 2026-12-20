using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Inference;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Resilience;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure;
using NightCodeForge.Infrastructure.Inference;
using Pmad.AI.OpenAI;
using Xunit;

namespace NightCodeForge.Agents.Tests.Inference;

public class OpenAiCompatibleChatClientFactoryTests
{
    private sealed class FakeSecretStore : IApiKeySecretStore
    {
        private readonly Dictionary<string, string> _openAiKeys = new(StringComparer.Ordinal);
        public string? OpenAiEnvFallback { get; set; }
        public List<string?> ResolveCalls { get; } = [];
        public Action? OnNextResolve { get; set; }
        public bool HasSecretChangedSubscribers => SecretChanged != null;

        public event EventHandler<ApiKeySecretChangedEventArgs>? SecretChanged;

        public bool IsKeyringAvailable() => true;

        public string? GetOpenAiApiKey(string? endpoint)
        {
            if (!ApiKeyEndpointNormalizer.TryNormalizeEndpoint(endpoint, out var normalized))
            {
                return null;
            }
            return _openAiKeys.GetValueOrDefault(normalized);
        }

        public string? ResolveEffectiveOpenAiApiKey(string? endpoint)
        {
            ResolveCalls.Add(endpoint);
            var callback = OnNextResolve;
            if (callback != null)
            {
                OnNextResolve = null;
                callback();
            }
            return GetOpenAiApiKey(endpoint) ?? (string.IsNullOrWhiteSpace(OpenAiEnvFallback) ? null : OpenAiEnvFallback.Trim());
        }

        public bool HasOpenAiApiKey(string? endpoint) => !string.IsNullOrWhiteSpace(GetOpenAiApiKey(endpoint));

        public void SetOpenAiApiKey(string endpoint, string apiKey)
        {
            var normalized = ApiKeyEndpointNormalizer.NormalizeEndpoint(endpoint);
            _openAiKeys[normalized] = apiKey.Trim();
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OpenAiCompatible, normalized));
        }

        public void DeleteOpenAiApiKey(string endpoint)
        {
            var normalized = ApiKeyEndpointNormalizer.NormalizeEndpoint(endpoint);
            _openAiKeys.Remove(normalized);
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OpenAiCompatible, normalized));
        }

        public string? GetOllamaWebSearchApiKey() => null;
        public string? ResolveEffectiveOllamaWebSearchApiKey() => null;
        public bool HasOllamaWebSearchApiKey() => false;

        public void SetOllamaWebSearchApiKey(string apiKey) =>
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OllamaWebSearch, null));

        public void DeleteOllamaWebSearchApiKey() =>
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OllamaWebSearch, null));

        public IReadOnlyCollection<string> GetKnownActiveSecrets()
        {
            var secrets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in _openAiKeys.Values)
            {
                if (!string.IsNullOrWhiteSpace(v)) secrets.Add(v.Trim());
            }
            if (!string.IsNullOrWhiteSpace(OpenAiEnvFallback)) secrets.Add(OpenAiEnvFallback.Trim());
            return secrets.ToArray();
        }
    }

    private readonly Mock<IOperationsTelemetryService> _telemetryMock = new();
    private readonly Mock<IOperationsControlService> _opsControlMock = new();
    private readonly IOptions<LlmRetryPolicyOptions> _retryOptions = Options.Create(new LlmRetryPolicyOptions());
    private readonly IAgentActivityStreamer _activityStreamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());

    private sealed class MutableSecurityOptionsMonitor(SecurityOptions initialValue) : IOptionsMonitor<SecurityOptions>
    {
        private Action<SecurityOptions, string?>? _listener;
        public SecurityOptions CurrentValue { get; set; } = initialValue;
        public SecurityOptions Get(string? name) => CurrentValue;
        public int SubscriptionDisposeCount { get; private set; }

        public IDisposable? OnChange(Action<SecurityOptions, string?> listener)
        {
            _listener += listener;
            return new Subscription(() =>
            {
                SubscriptionDisposeCount++;
                _listener -= listener;
            });
        }

        public void TriggerChange(SecurityOptions newValue)
        {
            CurrentValue = newValue;
            _listener?.Invoke(newValue, Options.DefaultName);
        }

        public bool HasSubscribers => _listener != null;

        private sealed class Subscription(Action disposeAction) : IDisposable
        {
            public void Dispose() => disposeAction();
        }
    }

    private OpenAiCompatibleChatClientFactory CreateFactory(
        LlmProviderOptions options,
        IOpenAiModelAllowlistCache cache,
        IApiKeySecretStore? secretStore = null,
        NightCodeForge.Core.Inference.IOpenAiCallCostCalculator? costCalculator = null,
        NightCodeForge.Core.Inference.IOpenAiSessionUsageStore? sessionUsageStore = null,
        IOpenAiAllowlistWarmupCoordinator? warmupCoordinator = null,
        IOptionsMonitor<SecurityOptions>? securityOptions = null) =>
        new(
            new StaticOptionsMonitor<LlmProviderOptions>(options),
            NullLoggerFactory.Instance,
            _telemetryMock.Object,
            _opsControlMock.Object,
            TimeProvider.System,
            _retryOptions,
            _activityStreamer,
            NoOpMachineRoutingOverrideProvider.Instance,
            new OpenAiChatClientDependencies(
                cache,
                new OpenAiDefaultModelSelector(),
                secretStore ?? new FakeSecretStore(),
                costCalculator ?? Mock.Of<NightCodeForge.Core.Inference.IOpenAiCallCostCalculator>(),
                sessionUsageStore ?? Mock.Of<NightCodeForge.Core.Inference.IOpenAiSessionUsageStore>(),
                warmupCoordinator ?? Mock.Of<IOpenAiAllowlistWarmupCoordinator>(),
                securityOptions ?? new MutableSecurityOptionsMonitor(new SecurityOptions())));

    [Fact]
    public void CreateClient_WhenModelNotAllowed_ThrowsModelNotAllowedException()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "http://localhost:1234/v1"
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("allowed-model", "Allowed")]);

        using var factory = CreateFactory(options, cache);

        var ex = Assert.Throws<ModelNotAllowedException>(() => factory.CreateClient("unlisted-model"));
        Assert.Equal("unlisted-model", ex.ModelId);
        Assert.Equal(LlmProviderType.OpenAiCompatible, ex.ProviderType);
    }

    [Fact]
    public void CreateClient_WhenModelAllowedInCache_AndNoKeyConfigured_InstantiatesClientSuccessfully()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "http://localhost:1234/v1"
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("allowed-model", "Allowed")]);

        var secretStore = new FakeSecretStore();
        using var factory = CreateFactory(options, cache, secretStore);

        var client = factory.CreateClient("allowed-model");
        Assert.NotNull(client);
        Assert.Contains("http://localhost:1234/v1", secretStore.ResolveCalls);
    }

    [Fact]
    public void CreateClient_WhenManualAllowedModelsConfigured_AllowsOnlyConfigured()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1",
                AllowedModels =
                [
                    new OpenAiAllowedModel { ModelId = "custom-llama" }
                ]
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("discovered-but-unlisted", "Discovered")]);

        var secretStore = new FakeSecretStore();
        secretStore.SetOpenAiApiKey("https://api.openai.com/v1", "sk-test");
        using var factory = CreateFactory(options, cache, secretStore);

        // Allowed via manual configuration
        var client = factory.CreateClient("custom-llama");
        Assert.NotNull(client);

        // Discovered but not in AllowedModels -> throws
        Assert.Throws<ModelNotAllowedException>(() => factory.CreateClient("discovered-but-unlisted"));
    }

    [Fact]
    public void CreateClient_WhenDefaultModelIdNull_ResolvesOptimalDefaultModelFromCache()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = null,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "http://localhost:1234/v1"
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("pricy-model", "Pricy", PromptCostPerMillion: 2.0m),
            new AvailableModelInfo("cheap-model", "Cheap", PromptCostPerMillion: 0.15m)
        ]);

        using var factory = CreateFactory(options, cache);

        var client = factory.CreateClient();
        Assert.NotNull(client);
    }

    [Fact]
    public void CreateClient_CachesSessionLessClients_AndEvictsOnlyWhenOpenAiSecretChanges()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1"
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("gpt-4o", "GPT-4o")]);

        var secretStore = new FakeSecretStore();
        secretStore.SetOpenAiApiKey("https://api.openai.com/v1", "sk-initial-1");

        using var factory = CreateFactory(options, cache, secretStore);

        var c1 = factory.CreateClient("gpt-4o");
        var c2 = factory.CreateClient("gpt-4o");
        Assert.Same(c1, c2);
        Assert.Single(secretStore.ResolveCalls);

        // Unrelated Ollama secret change does NOT evict OpenAI client cache
        secretStore.SetOllamaWebSearchApiKey("ollama-unrelated");
        var c2AfterOllama = factory.CreateClient("gpt-4o");
        Assert.Same(c1, c2AfterOllama);

        // Rotating OpenAI key evicts cached client immediately
        secretStore.SetOpenAiApiKey("https://api.openai.com/v1", "sk-rotated-2");
        var c3 = factory.CreateClient("gpt-4o");
        Assert.NotSame(c1, c3);
        Assert.Equal(2, secretStore.ResolveCalls.Count);

        // Deleting OpenAI key also evicts cached client (falls back to LocalAuthBypassKey or OPENAI_API_KEY)
        secretStore.DeleteOpenAiApiKey("https://api.openai.com/v1");
        var c4 = factory.CreateClient("gpt-4o");
        Assert.NotSame(c3, c4);
        Assert.Equal(3, secretStore.ResolveCalls.Count);
    }

    [Fact]
    public async Task CreateClient_SendsResolvedBearerAuthorizationHeader_AcrossRotationEnvFallbackAndLocalBypass()
    {
        var capturedAuthHeaders = new List<string?>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = $"http://127.0.0.1:{port}/v1";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = AcceptLoopAsync(listener, capturedAuthHeaders, cts.Token);

        try
        {
            var options = new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions
                {
                    Endpoint = endpoint
                }
            };

            var cache = new OpenAiModelAllowlistCache();
            cache.SetDiscoveredModels([new AvailableModelInfo("gpt-4o", "GPT-4o")]);

            var secretStore = new FakeSecretStore();
            secretStore.SetOpenAiApiKey(endpoint, "sk-initial-1");

            using var factory = CreateFactory(options, cache, secretStore);

            // 1. Initial keyring key
            await factory.CreateClient("gpt-4o").GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);

            // 2. Rotated keyring key
            secretStore.SetOpenAiApiKey(endpoint, "sk-rotated-2");
            await factory.CreateClient("gpt-4o").GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);

            // 3. Env fallback after keyring key deleted
            secretStore.OpenAiEnvFallback = "sk-env-3";
            secretStore.DeleteOpenAiApiKey(endpoint);
            await factory.CreateClient("gpt-4o").GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);

            // 4. LocalAuthBypassKey when completely unconfigured
            secretStore.OpenAiEnvFallback = null;
            secretStore.DeleteOpenAiApiKey(endpoint);
            await factory.CreateClient("gpt-4o").GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);

            Assert.Equal(
                [
                    "Bearer sk-initial-1",
                    "Bearer sk-rotated-2",
                    "Bearer sk-env-3",
                    $"Bearer {KnownDefaultModels.LocalAuthBypassKey}"
                ],
                capturedAuthHeaders);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task CreateClient_WhenSecretChangesDuringClientBuild_DoesNotRetainStaleClientInCache()
    {
        var capturedAuthHeaders = new List<string?>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = $"http://127.0.0.1:{port}/v1";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = AcceptLoopAsync(listener, capturedAuthHeaders, cts.Token);

        try
        {
            var options = new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions
                {
                    Endpoint = endpoint
                }
            };

            var cache = new OpenAiModelAllowlistCache();
            cache.SetDiscoveredModels([new AvailableModelInfo("gpt-4o", "GPT-4o")]);

            var secretStore = new FakeSecretStore();
            secretStore.SetOpenAiApiKey(endpoint, "sk-before-race");
            secretStore.OnNextResolve = () => secretStore.SetOpenAiApiKey(endpoint, "sk-after-race");

            using var factory = CreateFactory(options, cache, secretStore);

            // First call builds a client while SecretChanged fires mid-build
            var staleClient = factory.CreateClient("gpt-4o");
            // Second call must NOT receive the stale pre-rotation client from cache
            var rotatedClient = factory.CreateClient("gpt-4o");
            var cachedRotatedClient = factory.CreateClient("gpt-4o");

            Assert.NotSame(staleClient, rotatedClient);
            Assert.Same(rotatedClient, cachedRotatedClient);
            Assert.Equal(2, secretStore.ResolveCalls.Count);

            await rotatedClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);
            Assert.Equal(["Bearer sk-after-race"], capturedAuthHeaders);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public void Dispose_UnsubscribesFromSecretChangedEvent()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1"
            }
        };

        var cache = new OpenAiModelAllowlistCache();
        var secretStore = new FakeSecretStore();
        var factory = CreateFactory(options, cache, secretStore);

        Assert.True(secretStore.HasSecretChangedSubscribers);
        factory.Dispose();
        Assert.False(secretStore.HasSecretChangedSubscribers);
    }

    private static async Task AcceptLoopAsync(
        TcpListener listener,
        List<string?> capturedAuthHeaders,
        CancellationToken cancellationToken)
    {
        const string responseJson = "{\"id\":\"chatcmpl-test\",\"object\":\"chat.completion\",\"created\":1700000000,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";

        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            using (client)
            using (var stream = client.GetStream())
            {
                try
                {
                    var requestHeaderAndRemaining = await ReadHttpRequestHeadersAsync(stream, cancellationToken);
                    if (requestHeaderAndRemaining == null)
                    {
                        continue;
                    }

                    var (headerText, alreadyReadBodyBytes) = requestHeaderAndRemaining.Value;

                    string? authHeader = null;
                    var contentLength = 0;
                    foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                        {
                            authHeader = line["Authorization:".Length..].Trim();
                        }
                        else if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                 int.TryParse(line["Content-Length:".Length..].Trim(), out var parsedLen))
                        {
                            contentLength = parsedLen;
                        }
                    }

                    var remainingBodyBytes = contentLength - alreadyReadBodyBytes;
                    if (remainingBodyBytes > 0)
                    {
                        var drain = new byte[remainingBodyBytes];
                        var readTotal = 0;
                        while (readTotal < remainingBodyBytes)
                        {
                            var read = await stream.ReadAsync(drain.AsMemory(readTotal, remainingBodyBytes - readTotal), cancellationToken);
                            if (read == 0) break;
                            readTotal += read;
                        }
                    }

                    lock (capturedAuthHeaders)
                    {
                        capturedAuthHeaders.Add(authHeader);
                    }

                    var responseBytes = Encoding.UTF8.GetBytes(responseJson);
                    var httpResponse =
                        $"HTTP/1.1 200 OK\r\n" +
                        $"Content-Type: application/json\r\n" +
                        $"Content-Length: {responseBytes.Length}\r\n" +
                        $"Connection: close\r\n\r\n" +
                        responseJson;
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(httpResponse), cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    private static async Task<(string HeaderText, int AlreadyReadBodyBytes)?> ReadHttpRequestHeadersAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();

        while (!cancellationToken.IsCancellationRequested)
        {
            var bytesRead = await stream.ReadAsync(buffer, cancellationToken);
            if (bytesRead == 0)
            {
                return null;
            }

            ms.Write(buffer, 0, bytesRead);
            if (TryExtractHttpHeaders(ms, out var headerText, out var alreadyReadBodyBytes))
            {
                return (headerText, alreadyReadBodyBytes);
            }
        }

        return null;
    }

    private static bool TryExtractHttpHeaders(MemoryStream ms, out string headerText, out int alreadyReadBodyBytes)
    {
        ReadOnlySpan<byte> separator = "\r\n\r\n"u8;
        var accumulated = ms.GetBuffer().AsSpan(0, (int)ms.Length);
        var sepIndex = accumulated.IndexOf(separator);
        if (sepIndex >= 0)
        {
            headerText = Encoding.ASCII.GetString(accumulated[..sepIndex]);
            alreadyReadBodyBytes = (int)ms.Length - (sepIndex + separator.Length);
            return true;
        }

        headerText = string.Empty;
        alreadyReadBodyBytes = 0;
        return false;
    }

    [Fact]
    public void AddNightCodeForgeInferenceAndAgents_OpenAiCompatible_ShareSingletonSessionUsageStore()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(_telemetryMock.Object);
        services.AddSingleton(_opsControlMock.Object);
        services.AddSingleton<IApiKeySecretStore>(new FakeSecretStore());
        services.Configure<LlmProviderOptions>(o =>
        {
            o.ProviderType = LlmProviderType.OpenAiCompatible;
            o.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        });

        services.AddNightCodeForgeInference(LlmProviderType.OpenAiCompatible);
        services.AddNightCodeForgeAgents(LlmProviderType.OpenAiCompatible);

        using var provider = services.BuildServiceProvider();
        var storeFromDi = provider.GetRequiredService<IOpenAiSessionUsageStore>();
        var deps = provider.GetRequiredService<OpenAiChatClientDependencies>();
        var gateway = provider.GetRequiredService<ILlmGatewayService>();

        Assert.Same(storeFromDi, deps.SessionUsageStore);
        Assert.IsType<OpenAiCompatibleGatewayService>(gateway);
    }

    [Fact]
    public async Task OpenAiAllowlistWarmupCoordinator_CoalescesConcurrentWarmups_AndRetriesAfterTransientFailure()
    {
        var options = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o",
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();

        int callCount = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool shouldFail = true;

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken ct) =>
            {
                var attempt = Interlocked.Increment(ref callCount);
                if (attempt == 1 && shouldFail)
                {
                    await gate.Task.WaitAsync(ct);
                    throw new HttpRequestException("Simulated transient outage");
                }

                var models = new List<AvailableModelInfo>
                {
                    new("openai/gpt-4o", "GPT-4o", 128000, ProviderType: LlmProviderType.OpenAiCompatible)
                };
                cache.SetDiscoveredModels(models);
                return models;
            });

        var services = new ServiceCollection();
        services.AddScoped(_ => catalogMock.Object);
        using var provider = services.BuildServiceProvider();

        var coordinator = new OpenAiAllowlistWarmupCoordinator(
            options,
            cache,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OpenAiAllowlistWarmupCoordinator>.Instance);

        // Concurrent calls while first attempt is in flight -> only 1 catalog fetch
        var t1 = coordinator.EnsureWarmedAsync();
        var t2 = coordinator.EnsureWarmedAsync();
        gate.SetResult(true);
        await Task.WhenAll(t1, t2);
        Assert.Equal(1, callCount);
        Assert.Empty(cache.GetDiscoveredModels());

        // Subsequent call after transient failure retries and succeeds
        shouldFail = false;
        await coordinator.EnsureWarmedAsync();
        Assert.Equal(2, callCount);
        Assert.True(cache.IsModelAllowed("openai/gpt-4o"));

        // Warmed cache does not trigger another fetch
        await coordinator.EnsureWarmedAsync();
        Assert.Equal(2, callCount);
    }

    [Fact]
    public void AddNightCodeForgeAgents_WithUnsetDefaultModelIdAndEmptyCache_ResolvesDeferredIChatClientWithoutCrashing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(_telemetryMock.Object);
        services.AddSingleton(_opsControlMock.Object);
        services.AddSingleton<IApiKeySecretStore>(new FakeSecretStore());
        services.Configure<LlmProviderOptions>(o =>
        {
            o.ProviderType = LlmProviderType.OpenAiCompatible;
            o.DefaultModelId = null;
            o.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        });

        services.AddNightCodeForgeInference(LlmProviderType.OpenAiCompatible);
        services.AddNightCodeForgeAgents(LlmProviderType.OpenAiCompatible);

        using var provider = services.BuildServiceProvider();

        // DI resolution of IChatClient succeeds without crashing on eager model validation
        var chatClient = provider.GetRequiredService<IChatClient>();
        Assert.IsType<DeferredLlmChatClient>(chatClient);

        // Direct CreateClient without any configured/discovered model fails fast with ModelNotConfiguredException
        var factory = provider.GetRequiredService<ILlmChatClientFactory>();
        Assert.Throws<ModelNotConfiguredException>(() => factory.CreateClient());
    }

    [Fact]
    public async Task DeferredLlmChatClient_GetResponseAndStreaming_WarmCatalogBeforeCreateClient_AndGetServiceIsLazy()
    {
        var callSequence = new List<string>();
        var innerClientMock = new Mock<IChatClient>();
        innerClientMock
            .Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        innerClientMock
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(new ChatResponseUpdate(ChatRole.Assistant, "chunk")));

        var factoryMock = new Mock<ILlmChatClientFactory>();
        factoryMock.Setup(f => f.EnsureModelCatalogWarmedAsync(It.IsAny<CancellationToken>()))
            .Callback(() => callSequence.Add("warm"))
            .Returns(Task.CompletedTask);
        factoryMock.Setup(f => f.CreateClient(It.IsAny<string?>()))
            .Callback((string? model) => callSequence.Add($"create:{model ?? "(default)"}"))
            .Returns(innerClientMock.Object);

        using var deferred = new DeferredLlmChatClient(factoryMock.Object);

        Assert.Same(deferred, deferred.GetService(typeof(IChatClient)));
        factoryMock.Verify(f => f.CreateClient(It.IsAny<string?>()), Times.Never);

        var response = await deferred.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { ModelId = "openai/gpt-4o" });
        Assert.Equal("ok", response.Text);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in deferred.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")]))
        {
            updates.Add(update);
        }
        Assert.Single(updates);

        Assert.Equal(["warm", "create:openai/gpt-4o", "warm", "create:(default)"], callSequence);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("http://192.168.1.10:1234/v1")]
    [InlineData("http://127.0.0.2:1234/v1")]
    public void CreateClient_WhenAirGappedModeEnabled_ThrowsBeforeAllowlistOrSecretStoreForNonLoopback(string endpoint)
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = endpoint }
        };

        var secretStore = new FakeSecretStore();
        var cache = new OpenAiModelAllowlistCache();
        // Deliberately leave model unallowed/cache empty: air-gap must trigger BEFORE allowlist/keyring lookups.
        var securityMonitor = new MutableSecurityOptionsMonitor(new SecurityOptions { AirGappedMode = true });

        using var factory = CreateFactory(options, cache, secretStore: secretStore, securityOptions: securityMonitor);

        Assert.Throws<AirGappedOperationException>(() => factory.CreateClient("unlisted-model"));
        Assert.Throws<AirGappedOperationException>(() => factory.CreateClient("unlisted-model", OllamaRoutingTarget.Auto, "session-1"));
        Assert.Empty(secretStore.ResolveCalls);
    }

    [Fact]
    public void CreateClient_WhenAirGappedModeEnabledAtRuntime_InvalidatesCachedNonLoopbackClientAndDisposesSubscription()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("openai/gpt-4o", "GPT-4o")]);

        var securityMonitor = new MutableSecurityOptionsMonitor(new SecurityOptions { AirGappedMode = false });
        var factory = CreateFactory(options, cache, securityOptions: securityMonitor);
        Assert.True(securityMonitor.HasSubscribers);

        // Warm cache while air-gap is off
        var cachedClient = factory.CreateClient("openai/gpt-4o");
        Assert.NotNull(cachedClient);

        // Enable AirGappedMode at runtime -> cached non-loopback client must never be reused
        securityMonitor.TriggerChange(new SecurityOptions { AirGappedMode = true });
        Assert.Throws<AirGappedOperationException>(() => factory.CreateClient("openai/gpt-4o"));

        // Dispose must unsubscribe OnChange idempotently
        factory.Dispose();
        factory.Dispose();
        Assert.False(securityMonitor.HasSubscribers);
        Assert.Equal(1, securityMonitor.SubscriptionDisposeCount);
    }

    [Fact]
    public async Task EnsureModelCatalogWarmedAsync_WhenAirGappedModeEnabled_ThrowsBeforeInvokingWarmupCoordinatorForNonLoopback()
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };

        var warmupCoordinatorMock = new Mock<IOpenAiAllowlistWarmupCoordinator>(MockBehavior.Strict);
        var securityMonitor = new MutableSecurityOptionsMonitor(new SecurityOptions { AirGappedMode = true });

        using var factory = CreateFactory(
            options,
            new OpenAiModelAllowlistCache(),
            warmupCoordinator: warmupCoordinatorMock.Object,
            securityOptions: securityMonitor);

        await Assert.ThrowsAsync<AirGappedOperationException>(() => factory.EnsureModelCatalogWarmedAsync());
        warmupCoordinatorMock.Verify(w => w.EnsureWarmedAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OpenAiAllowlistWarmupCoordinator_WhenCatalogThrowsAirGappedOperationException_RethrowsWithoutSwallowing()
    {
        var options = new StaticOptionsMonitor<LlmProviderOptions>(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        });
        var cache = new OpenAiModelAllowlistCache();

        var catalogMock = new Mock<ILlmModelCatalogService>();
        catalogMock.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AirGappedOperationException("Blocked by AirGappedMode"));

        var services = new ServiceCollection();
        services.AddScoped(_ => catalogMock.Object);
        using var provider = services.BuildServiceProvider();

        var coordinator = new OpenAiAllowlistWarmupCoordinator(
            options,
            cache,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OpenAiAllowlistWarmupCoordinator>.Instance);

        await Assert.ThrowsAsync<AirGappedOperationException>(() => coordinator.EnsureWarmedAsync());
    }

    [Theory]
    [InlineData("http://localhost:1234/v1")]
    [InlineData("http://127.0.0.1:8000/v1")]
    [InlineData("http://[::1]:1234/v1")]
    public void CreateClient_WhenAirGappedModeEnabled_AllowsExplicitLoopbackEndpoints(string endpoint)
    {
        var options = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = endpoint }
        };

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("local-model", "Local Model")]);

        var securityMonitor = new MutableSecurityOptionsMonitor(new SecurityOptions { AirGappedMode = true });
        using var factory = CreateFactory(options, cache, securityOptions: securityMonitor);

        var client = factory.CreateClient("local-model");
        Assert.NotNull(client);
    }

    [Theory]
    [InlineData("http://localhost:1234/v1/chat/completions", "http://localhost:1234/v1")]
    [InlineData("http://192.168.1.50:1234/models", "http://192.168.1.50:1234")]
    [InlineData("https://proxy.corp/llm/v1/chat/completions", "https://proxy.corp/llm/v1")]
    public void CreateClient_NormalizesOpenAiEndpointWithoutBlindlyAppendingV1(string configuredEndpoint, string expectedEndpointPrefix)
    {
        var secretStore = new FakeSecretStore();
        secretStore.SetOpenAiApiKey(expectedEndpointPrefix, "sk-test");
        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("gpt-4o", "GPT-4o")]);

        using var factory = CreateFactory(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = configuredEndpoint }
            },
            cache,
            secretStore: secretStore);

        _ = factory.CreateClient("gpt-4o");

        Assert.Contains(expectedEndpointPrefix, secretStore.ResolveCalls);
    }

    [Fact]
    public void OptionsMonitorOnChange_InvalidatesClientCacheAndClearsAllowlistCache_WhenEndpointOrProviderChanges()
    {
        var providerMonitor = new MutableProviderOptionsMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://localhost:1234/v1" }
        });

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("model-a", "Model A")]);
        Assert.True(cache.IsModelAllowed("model-a"));

        var secretStore = new FakeSecretStore();
        secretStore.SetOpenAiApiKey("http://localhost:1234/v1", "sk-1");
        secretStore.SetOpenAiApiKey("http://192.168.1.77:8000/v1", "sk-2");

        using var factory = new OpenAiCompatibleChatClientFactory(
            providerMonitor,
            NullLoggerFactory.Instance,
            _telemetryMock.Object,
            _opsControlMock.Object,
            TimeProvider.System,
            _retryOptions,
            _activityStreamer,
            NoOpMachineRoutingOverrideProvider.Instance,
            new OpenAiChatClientDependencies(
                cache,
                new OpenAiDefaultModelSelector(),
                secretStore,
                Mock.Of<NightCodeForge.Core.Inference.IOpenAiCallCostCalculator>(),
                Mock.Of<NightCodeForge.Core.Inference.IOpenAiSessionUsageStore>(),
                Mock.Of<IOpenAiAllowlistWarmupCoordinator>(),
                new MutableSecurityOptionsMonitor(new SecurityOptions())));

        var firstClient = factory.CreateClient("model-a");
        Assert.Same(firstClient, factory.CreateClient("model-a"));

        // Switching endpoint triggers OnChange -> allowlist cache cleared + client cache invalidated
        providerMonitor.TriggerChange(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://192.168.1.77:8000/v1" }
        });

        Assert.Empty(cache.GetDiscoveredModels());
        Assert.False(cache.IsModelAllowed("model-a"));

        // Repopulate allowlist for the new endpoint; new IChatClient instance must be built rather than reusing cached client
        cache.SetDiscoveredModels([new AvailableModelInfo("model-a", "Model A")]);
        var secondClient = factory.CreateClient("model-a");
        Assert.NotSame(firstClient, secondClient);
    }

    [Fact]
    public void Constructor_WhenOptionsMonitorInvokesOnChangeSynchronouslyDuringRegistration_DoesNotThrow_AndDisposesCleanly()
    {
        var providerMonitor = new MutableProviderOptionsMonitor(
            new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://localhost:1234/v1" }
            },
            invokeOnSubscribe: true);

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([new AvailableModelInfo("model-a", "Model A")]);

        var secretStore = new FakeSecretStore();
        secretStore.SetOpenAiApiKey("http://localhost:1234/v1", "sk-1");
        secretStore.SetOpenAiApiKey("http://192.168.1.77:8000/v1", "sk-2");

        var factory = new OpenAiCompatibleChatClientFactory(
            providerMonitor,
            NullLoggerFactory.Instance,
            _telemetryMock.Object,
            _opsControlMock.Object,
            TimeProvider.System,
            _retryOptions,
            _activityStreamer,
            NoOpMachineRoutingOverrideProvider.Instance,
            new OpenAiChatClientDependencies(
                cache,
                new OpenAiDefaultModelSelector(),
                secretStore,
                Mock.Of<NightCodeForge.Core.Inference.IOpenAiCallCostCalculator>(),
                Mock.Of<NightCodeForge.Core.Inference.IOpenAiSessionUsageStore>(),
                Mock.Of<IOpenAiAllowlistWarmupCoordinator>(),
                new MutableSecurityOptionsMonitor(new SecurityOptions())));

        Assert.True(cache.IsModelAllowed("model-a"));
        var firstClient = factory.CreateClient("model-a");
        Assert.Same(firstClient, factory.CreateClient("model-a"));

        providerMonitor.TriggerChange(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://192.168.1.77:8000/v1" }
        });

        Assert.Empty(cache.GetDiscoveredModels());
        cache.SetDiscoveredModels([new AvailableModelInfo("model-a", "Model A")]);
        var secondClient = factory.CreateClient("model-a");
        Assert.NotSame(firstClient, secondClient);

        factory.Dispose();
        Assert.False(providerMonitor.HasSubscribers);

        // Post-dispose changes must not clear cache
        providerMonitor.TriggerChange(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://localhost:9999/v1" }
        });
        Assert.True(cache.IsModelAllowed("model-a"));
    }

    private sealed class MutableProviderOptionsMonitor(LlmProviderOptions initialValue, bool invokeOnSubscribe = false) : IOptionsMonitor<LlmProviderOptions>
    {
        private Action<LlmProviderOptions, string?>? _listener;
        public LlmProviderOptions CurrentValue { get; set; } = initialValue;
        public LlmProviderOptions Get(string? name) => CurrentValue;
        public bool HasSubscribers => _listener != null;

        public IDisposable? OnChange(Action<LlmProviderOptions, string?> listener)
        {
            _listener += listener;
            if (invokeOnSubscribe)
            {
                listener(CurrentValue, Options.DefaultName);
            }

            return new Subscription(() => _listener -= listener);
        }

        public void TriggerChange(LlmProviderOptions next)
        {
            CurrentValue = next;
            _listener?.Invoke(next, Options.DefaultName);
        }

        private sealed class Subscription(Action disposeAction) : IDisposable
        {
            public void Dispose() => disposeAction();
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }

    [Fact]
    public async Task CreateClient_SendsCorrelationHeadersOnlyForLoopbackEndpoints_NotExternalEndpoints()
    {
        Assert.True(OpenAiCompatibleChatClientFactory.ShouldAttachCorrelationHeaders("http://localhost:1234/v1"));
        Assert.True(OpenAiCompatibleChatClientFactory.ShouldAttachCorrelationHeaders("http://127.0.0.1:1234/v1"));
        Assert.False(OpenAiCompatibleChatClientFactory.ShouldAttachCorrelationHeaders("https://openrouter.ai/api/v1"));
        Assert.False(OpenAiCompatibleChatClientFactory.ShouldAttachCorrelationHeaders("http://192.168.1.50:8000/v1"));
        Assert.False(OpenAiCompatibleChatClientFactory.ShouldAttachCorrelationHeaders("http://127.0.0.2:1234/v1"));

        var capturedHeaders = new List<string>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch (Exception) when (cts.IsCancellationRequested) { break; }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }

                using (client)
                using (var stream = client.GetStream())
                {
                    var req = await ReadHttpRequestHeadersAsync(stream, cts.Token);
                    if (req != null)
                    {
                        lock (capturedHeaders) { capturedHeaders.Add(req.Value.HeaderText); }
                    }
                    const string body = "{\"id\":\"chatcmpl-test\",\"object\":\"chat.completion\",\"created\":1700000000,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";
                    var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), cts.Token);
                    await stream.FlushAsync(cts.Token);
                }
            }
        });

        try
        {
            var loopbackEndpoint = $"http://127.0.0.1:{port}/v1";
            var cache = new OpenAiModelAllowlistCache();
            cache.SetDiscoveredModels([new AvailableModelInfo("gpt-4o", "GPT-4o")]);

            var loopbackOptions = new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = loopbackEndpoint }
            };
            using var loopbackFactory = CreateFactory(loopbackOptions, cache);
            await loopbackFactory.CreateClient("gpt-4o", OllamaRoutingTarget.Auto, "ncf-task42-impl")
                .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);

            Assert.Single(capturedHeaders);
            Assert.Contains(LlmCorrelationHeaders.SessionId, capturedHeaders[0], StringComparison.OrdinalIgnoreCase);

            // Non-loopback 127.0.0.2 routes to loopback NIC on Windows/Linux, testing wire header omission
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                using var nonLoopbackListener = new TcpListener(IPAddress.Parse("127.0.0.2"), 0);
                nonLoopbackListener.Start();
                var nonLoopbackPort = ((IPEndPoint)nonLoopbackListener.LocalEndpoint).Port;
                var nonLoopbackTask = Task.Run(async () =>
                {
                    using var client = await nonLoopbackListener.AcceptTcpClientAsync(cts.Token);
                    using var stream = client.GetStream();
                    var req = await ReadHttpRequestHeadersAsync(stream, cts.Token);
                    if (req != null)
                    {
                        lock (capturedHeaders) { capturedHeaders.Add(req.Value.HeaderText); }
                    }
                    const string body = "{\"id\":\"chatcmpl-test\",\"object\":\"chat.completion\",\"created\":1700000000,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":1,\"total_tokens\":2}}";
                    var resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), cts.Token);
                    await stream.FlushAsync(cts.Token);
                });

                var externalOptions = new LlmProviderOptions
                {
                    ProviderType = LlmProviderType.OpenAiCompatible,
                    OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = $"http://127.0.0.2:{nonLoopbackPort}/v1" }
                };
                using var externalFactory = CreateFactory(externalOptions, cache);
                await externalFactory.CreateClient("gpt-4o", OllamaRoutingTarget.Auto, "ncf-task42-impl")
                    .GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token);
                await nonLoopbackTask;
                nonLoopbackListener.Stop();

                Assert.Equal(2, capturedHeaders.Count);
                Assert.DoesNotContain(LlmCorrelationHeaders.SessionId, capturedHeaders[1], StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(LlmCorrelationHeaders.TaskId, capturedHeaders[1], StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(LlmCorrelationHeaders.StageId, capturedHeaders[1], StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task CreateClient_WrapsWithOpenAiReasoningNormalization_AndExtractsDeltaReasoningAndTokens()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cts.Token);
            using var stream = client.GetStream();
            _ = await ReadHttpRequestHeadersAsync(stream, cts.Token);
            const string sseBody =
                "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"deepseek-r1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"reasoning\":\"Step 1: think\"},\"finish_reason\":null}]}\n\n" +
                "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"deepseek-r1\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Final answer\"},\"finish_reason\":\"stop\"}]}\n\n" +
                "data: [DONE]\n\n";
            var resp = $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {Encoding.UTF8.GetByteCount(sseBody)}\r\nConnection: close\r\n\r\n{sseBody}";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), cts.Token);
            await stream.FlushAsync(cts.Token);
        });

        LlmCallRecord? completed = null;
        _telemetryMock.Setup(t => t.RecordLlmCallCompleted(It.IsAny<LlmCallRecord>()))
            .Callback<LlmCallRecord>(r => completed = r);

        try
        {
            var cache = new OpenAiModelAllowlistCache();
            cache.SetDiscoveredModels([new AvailableModelInfo("deepseek-r1", "DeepSeek R1")]);
            var options = new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = $"http://127.0.0.1:{port}/v1" }
            };
            using var factory = CreateFactory(options, cache);
            var chatClient = factory.CreateClient("deepseek-r1", OllamaRoutingTarget.Auto, "ncf-task99-impl");

            Assert.NotNull(chatClient.GetService<OpenAiReasoningNormalizationChatClient>());

            var reasoning = new StringBuilder();
            var text = new StringBuilder();
            await foreach (var update in chatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: cts.Token))
            {
                foreach (var content in update.Contents)
                {
                    if (content is TextReasoningContent trc) reasoning.Append(trc.Text);
                    else if (content is TextContent tc) text.Append(tc.Text);
                }
            }
            await serverTask;

            Assert.Equal("Step 1: think", reasoning.ToString());
            Assert.Equal("Final answer", text.ToString());
            Assert.NotNull(completed);
            Assert.True(completed.ReasoningTokens > 0);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
        }
    }
}
