using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Infrastructure.Inference;

namespace NightCodeForge.Infrastructure.Tests.Inference;

public class OpenAiEndpointProbeServiceTests
{
    private sealed class DelegatingHandlerStub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> asyncHandler) : HttpMessageHandler
    {
        public DelegatingHandlerStub(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this((req, _) => Task.FromResult(handler(req)))
        {
        }

        public List<HttpRequestMessage> CapturedRequests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedRequests.Add(request);
            return asyncHandler(request, cancellationToken);
        }
    }

    private sealed class ThrowingReadStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromException<int>(exception);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromException<int>(exception);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static IOptionsMonitor<SecurityOptions> CreateSecurityOptions(bool airGappedMode = false)
    {
        var mock = new Mock<IOptionsMonitor<SecurityOptions>>();
        mock.SetupGet(m => m.CurrentValue).Returns(new SecurityOptions { AirGappedMode = airGappedMode });
        return mock.Object;
    }

    [Fact]
    public async Task ProbeEndpointAsync_WithOpenRouterUrlAndApiKeyOverride_HitsOpenRouterModelsAndSkipsSecretStore()
    {
        var responseJson = """
        {
          "data": [
            { "id": "openai/gpt-4o", "context_length": 128000 },
            { "id": "anthropic/claude-sonnet-4", "context_length": 200000 }
          ]
        }
        """;

        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responseJson)
        });

        var httpClient = new HttpClient(stub) { BaseAddress = new Uri("http://localhost:11434/") };
        var secretStoreMock = new Mock<IApiKeySecretStore>(MockBehavior.Strict);

        var service = new OpenAiEndpointProbeService(
            httpClient,
            secretStoreMock.Object,
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            ApiKeyOverride: "  sk-or-v1-live-override  "));

        Assert.True(result.IsSuccess);
        Assert.True(result.IsDiscoveryImplemented);
        Assert.Equal(2, result.DiscoveredCount);
        Assert.NotNull(result.VerifiedModels);
        Assert.Equal(["openai/gpt-4o", "anthropic/claude-sonnet-4"], result.VerifiedModels.Select(m => m.ModelId).ToArray());

        var request = Assert.Single(stub.CapturedRequests);
        Assert.Equal("https://openrouter.ai/api/v1/models", request.RequestUri?.AbsoluteUri);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("sk-or-v1-live-override", request.Headers.Authorization?.Parameter);

        secretStoreMock.Verify(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task ProbeEndpointAsync_WithBlankApiKeyOverride_ResolvesSecretStoreOnceAcrossMultiple404Candidates()
    {
        var stub = new DelegatingHandlerStub(req =>
        {
            if (req.RequestUri?.AbsolutePath == "/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"local-model"}]}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var httpClient = new HttpClient(stub);
        var secretStoreMock = new Mock<IApiKeySecretStore>();
        secretStoreMock
            .Setup(s => s.ResolveEffectiveOpenAiApiKey("http://localhost:1234"))
            .Returns("sk-keyring-stored");

        var service = new OpenAiEndpointProbeService(
            httpClient,
            secretStoreMock.Object,
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "http://localhost:1234",
            ApiKeyOverride: "   "));

        Assert.True(result.IsSuccess);
        Assert.Equal(3, stub.CapturedRequests.Count);
        Assert.All(stub.CapturedRequests, r =>
        {
            Assert.Equal("Bearer", r.Headers.Authorization?.Scheme);
            Assert.Equal("sk-keyring-stored", r.Headers.Authorization?.Parameter);
        });
        secretStoreMock.Verify(s => s.ResolveEffectiveOpenAiApiKey("http://localhost:1234"), Times.Once);
    }

    [Fact]
    public async Task ProbeEndpointAsync_OrganizationIdHeader_TransmittedWhenPresentAndOmittedWhenBlank()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gpt-4o"}]}""")
        });

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1",
            ApiKeyOverride: "sk-test",
            OrganizationId: "  org-123  "));

        await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1",
            ApiKeyOverride: "sk-test",
            OrganizationId: "   "));

        Assert.Equal(2, stub.CapturedRequests.Count);
        Assert.True(stub.CapturedRequests[0].Headers.Contains("OpenAI-Organization"));
        Assert.Equal("org-123", stub.CapturedRequests[0].Headers.GetValues("OpenAI-Organization").Single());
        Assert.False(stub.CapturedRequests[1].Headers.Contains("OpenAI-Organization"));
    }

    [Fact]
    public async Task ProbeEndpointAsync_AppliesAllowedModelsFilter_AndSupports404ManualFallback()
    {
        var discoveryStub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"model-a","context_length":32768},{"id":"model-b","context_length":65536}]}""")
        });

        var allowed = new List<OpenAiAllowedModel>
        {
            new() { ModelId = "model-b", DisplayName = "Filtered Model B", ContextWindowTokens = 128000 }
        };

        var discoveryService = new OpenAiEndpointProbeService(
            new HttpClient(discoveryStub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var filteredResult = await discoveryService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            AllowedModels: allowed));

        Assert.True(filteredResult.IsSuccess);
        Assert.True(filteredResult.IsDiscoveryImplemented);
        Assert.Equal(2, filteredResult.DiscoveredCount);
        var model = Assert.Single(filteredResult.VerifiedModels!);
        Assert.Equal("model-b", model.ModelId);
        Assert.Equal("Filtered Model B", model.DisplayName);
        Assert.Equal(128000, model.ContextWindowTokens);

        var notFoundStub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var fallbackService = new OpenAiEndpointProbeService(
            new HttpClient(notFoundStub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var fallbackResult = await fallbackService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://custom-gateway.test/v1",
            AllowedModels: allowed));

        Assert.True(fallbackResult.IsSuccess);
        Assert.False(fallbackResult.IsDiscoveryImplemented);
        Assert.Equal(0, fallbackResult.DiscoveredCount);
        Assert.NotNull(fallbackResult.WarningMessage);
        Assert.Contains("Manual model configuration is active", fallbackResult.WarningMessage);
        Assert.Single(fallbackResult.VerifiedModels!);
    }

    [Theory]
    [InlineData("org-\r\ninjected")]
    [InlineData("org-café")]
    public async Task ProbeEndpointAsync_WithInvalidOrganizationIdChars_ReturnsFailureWithoutHttpCalls(string badOrgId)
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            OrganizationId: badOrgId));

        Assert.False(result.IsSuccess);
        Assert.Contains("Organization ID must not contain control characters", result.ErrorMessage);
        Assert.Empty(stub.CapturedRequests);
    }

    [Fact]
    public async Task ProbeEndpointAsync_WithUntrimmedOrWhitespaceSecretStoreKey_TrimsOrOmitsAuthHeader()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gpt-4o"}]}""")
        });

        var secretStoreMock = new Mock<IApiKeySecretStore>();
        secretStoreMock.SetupSequence(s => s.ResolveEffectiveOpenAiApiKey("https://api.openai.com/v1"))
            .Returns("  sk-from-keyring  ")
            .Returns("   ");

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            secretStoreMock.Object,
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var trimmedResult = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1"));
        var blankResult = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1"));

        Assert.True(trimmedResult.IsSuccess);
        Assert.True(blankResult.IsSuccess);
        Assert.Equal(2, stub.CapturedRequests.Count);
        Assert.Equal("sk-from-keyring", stub.CapturedRequests[0].Headers.Authorization?.Parameter);
        Assert.Null(stub.CapturedRequests[1].Headers.Authorization);
    }

    [Fact]
    public async Task ProbeEndpointAsync_StripsQueryAndFragmentFromEndpoint_AndOnlyTreatsSlashV1AsV1Suffix()
    {
        var stub = new DelegatingHandlerStub(req =>
        {
            if (req.RequestUri?.AbsoluteUri == "https://openrouter.ai/api/v1/models" ||
                req.RequestUri?.AbsoluteUri == "https://example.com/proxy-v1/v1/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"m1"}]}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var queryResult = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1?foo=bar#frag"));
        var proxyV1Result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://example.com/proxy-v1"));

        Assert.True(queryResult.IsSuccess);
        Assert.True(proxyV1Result.IsSuccess);
        Assert.Equal("https://openrouter.ai/api/v1/models", stub.CapturedRequests[0].RequestUri?.AbsoluteUri);
        Assert.Equal("https://example.com/proxy-v1/v1/models", stub.CapturedRequests[1].RequestUri?.AbsoluteUri);
    }

    [Fact]
    public async Task ProbeEndpointAsync_WhenTransportOrResponseBodyThrowsIOException_ReturnsDiagnosticFailure()
    {
        var httpIoStub = new DelegatingHandlerStub(_ =>
            throw new HttpIOException(HttpRequestError.ResponseEnded, "Mid-stream connection reset"));

        var httpIoService = new OpenAiEndpointProbeService(
            new HttpClient(httpIoStub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var httpIoResult = await httpIoService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1"));

        Assert.False(httpIoResult.IsSuccess);
        Assert.Contains("Connection failed", httpIoResult.ErrorMessage);
        Assert.Contains("Mid-stream connection reset", httpIoResult.ErrorMessage);

        var bodyStub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ThrowingReadStream(new IOException("Stream read failed")))
        });

        var bodyService = new OpenAiEndpointProbeService(
            new HttpClient(bodyStub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var bodyResult = await bodyService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1"));

        Assert.False(bodyResult.IsSuccess);
        Assert.Contains("Connection failed", bodyResult.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_WhenTimedOut_StopsOnFirstHungCandidate_AndCallerCancellationThrows()
    {
        var hangingStub = new DelegatingHandlerStub(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var timedOutResult = await OpenAiEndpointProbeService.ProbeAsync(
            new HttpClient(hangingStub),
            Mock.Of<IApiKeySecretStore>(),
            NullLogger<OpenAiEndpointProbeService>.Instance,
            new OpenAiEndpointProbeRequest(Endpoint: "http://localhost:1234"),
            fallbackBaseAddress: null,
            probeTimeout: TimeSpan.FromMilliseconds(50),
            airGappedMode: false,
            cancellationToken: CancellationToken.None);

        Assert.False(timedOutResult.IsSuccess);
        Assert.Contains("Connection timed out", timedOutResult.ErrorMessage);
        Assert.Single(hangingStub.CapturedRequests);

        using var callerCts = new CancellationTokenSource();
        callerCts.CancelAfter(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OpenAiEndpointProbeService.ProbeAsync(
                new HttpClient(hangingStub),
                Mock.Of<IApiKeySecretStore>(),
                NullLogger<OpenAiEndpointProbeService>.Instance,
                new OpenAiEndpointProbeRequest(Endpoint: "http://localhost:1234"),
                fallbackBaseAddress: null,
                probeTimeout: TimeSpan.FromSeconds(10),
                airGappedMode: false,
                cancellationToken: callerCts.Token));
    }

    [Fact]
    public async Task ProbeEndpointAsync_When200ReturnsEmptyModelsWithManualAllowedModels_SetsDiscoveredCountZero()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[]}""")
        });

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1",
            AllowedModels:
            [
                new OpenAiAllowedModel { ModelId = "manual-model", DisplayName = "Manual Model", ContextWindowTokens = 65536 }
            ]));

        Assert.True(result.IsSuccess);
        Assert.True(result.IsDiscoveryImplemented);
        Assert.Equal(0, result.DiscoveredCount);
        Assert.NotNull(result.WarningMessage);
        Assert.Contains("Configured manual models are active", result.WarningMessage);
        var model = Assert.Single(result.VerifiedModels!);
        Assert.Equal("manual-model", model.ModelId);
    }

    [Fact]
    public async Task ProbeEndpointAsync_WithNullEntryInAllowedModels_IgnoresNullSafely()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gpt-4o","context_length":128000}]}""")
        });

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var allowedWithNull = new OpenAiAllowedModel[]
        {
            null!,
            new() { ModelId = "gpt-4o", DisplayName = "GPT-4o" }
        };

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1",
            AllowedModels: allowedWithNull));

        Assert.True(result.IsSuccess);
        var model = Assert.Single(result.VerifiedModels!);
        Assert.Equal("gpt-4o", model.ModelId);

        var manualOnly = OpenAiEndpointProbeService.GetManualAllowedModels(allowedWithNull, 32768);
        Assert.Single(manualOnly);
    }

    [Theory]
    [InlineData("not-a-uri")]
    [InlineData("ftp://openrouter.ai/api/v1")]
    [InlineData("")]
    public async Task ProbeEndpointAsync_WithInvalidEndpointUri_ReturnsFailureWithoutHttpCalls(string endpoint)
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(Endpoint: endpoint));

        Assert.False(result.IsSuccess);
        Assert.False(result.IsDiscoveryImplemented);
        Assert.Contains("No valid endpoint URI configured", result.ErrorMessage);
        Assert.Empty(stub.CapturedRequests);
    }

    [Theory]
    [InlineData("sk-has space")]
    [InlineData("sk-has\nnewline")]
    [InlineData("sk-nonascii-é")]
    public async Task ProbeEndpointAsync_WithInvalidApiKeyCharacters_ReturnsSanitizedErrorWithoutEchoingKey(string badKey)
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            ApiKeyOverride: badKey));

        Assert.False(result.IsSuccess);
        Assert.Contains("Invalid API key format", result.ErrorMessage);
        Assert.DoesNotContain(badKey, result.ErrorMessage);
        Assert.Empty(stub.CapturedRequests);
    }

    [Fact]
    public async Task ProbeEndpointAsync_WhenSecretStoreThrows_ReturnsDiagnosticFailureWithoutHttpCalls()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var secretStoreMock = new Mock<IApiKeySecretStore>();
        secretStoreMock
            .Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>()))
            .Throws(new SecretStoreException("OS keyring locked"));

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            secretStoreMock.Object,
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1"));

        Assert.False(result.IsSuccess);
        Assert.Equal("OS keyring locked", result.ErrorMessage);
        Assert.Empty(stub.CapturedRequests);
    }

    [Theory]
    [InlineData(LlmProviderType.Ollama)]
    [InlineData(LlmProviderType.OllamaRouter)]
    [InlineData(LlmProviderType.OpenAiCompatible)]
    public void AddNightCodeForgeInference_RegistersAndResolvesOpenAiEndpointProbeService_ForAllProviderTypes(LlmProviderType providerType)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IApiKeySecretStore>());
        services.AddNightCodeForgeInference(providerType);

        using var provider = services.BuildServiceProvider();
        var probeService = provider.GetRequiredService<IOpenAiEndpointProbeService>();

        Assert.IsType<OpenAiEndpointProbeService>(probeService);
    }

    [Fact]
    public void OpenAiEndpointProbeRequest_ToString_RedactsApiKeyOverride()
    {
        var withKey = new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            ApiKeyOverride: "sk-or-v1-super-secret-token",
            OrganizationId: "org-123",
            AllowedModels: [new OpenAiAllowedModel { ModelId = "gpt-4o" }]);

        var formattedWithKey = withKey.ToString();
        Assert.DoesNotContain("sk-or-v1-super-secret-token", formattedWithKey);
        Assert.Contains("<redacted>", formattedWithKey);
        Assert.Contains("https://openrouter.ai/api/v1", formattedWithKey);
        Assert.Contains("1 item(s)", formattedWithKey);

        var withoutKey = new OpenAiEndpointProbeRequest(Endpoint: "https://openrouter.ai/api/v1", ApiKeyOverride: "   ");
        var formattedWithoutKey = withoutKey.ToString();
        Assert.Contains("<none>", formattedWithoutKey);
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>Login</body></html>")]
    [InlineData("""{"status":"ok"}""")]
    public async Task ProbeEndpointAsync_When200ReturnsHtmlOrUnrecognizedJson_ReturnsFailureAndNotDiscoveryImplemented(string payload)
    {
        var failureStub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload)
        });

        var failureService = new OpenAiEndpointProbeService(
            new HttpClient(failureStub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var failureResult = await failureService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1"));

        Assert.False(failureResult.IsSuccess);
        Assert.False(failureResult.IsDiscoveryImplemented);
        Assert.NotNull(failureResult.ErrorMessage);
        Assert.Contains("unrecognized model catalog payload", failureResult.ErrorMessage);

        // Candidate 1 returning HTML falls through to Candidate 2 returning a valid catalog
        var fallthroughStub = new DelegatingHandlerStub(req =>
        {
            if (req.RequestUri?.AbsolutePath == "/api/v1/models")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"fallback-model"}]}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload)
            };
        });

        var fallthroughService = new OpenAiEndpointProbeService(
            new HttpClient(fallthroughStub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var fallthroughResult = await fallthroughService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "http://localhost:1234"));

        Assert.True(fallthroughResult.IsSuccess);
        Assert.True(fallthroughResult.IsDiscoveryImplemented);
        var model = Assert.Single(fallthroughResult.VerifiedModels!);
        Assert.Equal("fallback-model", model.ModelId);
    }

    [Fact]
    public async Task ProbeEndpointAsync_WithOnlyNullOrBlankAllowedModels_ReturnsAllDiscoveredModels()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"gpt-4o"},{"id":"claude-sonnet-4"}]}""")
        });

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var blankOnlyAllowed = new OpenAiAllowedModel[]
        {
            null!,
            new() { ModelId = "   " }
        };

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://api.openai.com/v1",
            AllowedModels: blankOnlyAllowed));

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.DiscoveredCount);
        Assert.Equal(["gpt-4o", "claude-sonnet-4"], result.VerifiedModels!.Select(m => m.ModelId).ToArray());
    }

    [Fact]
    public async Task ProbeEndpointAsync_StripsUserInfoAndQueryFromDiagnosticErrorsAndRequests()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://user:secretpass@api.openai.com/v1?token=secret-token"));

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.ErrorMessage);
        Assert.DoesNotContain("secretpass", result.ErrorMessage);
        Assert.DoesNotContain("secret-token", result.ErrorMessage);
        Assert.All(stub.CapturedRequests, req =>
        {
            Assert.DoesNotContain("secretpass", req.RequestUri!.AbsoluteUri);
            Assert.DoesNotContain("secret-token", req.RequestUri!.AbsoluteUri);
        });

        // Also check fallback error message when no candidate is reached (e.g. keyring failure or empty error)
        var secretStoreMock = new Mock<IApiKeySecretStore>();
        secretStoreMock
            .Setup(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>()))
            .Throws(new SecretStoreException("OS keyring locked"));

        var keyringService = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            secretStoreMock.Object,
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var keyringResult = await keyringService.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://user:secretpass@api.openai.com/v1?token=secret-token"));

        Assert.False(keyringResult.IsSuccess);
        Assert.DoesNotContain("secretpass", keyringResult.ErrorMessage);
        Assert.DoesNotContain("secret-token", keyringResult.ErrorMessage);
    }

    [Fact]
    public async Task ProbeAsync_TimeoutMessage_UsesInvariantDecimalFormatting()
    {
        var hangingStub = new DelegatingHandlerStub(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var french = CultureInfo.GetCultureInfo("fr-FR");
            CultureInfo.CurrentCulture = french;
            CultureInfo.CurrentUICulture = french;

            var result = await OpenAiEndpointProbeService.ProbeAsync(
                new HttpClient(hangingStub),
                Mock.Of<IApiKeySecretStore>(),
                NullLogger<OpenAiEndpointProbeService>.Instance,
                new OpenAiEndpointProbeRequest(Endpoint: "http://localhost:1234"),
                fallbackBaseAddress: null,
                probeTimeout: TimeSpan.FromMilliseconds(150),
                airGappedMode: false,
                cancellationToken: CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.NotNull(result.ErrorMessage);
            Assert.Contains("0.2s.", result.ErrorMessage);
            Assert.DoesNotContain("0,2s.", result.ErrorMessage);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public async Task ProbeEndpointAsync_AndGetManualAllowedModels_PreserveAndOverrideCachedInputCostPerMillion()
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {
                  "data": [
                    {
                      "id": "anthropic/claude-sonnet-4",
                      "context_length": 200000,
                      "pricing": { "prompt": "0.000003", "completion": "0.000015", "input_cache_read": "0.0000003" }
                    },
                    {
                      "id": "openai/gpt-4o",
                      "context_length": 128000,
                      "pricing": { "prompt": "0.0000025", "completion": "0.000010", "input_cache_read": "0.00000125" }
                    }
                  ]
                }
                """)
        });

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var allowed = new List<OpenAiAllowedModel>
        {
            // Matched without override -> inherits discovered CachedInputCostPerMillion (0.3m)
            new() { ModelId = "anthropic/claude-sonnet-4", ContextWindowTokens = 200000 },
            // Matched with explicit override -> uses override (0.99m)
            new() { ModelId = "openai/gpt-4o", ContextWindowTokens = 128000, CachedInputCostPerMillion = 0.99m },
            // Unmatched manual entry -> keeps manual CachedInputCostPerMillion (0.15m)
            new() { ModelId = "custom/unmatched-model", ContextWindowTokens = 65536, PromptCostPerMillion = 1.0m, CompletionCostPerMillion = 2.0m, CachedInputCostPerMillion = 0.15m }
        };

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(
            Endpoint: "https://openrouter.ai/api/v1",
            AllowedModels: allowed));

        Assert.True(result.IsSuccess);
        var verified = result.VerifiedModels!.ToDictionary(m => m.ModelId);
        Assert.Equal(0.3m, verified["anthropic/claude-sonnet-4"].CachedInputCostPerMillion);
        Assert.Equal(0.99m, verified["openai/gpt-4o"].CachedInputCostPerMillion);
        Assert.Equal(0.15m, verified["custom/unmatched-model"].CachedInputCostPerMillion);

        var manualOnly = OpenAiEndpointProbeService.GetManualAllowedModels(allowed, 32768)
            .ToDictionary(m => m.ModelId);
        Assert.Null(manualOnly["anthropic/claude-sonnet-4"].CachedInputCostPerMillion);
        Assert.Equal(0.99m, manualOnly["openai/gpt-4o"].CachedInputCostPerMillion);
        Assert.Equal(0.15m, manualOnly["custom/unmatched-model"].CachedInputCostPerMillion);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1")]
    [InlineData("https://openrouter.ai/api/v1")]
    [InlineData("http://192.168.1.50:1234/v1")]
    [InlineData("http://127.0.0.2:1234/v1")]
    public async Task ProbeEndpointAsync_WhenAirGappedModeEnabled_ThrowsAirGappedOperationExceptionForNonLoopbackWithoutHttpOrSecretCalls(string endpoint)
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var secretStoreMock = new Mock<IApiKeySecretStore>(MockBehavior.Strict);
        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            secretStoreMock.Object,
            CreateSecurityOptions(airGappedMode: true),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        await Assert.ThrowsAsync<AirGappedOperationException>(() =>
            service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(Endpoint: endpoint)));

        Assert.Empty(stub.CapturedRequests);
        secretStoreMock.Verify(s => s.ResolveEffectiveOpenAiApiKey(It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData("http://localhost:1234/v1")]
    [InlineData("http://127.0.0.1:8000/v1")]
    [InlineData("http://[::1]:1234/v1")]
    public async Task ProbeEndpointAsync_WhenAirGappedModeEnabled_AllowsExplicitLoopbackEndpoints(string endpoint)
    {
        var stub = new DelegatingHandlerStub(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"id":"local-model"}]}""")
        });
        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            Mock.Of<IApiKeySecretStore>(),
            CreateSecurityOptions(airGappedMode: true),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(Endpoint: endpoint));

        Assert.True(result.IsSuccess);
        Assert.Single(stub.CapturedRequests);
    }

    [Theory]
    [InlineData("http://localhost:1234/models", "http://localhost:1234", "http://localhost:1234/v1/models", "http://localhost:1234/v1")]
    [InlineData("http://localhost:1234/v1/chat/completions", "http://localhost:1234/v1", "http://localhost:1234/v1/models", "http://localhost:1234/v1")]
    [InlineData("https://proxy.corp/llm/v1/chat/completions", "https://proxy.corp/llm/v1", "https://proxy.corp/llm/v1/models", "https://proxy.corp/llm/v1")]
    [InlineData("https://openrouter.ai/chat/completions", "https://openrouter.ai", "https://openrouter.ai/api/v1/models", "https://openrouter.ai/api/v1")]
    public async Task ProbeEndpointAsync_StripsOperationSuffixesBeforeProbing_AndReturnsCanonicalResolvedBaseUrl(
        string rawEndpoint,
        string expectedKeyLookupEndpoint,
        string respondingModelsUrl,
        string expectedResolvedBaseUrl)
    {
        var stub = new DelegatingHandlerStub(req =>
        {
            if (string.Equals(req.RequestUri?.AbsoluteUri, respondingModelsUrl, StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"qwen3-coder"}]}""")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var secretStoreMock = new Mock<IApiKeySecretStore>();
        secretStoreMock.Setup(s => s.ResolveEffectiveOpenAiApiKey(expectedKeyLookupEndpoint)).Returns("sk-probe");

        var service = new OpenAiEndpointProbeService(
            new HttpClient(stub),
            secretStoreMock.Object,
            CreateSecurityOptions(airGappedMode: false),
            NullLogger<OpenAiEndpointProbeService>.Instance);

        var result = await service.ProbeEndpointAsync(new OpenAiEndpointProbeRequest(Endpoint: rawEndpoint));

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedResolvedBaseUrl, result.ResolvedBaseUrl);
        secretStoreMock.Verify(s => s.ResolveEffectiveOpenAiApiKey(expectedKeyLookupEndpoint), Times.Once);
    }
}
