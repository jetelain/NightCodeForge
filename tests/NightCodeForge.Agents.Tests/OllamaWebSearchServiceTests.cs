using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Agents.Tests;

public class OllamaWebSearchServiceTests
{
    private sealed class MockHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FakeSettingsService : IWebSearchSettingsService
    {
        private WebSearchSettings _settings;
        public event Action<WebSearchSettings>? OnSettingsChanged;

        public FakeSettingsService(WebSearchSettings? settings = null)
        {
            _settings = settings ?? new WebSearchSettings();
        }

        public WebSearchSettings GetSettings() => _settings.Clone();
        public Task<WebSearchSettings> LoadSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(GetSettings());
        public Task UpdateSettingsAsync(WebSearchSettings settings, CancellationToken cancellationToken = default)
        {
            _settings = settings.Clone();
            OnSettingsChanged?.Invoke(_settings);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSecretStore : IApiKeySecretStore
    {
        public string? KeyringOllamaKey { get; set; }
        public string? EnvOllamaKey { get; set; }

        public event EventHandler<ApiKeySecretChangedEventArgs>? SecretChanged;

        public bool IsKeyringAvailable() => true;
        public string? GetOpenAiApiKey(string? endpoint) => null;
        public string? ResolveEffectiveOpenAiApiKey(string? endpoint) => null;
        public bool HasOpenAiApiKey(string? endpoint) => false;
        public void SetOpenAiApiKey(string endpoint, string apiKey) { }
        public void DeleteOpenAiApiKey(string endpoint) { }

        public string? GetOllamaWebSearchApiKey() =>
            string.IsNullOrWhiteSpace(KeyringOllamaKey) ? null : KeyringOllamaKey.Trim();

        public string? ResolveEffectiveOllamaWebSearchApiKey()
        {
            if (!string.IsNullOrWhiteSpace(KeyringOllamaKey))
            {
                return KeyringOllamaKey.Trim();
            }

            return string.IsNullOrWhiteSpace(EnvOllamaKey) ? null : EnvOllamaKey.Trim();
        }

        public bool HasOllamaWebSearchApiKey() => !string.IsNullOrWhiteSpace(GetOllamaWebSearchApiKey());

        public void SetOllamaWebSearchApiKey(string apiKey)
        {
            KeyringOllamaKey = apiKey.Trim();
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OllamaWebSearch, null));
        }

        public void DeleteOllamaWebSearchApiKey()
        {
            KeyringOllamaKey = null;
            SecretChanged?.Invoke(this, new ApiKeySecretChangedEventArgs(ApiKeySecretKind.OllamaWebSearch, null));
        }

