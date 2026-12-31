using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Cli.ControlPlane;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneApiClientTimeoutTests
{
    [Fact]
    public void TimeoutConstants_MatchExpectedDurations()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), ControlPlaneApiClient.DefaultTimeout);
        Assert.Equal(TimeSpan.FromMinutes(30), ControlPlaneApiClient.LongOperationTimeout);
    }

    [Fact]
    public void LongOperationTimeoutOverride_RejectsOutOfRangeValues()
    {
        using var handler = new AsyncStubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
            {
                LongOperationTimeoutOverride = TimeSpan.Zero
            });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
            {
                LongOperationTimeoutOverride = TimeSpan.FromSeconds(-1)
            });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
            {
                LongOperationTimeoutOverride = TimeSpan.FromMilliseconds(uint.MaxValue)
            });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
            {
                LongOperationTimeoutOverride = TimeSpan.MaxValue
            });

        using var infiniteClient = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
        {
            LongOperationTimeoutOverride = Timeout.InfiniteTimeSpan
        };
        Assert.Equal(Timeout.InfiniteTimeSpan, infiniteClient.LongOperationTimeoutOverride);
    }

    [Fact]
    public async Task LongOperationEndpoints_BypassShortTimeout_AndSendExpectedHeadersAndBodies()
    {
        var recorded = new List<RecordedRequest>();
        using var handler = new AsyncStubHttpMessageHandler(async (req, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            var accept = req.Headers.Accept.Select(h => h.MediaType ?? string.Empty).ToArray();
            var actor = req.Headers.TryGetValues(ControlPlaneHeaders.Actor, out var vals) ? string.Join(",", vals) : null;
            var hasContent = req.Content is not null;
            var contentType = req.Content?.Headers.ContentType?.MediaType;
            var requestBody = req.Content is not null ? await req.Content.ReadAsStringAsync(ct) : null;
            recorded.Add(new RecordedRequest(
                req.Method,
                req.RequestUri!.PathAndQuery,
                accept,
                actor,
                req.Headers.Authorization?.Scheme,
                req.Headers.Authorization?.Parameter,
                hasContent,
                contentType,
                requestBody));

            var body = req.RequestUri.PathAndQuery switch
            {
                "/api/v1/diagnostics/doctor?workspaceId=2" =>
                    """{"scopeKind":"Workspace","workspaceId":2,"taskId":null,"isHealthy":true,"checks":[]}""",
                "/api/v1/remediation/recreate-container" =>
                    """{"scopeKind":"Workspace","workspaceId":2,"taskId":null,"containerName":"ncf-2","containerImage":"ncf-stack:v7","isContainerRunning":true,"driftDescription":null}""",
                "/api/v1/llm/preload" =>
                    """{"success":true,"modelId":"qwen3","selectedTarget":null,"contextTokens":8192,"numCtx":8192,"keepAliveSeconds":300,"loadAccepted":true,"residencyConfirmed":true}""",
                "/api/v1/tasks/7/retry-stage" =>
                    """{"taskId":7,"action":"retry-stage","status":"Open","actor":"cli:agent","message":"ok"}""",
                "/api/v1/workspaces" =>
                    """{"id":5,"uid":"00000000-0000-0000-0000-000000000005","name":"demo","emoji":null,"colorCode":null,"repositoryPath":"/repos/demo","defaultBaseBranch":"main","executionMode":"Container","containerImage":null,"containerName":null,"ext4MirrorPath":null,"wslDistribution":null,"buildTimeoutSeconds":null,"testTimeoutSeconds":null,"defaultWorkflowId":null,"globalSkillsInjectionMode":"None","gitHub":{"enabled":false,"repositoryOwner":null,"repositoryName":null,"issueTriageEnabled":false,"pullRequestDeliveryEnabled":false,"taskMirroringEnabled":false,"pollingIntervalMinutes":15},"statusCounts":{},"internalCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0,"createdAt":"2026-01-01T00:00:00Z"}""",
                _ => throw new InvalidOperationException($"Unexpected path: {req.RequestUri.PathAndQuery}")
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        });

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler, TimeSpan.FromMilliseconds(100));
        using var actorClient = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler, ControlPlaneActorValues.CliAgent);

        // Verify bypassing short _httpClient timeout (100ms < 250ms handler delay).
        var doctorResult = await client.GetDoctorAsync(workspaceId: 2, taskId: null, CancellationToken.None);
        Assert.True(doctorResult.IsSuccess);
        Assert.True(doctorResult.Value!.IsHealthy);

        var recreateResult = await client.RecreateContainerAsync(
            new RecreateContainerRequestDto(WorkspaceId: 2, TaskId: null, ReadOnly: false),
            CancellationToken.None);
        Assert.True(recreateResult.IsSuccess);
        Assert.Equal("ncf-2", recreateResult.Value!.ContainerName);

        var preloadResult = await client.PreloadLlmModelAsync(
            new LlmPreloadRequestDto("qwen3", 8192),
            CancellationToken.None);
        Assert.True(preloadResult.IsSuccess);
        Assert.True(preloadResult.Value!.Success);
        Assert.Equal("qwen3", preloadResult.Value!.ModelId);

        var retryRecreateResult = await client.RetryStageAsync(
            7,
            new RetryStageRequestDto(RecreateContainer: true),
            CancellationToken.None);
        Assert.True(retryRecreateResult.IsSuccess);

        var createWorkspaceResult = await client.CreateWorkspaceAsync(
            new CreateWorkspaceRequestDto("/repos/demo", Name: "demo"),
            CancellationToken.None);
        Assert.True(createWorkspaceResult.IsSuccess);
        Assert.Equal("demo", createWorkspaceResult.Value!.Name);

        // Verify Accept: application/json and X-Ncf-Actor headers with actor-configured client.
        var actorDoctor = await actorClient.GetDoctorAsync(workspaceId: 2, taskId: null, CancellationToken.None);
        var actorRecreate = await actorClient.RecreateContainerAsync(
            new RecreateContainerRequestDto(WorkspaceId: 2, TaskId: null, ReadOnly: false),
            CancellationToken.None);
        var actorPreload = await actorClient.PreloadLlmModelAsync(
            new LlmPreloadRequestDto("qwen3", 8192),
            CancellationToken.None);

        Assert.True(actorDoctor.IsSuccess);
        Assert.True(actorRecreate.IsSuccess);
        Assert.True(actorPreload.IsSuccess);

        Assert.Equal(8, recorded.Count);
        foreach (var entry in recorded)
        {
            Assert.Contains("application/json", entry.Accept);
            Assert.Equal("Bearer", entry.AuthScheme);
            Assert.Equal("test-key", entry.AuthParam);
        }

        // Verify GET doctor has no content, while mutating POSTs send application/json bodies.
        Assert.False(recorded[0].HasContent);
        Assert.Null(recorded[0].ContentType);

        Assert.True(recorded[1].HasContent);
        Assert.Equal("application/json", recorded[1].ContentType);
        using (var recreateDoc = JsonDocument.Parse(recorded[1].Body!))
        {
            Assert.Equal(2, recreateDoc.RootElement.GetProperty("workspaceId").GetInt32());
        }

        Assert.True(recorded[2].HasContent);
        Assert.Equal("application/json", recorded[2].ContentType);
        using (var preloadDoc = JsonDocument.Parse(recorded[2].Body!))
        {
            Assert.Equal("qwen3", preloadDoc.RootElement.GetProperty("modelId").GetString());
            Assert.Equal(8192, preloadDoc.RootElement.GetProperty("contextTokens").GetInt32());
        }

        Assert.True(recorded[3].HasContent);
        Assert.Equal("application/json", recorded[3].ContentType);
        Assert.True(recorded[4].HasContent);
        Assert.Equal("application/json", recorded[4].ContentType);

        Assert.All(recorded.Take(5), entry => Assert.Null(entry.Actor));
        Assert.All(recorded.Skip(5), entry => Assert.Equal(ControlPlaneActorValues.CliAgent, entry.Actor));
    }

    [Fact]
    public async Task RetryStageAsync_WhenRecreateContainerIsFalse_UsesShortTimeoutPath()
    {
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler, TimeSpan.FromMilliseconds(150));

        var result = await client.RetryStageAsync(
            7,
            new RetryStageRequestDto(RecreateContainer: false),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out after", result.ErrorMessage);
        Assert.Contains("/api/v1/tasks/7/retry-stage", result.ErrorMessage);
    }

    [Fact]
    public async Task LongOperation_WhenTimeoutExpires_ReturnsFailureWithDuration_InsteadOfThrowing()
    {
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
        {
            LongOperationTimeoutOverride = TimeSpan.FromSeconds(1)
        };

        var result = await client.GetDoctorAsync(workspaceId: 2, taskId: null, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("http://127.0.0.1:5270/api/v1/diagnostics/doctor?workspaceId=2", result.ErrorMessage);
        Assert.Contains("timed out after 1s.", result.ErrorMessage);
    }

    [Fact]
    public async Task LongOperation_WithSubSecondTimeout_FormatsMillisecondsInErrorMessage()
    {
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
        {
            LongOperationTimeoutOverride = TimeSpan.FromMilliseconds(200)
        };

        var result = await client.GetDoctorAsync(workspaceId: 2, taskId: null, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out after 200ms.", result.ErrorMessage);
    }

    [Fact]
    public async Task LongOperation_WithCallerOwnedHttpClientShorterTimeout_ReportsHttpClientTimeout()
    {
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMilliseconds(200)
        };
        using var client = new ControlPlaneApiClient(httpClient, "http://127.0.0.1:5270", "test-key")
        {
            LongOperationTimeoutOverride = TimeSpan.FromSeconds(30)
        };

        var result = await client.GetDoctorAsync(workspaceId: 2, taskId: null, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out after 200ms.", result.ErrorMessage);
        Assert.Equal(TimeSpan.FromMilliseconds(200), httpClient.Timeout);
    }

    [Fact]
    public async Task LongOperation_WhenTimeoutExpiresMidBodyRead_ReturnsFailureAndDisposesResponse()
    {
        var content = new StallingHttpContent();
        using var handler = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            }));

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler)
        {
            LongOperationTimeoutOverride = TimeSpan.FromMilliseconds(200)
        };

        var result = await client.GetDoctorAsync(workspaceId: 2, taskId: null, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out after 200ms.", result.ErrorMessage);
        Assert.True(content.IsDisposed);
    }

    [Fact]
    public async Task LongOperation_WhenCallerCancels_RethrowsOperationCanceledException()
    {
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.PreloadLlmModelAsync(new LlmPreloadRequestDto("qwen3", 8192), cts.Token));
    }

    [Fact]
    public async Task LongOperation_WhenHttpRequestExceptionOccurs_ReturnsUnreachableFailure()
    {
        using var handler = new AsyncStubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Connection refused"));

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler);

        var result = await client.RecreateContainerAsync(
            new RecreateContainerRequestDto(WorkspaceId: 2, TaskId: null, ReadOnly: false),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Unable to reach NightCodeForge server at 'http://127.0.0.1:5270'", result.ErrorMessage);
        Assert.Contains("Connection refused", result.ErrorMessage);
    }

    [Fact]
    public async Task GetStatusAsync_PreservesShortTimeoutBehavior()
    {
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler, TimeSpan.FromMilliseconds(150));

        var result = await client.GetStatusAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("timed out after", result.ErrorMessage);
        Assert.Contains("/api/v1/status", result.ErrorMessage);
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string[] Accept,
        string? Actor,
        string? AuthScheme,
        string? AuthParam,
        bool HasContent,
        string? ContentType,
        string? Body);

    private sealed class AsyncStubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class StallingHttpContent : HttpContent
    {
        public bool IsDisposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new NotSupportedException("Use cancellation-aware overload.");

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var chunk = Encoding.UTF8.GetBytes("{\"scopeKind\":");
            await stream.WriteAsync(chunk, cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