        public IReadOnlyCollection<string> GetKnownActiveSecrets()
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(KeyringOllamaKey)) list.Add(KeyringOllamaKey.Trim());
            if (!string.IsNullOrWhiteSpace(EnvOllamaKey)) list.Add(EnvOllamaKey.Trim());
            return list;
        }
    }

    private static OllamaWebSearchService CreateService(
        HttpClient client,
        IWebSearchSettingsService? settingsService = null,
        IApiKeySecretStore? secretStore = null,
        string? explicitApiKey = null,
        string? explicitEndpoint = null,
        SecurityOptions? securityOptions = null) =>
        new(
            client,
            settingsService ?? new FakeSettingsService(),
            secretStore ?? new FakeSecretStore(),
            Options.Create(securityOptions ?? new SecurityOptions()),
            NullLogger<OllamaWebSearchService>.Instance,
            explicitApiKey,
            explicitEndpoint);

    [Fact]
    public void Constructors_RejectNullDependencies()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);
        var settingsService = new FakeSettingsService();
        var secretStore = new FakeSecretStore();
        var secOptions = Options.Create(new SecurityOptions());
        var logger = NullLogger<OllamaWebSearchService>.Instance;

        Assert.Throws<ArgumentNullException>(() => new OllamaWebSearchService(null!, settingsService, secretStore, secOptions, logger));
        Assert.Throws<ArgumentNullException>(() => new OllamaWebSearchService(client, null!, secretStore, secOptions, logger));
        Assert.Throws<ArgumentNullException>(() => new OllamaWebSearchService(client, settingsService, null!, secOptions, logger));
        Assert.Throws<ArgumentNullException>(() => new OllamaWebSearchService(client, settingsService, secretStore, null!, logger));
        Assert.Throws<ArgumentNullException>(() => new OllamaWebSearchService(client, settingsService, secretStore, secOptions, null!));
    }

    [Fact]
    public void IsConfigured_False_WhenNoApiKeyProvided()
    {
        var originalAirGap = Environment.GetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, null);

            var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
            var client = new HttpClient(handler);

            var service = CreateService(client, explicitApiKey: null);

            Assert.False(service.IsConfigured);
            Assert.False(service.IsEnabled);
            Assert.Equal(WebSearchConstants.UnconfiguredDisabledReason, service.DisabledReason);
            Assert.Equal(WebSearchSettings.DefaultProvider, service.ProviderName);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, originalAirGap);
        }
    }

    [Fact]
    public void IsConfigured_True_WhenExplicitApiKeyProvided()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);

        var service = CreateService(client, explicitApiKey: "ollama_key_123");

        Assert.True(service.IsConfigured);
        Assert.True(service.IsEnabled);
        Assert.Null(service.DisabledReason);
    }

    [Fact]
    public void GetEffectiveApiKey_FollowsExplicitOverrideThenKeyringThenEnvVarPrecedence()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);
        var secretStore = new FakeSecretStore
        {
            KeyringOllamaKey = "keyring_key_2",
            EnvOllamaKey = "env_key_3"
        };

        var withExplicit = CreateService(client, secretStore: secretStore, explicitApiKey: "explicit_key_1");
        Assert.Equal("explicit_key_1", withExplicit.GetEffectiveApiKey());

        var withKeyring = CreateService(client, secretStore: secretStore, explicitApiKey: null);
        Assert.Equal("keyring_key_2", withKeyring.GetEffectiveApiKey());

        secretStore.KeyringOllamaKey = null;
        Assert.Equal("env_key_3", withKeyring.GetEffectiveApiKey());
    }

    [Fact]
    public void IsEnabled_False_And_DisabledReason_WhenAirGappedModeActive_EvenWithKeyringKey()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);
        var secOptions = new SecurityOptions { AirGappedMode = true };
        var secretStore = new FakeSecretStore { KeyringOllamaKey = "ollama_keyring_key_123" };

        var service = CreateService(client, secretStore: secretStore, securityOptions: secOptions);

        Assert.True(service.IsConfigured);
        Assert.False(service.IsEnabled);
        Assert.Equal("Web search is disabled in Air-Gapped mode (external cloud search to ollama.com is prohibited).", service.DisabledReason);
    }

    [Fact]
    public async Task IsEnabled_False_And_AirGappedReason_TakesPrecedence_WhenUnconfiguredAndAirGapped()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);
        var secOptions = new SecurityOptions { AirGappedMode = true };

        var service = CreateService(client, explicitApiKey: null, securityOptions: secOptions);

        Assert.False(service.IsConfigured);
        Assert.False(service.IsEnabled);
        Assert.Equal(WebSearchConstants.AirGappedDisabledReason, service.DisabledReason);

        var ex = await Assert.ThrowsAsync<AirGappedOperationException>(() => service.SearchAsync("test query"));
        Assert.Contains("Air-Gapped mode", ex.Message);
    }

    [Fact]
    public async Task SearchAsync_ThrowsAirGappedOperationException_WhenAirGappedModeActive()
    {
        bool requestAttempted = false;
        var handler = new MockHttpMessageHandler((req, ct) =>
        {
            requestAttempted = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var client = new HttpClient(handler);
        var secOptions = new SecurityOptions { AirGappedMode = true };
        var service = CreateService(client, explicitApiKey: "ollama_key_123", securityOptions: secOptions);

        var ex = await Assert.ThrowsAsync<AirGappedOperationException>(() => service.SearchAsync("test query"));
        Assert.Contains("Air-Gapped mode", ex.Message);
        Assert.False(requestAttempted, "Outbound HTTP request must not be attempted in Air-Gapped mode.");
    }

    [Fact]
    public async Task SearchAsync_ThrowsInvalidOperationException_WhenUnconfigured()
    {
        var originalAirGap = Environment.GetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, null);

            var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
            var client = new HttpClient(handler);
            var service = CreateService(client, explicitApiKey: "");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchAsync("test query"));
            Assert.Contains("OLLAMA_API_KEY is not configured", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SecurityOptions.AirGappedEnvironmentVariable, originalAirGap);
        }
    }

    [Fact]
    public async Task SearchAsync_ReturnsEmpty_WhenQueryIsWhitespace()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);
        var service = CreateService(client, explicitApiKey: "test_key");

        var response = await service.SearchAsync("   ");

        Assert.Empty(response.Results);
    }

    [Fact]
    public async Task SearchAsync_SendsCorrectRequestAndParsesResults_UsingSecretStoreKey()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        var handler = new MockHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var sampleResponse = new
            {
                results = new[]
                {
                    new { title = "Ollama Documentation", url = "https://ollama.com/docs", content = "Official documentation for running LLMs." },
                    new { title = "GitHub - Ollama", url = "https://github.com/ollama/ollama", content = "Get up and running with large language models." }
                }
            };

            var json = JsonSerializer.Serialize(sampleResponse);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });

        var client = new HttpClient(handler);
        var secretStore = new FakeSecretStore { KeyringOllamaKey = "ollama_secret_456" };
        var service = CreateService(client, secretStore: secretStore);

        var result = await service.SearchAsync("Ollama local LLM", 5);

        Assert.NotNull(capturedRequest);
        Assert.Equal(HttpMethod.Post, capturedRequest.Method);
        Assert.Equal("Bearer", capturedRequest.Headers.Authorization?.Scheme);
        Assert.Equal("ollama_secret_456", capturedRequest.Headers.Authorization?.Parameter);

        Assert.NotNull(capturedBody);
        Assert.Contains("\"query\":\"Ollama local LLM\"", capturedBody);
        Assert.Contains("\"max_results\":5", capturedBody);

        Assert.Equal(2, result.Results.Count);
        Assert.Equal("Ollama Documentation", result.Results[0].Title);
        Assert.Equal("https://ollama.com/docs", result.Results[0].Url);
        Assert.Equal("Official documentation for running LLMs.", result.Results[0].Content);
    }

    [Fact]
    public async Task SearchAsync_ClampsMaxResultsTo10()
    {
        string? capturedBody = null;

        var handler = new MockHttpMessageHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"results\":[]}", System.Text.Encoding.UTF8, "application/json")
            };
        });

        var client = new HttpClient(handler);
        var service = CreateService(client, explicitApiKey: "test_key");

        await service.SearchAsync("test query", 25);

        Assert.NotNull(capturedBody);
        Assert.Contains("\"max_results\":10", capturedBody);
    }

    [Fact]
    public async Task SearchAsync_ThrowsHttpRequestException_OnApiError()
    {
        var handler = new MockHttpMessageHandler((req, ct) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("Invalid API key provided", System.Text.Encoding.UTF8, "text/plain")
            });
        });

        var client = new HttpClient(handler);
        var service = CreateService(client, explicitApiKey: "bad_key");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => service.SearchAsync("query"));
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Contains("Invalid API key provided", ex.Message);
    }

    [Fact]
    public async Task TestConnectionAsync_ReturnsSuccessTuple()
    {
        var handler = new MockHttpMessageHandler((req, ct) =>
        {
            var sample = new
            {
                results = new[] { new { title = "Ollama", url = "https://ollama.com", content = "Local models" } }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(sample), System.Text.Encoding.UTF8, "application/json")
            });
        });

        var client = new HttpClient(handler);
        var service = CreateService(client, explicitApiKey: "test_key");

        var (success, message, count, elapsed) = await service.TestConnectionAsync("Ollama");

        Assert.True(success);
        Assert.Equal(1, count);
        Assert.Contains("Successfully connected", message);
    }

    [Fact]
    public async Task TestConnectionAsync_ReturnsFailureTuple_OnException()
    {
        var handler = new MockHttpMessageHandler((req, ct) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("Access denied", System.Text.Encoding.UTF8, "text/plain")
            });
        });

        var client = new HttpClient(handler);
        var service = CreateService(client, explicitApiKey: "bad_key");

        var (success, message, count, elapsed) = await service.TestConnectionAsync("Ollama");

        Assert.False(success);
        Assert.Equal(0, count);
        Assert.Contains("Access denied", message);
    }

    [Fact]
    public async Task TestConnectionAsync_ReturnsFailureTuple_WhenAirGapped()
    {
        var handler = new MockHttpMessageHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var client = new HttpClient(handler);
        var secOptions = new SecurityOptions { AirGappedMode = true };
        var service = CreateService(client, explicitApiKey: "test_key", securityOptions: secOptions);

        var (success, message, count, elapsed) = await service.TestConnectionAsync("Ollama");

        Assert.False(success);
        Assert.Equal(0, count);
        Assert.Contains("Air-Gapped mode", message);
    }
}
