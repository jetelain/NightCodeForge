using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Memory;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Configuration;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.Security;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneOverwatchEndpointsTests
{
    private sealed class TestHost : IAsyncDisposable
    {
        public string TempRoot { get; }
        public WebApplication App { get; }
        public Mock<IQueueControlService> QueueControl { get; } = new();
        public Mock<ILlmRuntimeControlService> LlmRuntime { get; } = new();
        public Mock<IOverwatchDiagnosticsService> Diagnostics { get; } = new();
        public Mock<IWorkflowRepository> WorkflowRepo { get; } = new();
        public Mock<IWorkspaceRepository> WorkspaceRepo { get; } = new();
        public Mock<IContainerEgressSettingsService> EgressSettings { get; } = new();
        public Mock<IEnvoyConfigGenerator> EnvoyConfigGenerator { get; } = new();
        public Mock<IMarkdownFetchSafetyService> MdFetchSafety { get; } = new();
        public Mock<ISandboxCustomizationUiService> SandboxUi { get; } = new();
        public InMemoryEventStream EventStream { get; } = new();

        public TestHost(string tempRoot, WebApplication app)
        {
            TempRoot = tempRoot;
            App = app;
        }

        public string BaseUrl => App.Urls.First();

        public async Task<string> MintKeyAsync(params string[] scopes)
        {
            var store = App.Services.GetRequiredService<IApiKeyStore>();
            var res = await store.CreateUserKeyAsync($"test-key-{Guid.NewGuid():N}", new ApiKeyCreateOptions
            {
                Scopes = scopes,
                ValidFor = TimeSpan.FromHours(1)
            });
            Assert.True(res.Success);
            return res.Created!.Key;
        }

        public HttpClient CreateClient(string? apiKey)
        {
            var client = new HttpClient { BaseAddress = new Uri(BaseUrl) };
            if (!string.IsNullOrEmpty(apiKey))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            if (Directory.Exists(TempRoot))
            {
                Directory.Delete(TempRoot, recursive: true);
            }
        }
    }

    private sealed class InMemoryEventStream : IControlPlaneEventStreamService
    {
        private readonly System.Threading.Channels.Channel<ControlPlaneEventRecord> _channel =
            System.Threading.Channels.Channel.CreateUnbounded<ControlPlaneEventRecord>();

        public void Publish(ControlPlaneEventRecord eventRecord) => _channel.Writer.TryWrite(eventRecord);

        public async IAsyncEnumerable<ControlPlaneEventRecord> SubscribeAsync(
            int? workspaceId,
            IReadOnlySet<string>? eventTypes,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var ev in _channel.Reader.ReadAllAsync(cancellationToken))
            {
                if (workspaceId.HasValue && ev.WorkspaceId != workspaceId) continue;
                if (eventTypes is { Count: > 0 } && !eventTypes.Contains(ev.EventType)) continue;
                yield return ev;
            }
        }
    }

    private static async Task<(TestHost Host, WebApplication App)> CreateWiredHostAsync(bool isStandby = false)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-1268e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var ownership = new Mock<IInstanceOwnershipStore>();
        ownership.Setup(o => o.IsStandby).Returns(isStandby);
        ownership.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = tempRoot,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.Configure<SecurityOptions>(opts => opts.AirGappedMode = false);
        builder.Services.Configure<LlmProviderOptions>(opts => opts.Endpoint = "http://localhost:11434");
        builder.Services.AddNightCodeForgeWebAuth(tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        builder.Services.AddSingleton<ISecretRedactor>(SecretRedactor.CreatePatternOnly());
        builder.Services.AddSingleton(ownership.Object);

        var queue = new Mock<IQueueControlService>();
        var llm = new Mock<ILlmRuntimeControlService>();
        var diag = new Mock<IOverwatchDiagnosticsService>();
        var wfRepo = new Mock<IWorkflowRepository>();
        wfRepo.Setup(r => r.GetWorkflowsAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var wsRepo = new Mock<IWorkspaceRepository>();
        var egress = new Mock<IContainerEgressSettingsService>();
        egress.Setup(s => s.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerEgressOptions { Enabled = false, Profile = EgressProfile.Unrestricted });
        var envoy = new Mock<IEnvoyConfigGenerator>();
        var mdFetch = new Mock<IMarkdownFetchSafetyService>();
        mdFetch.Setup(s => s.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MarkdownFetchSafetyConfig());
        var sandbox = new Mock<ISandboxCustomizationUiService>();
        var stream = new InMemoryEventStream();

        builder.Services.AddSingleton(queue.Object);
        builder.Services.AddSingleton(llm.Object);
        builder.Services.AddSingleton(diag.Object);
        builder.Services.AddSingleton<IControlPlaneEventStreamService>(stream);
        builder.Services.AddSingleton(wfRepo.Object);
        builder.Services.AddSingleton(wsRepo.Object);
        builder.Services.AddSingleton(egress.Object);
        builder.Services.AddSingleton(envoy.Object);
        builder.Services.AddSingleton(mdFetch.Object);
        builder.Services.AddSingleton(sandbox.Object);

        builder.Services.AddSingleton(Mock.Of<ITaskRepository>());
        builder.Services.AddSingleton(Mock.Of<ITaskDiskSyncCoordinator>());
        builder.Services.AddSingleton(Mock.Of<ITaskOrchestrator>());
        builder.Services.AddSingleton(Mock.Of<ITaskPullRequestService>());
        builder.Services.AddSingleton(Mock.Of<IEnvironmentRemediationService>());
        builder.Services.AddSingleton(Mock.Of<IOperationsControlService>());
        builder.Services.AddSingleton(Mock.Of<IWorkflowPipelineProvider>());
        builder.Services.AddSingleton(Mock.Of<IControlPlaneQueryService>());
        builder.Services.AddScoped<IControlPlaneMutationService, ControlPlaneMutationService>();
        builder.Services.AddSingleton(Mock.Of<NightCodeForge.Core.Interfaces.IContainerStackImageMaintenanceService>());
        builder.Services.AddSingleton(Mock.Of<IWorkspaceProvisioningService>());
        builder.Services.AddSingleton(Mock.Of<IWorkspaceLifecycleService>());
        builder.Services.AddSingleton(Mock.Of<ILlmConfigurationWriter>());
        builder.Services.AddSingleton(Mock.Of<ILlmWorkerConcurrencyManager>());
        builder.Services.AddSingleton(Mock.Of<ISecurityOptionsConfigurationWriter>());
        builder.Services.AddSingleton(Mock.Of<IApiKeySecretStore>());
        builder.Services.AddSingleton(Mock.Of<IAgentProfileSettingsService>());
        builder.Services.AddSingleton(Mock.Of<ISecuritySettingsService>());
        builder.Services.AddSingleton(Mock.Of<IWebSearchSettingsService>());
        builder.Services.AddSingleton(Mock.Of<IGlobalOptimizationSettingsService>());
        builder.Services.AddSingleton(Mock.Of<IWorkspaceMemoryService>());
        builder.Services.AddSingleton(Mock.Of<IGitHubDeviceAuthService>());
        builder.Services.AddSingleton(Mock.Of<IGitHubClientService>());
        builder.Services.AddSingleton(Mock.Of<Hangfire.IRecurringJobManager>());
        builder.Services.AddScoped<GitHubSettingsUiService>();
        builder.Services.AddScoped<ControlPlaneGitHubSettingsFacade>();
        builder.Services.AddScoped<IControlPlaneWorkspaceService, ControlPlaneWorkspaceService>();
        builder.Services.AddScoped<ControlPlaneSecuritySettingsFacade>();
        builder.Services.AddScoped<IControlPlaneSettingsService, ControlPlaneSettingsService>();
        builder.Services.AddScoped<IControlPlaneMemoryService, ControlPlaneMemoryService>();
        builder.Services.AddSingleton(Mock.Of<IControlPlaneTriageService>());
        builder.Services.AddScoped<IControlPlaneIdeationService, ControlPlaneIdeationService>();

        var app = builder.Build();
        app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        app.UseControlPlaneJsonStatusCodes();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControlPlaneEndpoints();
        await app.StartAsync();

        var wrapper = new TestHost(tempRoot, app);
        return (wrapper, app);
    }

    [Fact]
    public async Task OverwatchEndpoints_EnforceAuthScopesAndMetadataDenyImmutable()
    {
        var (host, app) = await CreateWiredHostAsync();
        await using var _ = host;

        var readKey = await host.MintKeyAsync(ControlPlaneScopes.ApiRead);
        var tasksKey = await host.MintKeyAsync(ControlPlaneScopes.ApiTasks);
        var adminKey = await host.MintKeyAsync(ControlPlaneScopes.ApiAdmin);

        using var anon = host.CreateClient(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/queue")).StatusCode);

        using var readClient = host.CreateClient(readKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsync("/api/v1/queue/1/promote-urgent", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsync("/api/v1/queue/reorder", null)).StatusCode);

        using var tasksClient = host.CreateClient(tasksKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await tasksClient.PostAsync("/api/v1/queue/reorder", null)).StatusCode);

        using var adminClient = host.CreateClient(adminKey);

        // Workspace override for global-only egress/mdfetch-safety returns 404 UNKNOWN_SETTINGS_SECTION
        var wsEgress = await readClient.GetAsync("/api/v1/workspaces/1/settings/egress");
        Assert.Equal(HttpStatusCode.NotFound, wsEgress.StatusCode);
        var wsEgressBody = await wsEgress.Content.ReadAsStringAsync();
        Assert.Contains(ControlPlaneErrorCodes.UnknownSettingsSection, wsEgressBody);

        // Attempting to omit 169.254.169.254/32 fails fast with 400 METADATA_DENY_IMMUTABLE
        var badMdFetch = await adminClient.PatchAsync(
            "/api/v1/settings/mdfetch-safety",
            new StringContent("""{"blockedCidrRanges":["127.0.0.0/8"]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badMdFetch.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.MetadataDenyImmutable, await badMdFetch.Content.ReadAsStringAsync());

        // Missing workflow returns 404 WORKFLOW_NOT_FOUND
        var missingWf = await readClient.GetAsync("/api/v1/workflows/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missingWf.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.WorkflowNotFound, await missingWf.Content.ReadAsStringAsync());

        // Path traversal on logs rejected with 400 INVALID_LOG_SOURCE
        var diagMock = Mock.Get(app.Services.GetRequiredService<IOverwatchDiagnosticsService>());
        diagMock.Setup(d => d.GetLogsAsync("../secret", null, 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidLogSourceException("../secret", OverwatchConstants.AllowedLogSources));
        var badLogs = await readClient.GetAsync("/api/v1/logs?source=../secret");
        Assert.Equal(HttpStatusCode.BadRequest, badLogs.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.InvalidLogSource, await badLogs.Content.ReadAsStringAsync());

        // Missing task friction returns 404 TASK_NOT_FOUND
        diagMock.Setup(d => d.GetTaskFrictionAsync(404, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskNotFoundException(404));
        var badFriction = await readClient.GetAsync("/api/v1/tasks/404/friction");
        Assert.Equal(HttpStatusCode.NotFound, badFriction.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.TaskNotFound, await badFriction.Content.ReadAsStringAsync());

        // Blocked egress returns egressEnabled: false
        diagMock.Setup(d => d.GetBlockedEgress(null, null, 50))
            .Returns(new BlockedEgressReport(false, "Unrestricted", null, null, 50, []));
        var egressResp = await readClient.GetAsync("/api/v1/egress/blocked");
        Assert.Equal(HttpStatusCode.OK, egressResp.StatusCode);
        Assert.Contains("\"egressEnabled\":false", await egressResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OverwatchEndpoints_EnforceStandbyConflictAndStreamSse()
    {
        var (standbyHost, _) = await CreateWiredHostAsync(isStandby: true);
        await using (standbyHost)
        {
            var apiKey = await standbyHost.MintKeyAsync(ControlPlaneScopes.Api);
            using var client = standbyHost.CreateClient(apiKey);

            var r1 = await client.PostAsync("/api/v1/queue/1/promote-urgent", null);
            Assert.Equal(HttpStatusCode.Conflict, r1.StatusCode);
            Assert.Contains(ControlPlaneErrorCodes.InstanceStandby, await r1.Content.ReadAsStringAsync());

            var r2 = await client.PostAsync("/api/v1/queue/reorder", null);
            Assert.Equal(HttpStatusCode.Conflict, r2.StatusCode);

            var r3 = await client.PostAsync("/api/v1/llm/preload", new StringContent("""{"modelId":"m1"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, r3.StatusCode);

            var r4 = await client.PostAsync("/api/v1/settings/sandbox/env", new StringContent("""{"name":"FOO","value":"bar"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Conflict, r4.StatusCode);
        }

        // Active host SSE stream headers, initial keepalive, and live event frame
        var (activeHost, activeApp) = await CreateWiredHostAsync(isStandby: false);
        await using (activeHost)
        {
            var readKey = await activeHost.MintKeyAsync(ControlPlaneScopes.ApiRead);
            using var client = activeHost.CreateClient(readKey);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/events/stream?events=egress_blocked");
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-cache", resp.Headers.CacheControl?.ToString());
            Assert.True(resp.Headers.TryGetValues("X-Accel-Buffering", out var xAccel) && xAccel.Contains("no"));

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream);

            var keepaliveLine = await reader.ReadLineAsync(cts.Token);
            Assert.Equal(": keepalive", keepaliveLine);
            _ = await reader.ReadLineAsync(cts.Token); // blank separator

            var eventStream = activeApp.Services.GetRequiredService<IControlPlaneEventStreamService>();
            eventStream.Publish(new ControlPlaneEventRecord(
                ControlPlaneEventTypes.EgressBlocked,
                DateTimeOffset.UtcNow,
                1,
                2,
                null,
                "Blocked test.example"));

            var eventLine = await reader.ReadLineAsync(cts.Token);
            var dataLine = await reader.ReadLineAsync(cts.Token);
            Assert.Equal("event: egress_blocked", eventLine);
            Assert.Contains("Blocked test.example", dataLine);
        }
    }

    [Fact]
    public async Task StreamEventsCoreAsync_MultipleIdleKeepalives_DoNotThrow_AndStillStreamsSubsequentEvent()
    {
        var eventStream = new InMemoryEventStream();
        var pipe = new System.IO.Pipelines.Pipe();
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Response.Body = pipe.Writer.AsStream();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var streamTask = ControlPlaneOverwatchEndpoints.StreamEventsCoreAsync(
            httpContext,
            workspaceId: null,
            eventTypeFilter: null,
            eventStream,
            heartbeatInterval: TimeSpan.FromMilliseconds(25),
            cts.Token);

        await using var readerStream = pipe.Reader.AsStream();
        using var reader = new StreamReader(readerStream, Encoding.UTF8);

        // Initial keepalive + at least 3 consecutive idle heartbeat ticks (previously threw InvalidOperationException on tick 2).
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(": keepalive", await reader.ReadLineAsync(cts.Token));
            Assert.Equal(string.Empty, await reader.ReadLineAsync(cts.Token));
        }

        eventStream.Publish(new ControlPlaneEventRecord(
            ControlPlaneEventTypes.EgressBlocked,
            DateTimeOffset.UtcNow,
            1,
            42,
            null,
            "Recovered after idle keepalives"));

        string? line;
        while ((line = await reader.ReadLineAsync(cts.Token)) != null)
        {
            if (line == ": keepalive" || line.Length == 0)
            {
                continue;
            }

            Assert.Equal("event: egress_blocked", line);
            var dataLine = await reader.ReadLineAsync(cts.Token);
            Assert.NotNull(dataLine);
            Assert.Contains("Recovered after idle keepalives", dataLine);
            break;
        }

        await cts.CancelAsync();
        await streamTask;
    }

    [Fact]
    public async Task SseStreamWriter_WaitForNextOrKeepaliveAsync_ReusesSingleReaderChannelWaitTask_AndValidatesInterval()
    {
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Response.Body = new MemoryStream();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            SseStreamWriter.WaitForNextOrKeepaliveAsync(
                () => Task.FromResult(true),
                httpContext.Response,
                TimeSpan.Zero,
                CancellationToken.None));

        var channel = System.Threading.Channels.Channel.CreateUnbounded<string>(new System.Threading.Channels.UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        var pipe = new System.IO.Pipelines.Pipe();
        httpContext.Response.Body = pipe.Writer.AsStream();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waitTask = SseStreamWriter.WaitForNextOrKeepaliveAsync(
            () => channel.Reader.WaitToReadAsync(cts.Token).AsTask(),
            httpContext.Response,
            TimeSpan.FromMilliseconds(25),
            cts.Token);

        await using var readerStream = pipe.Reader.AsStream();
        using var reader = new StreamReader(readerStream, Encoding.UTF8);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(": keepalive", await reader.ReadLineAsync(cts.Token));
            Assert.Equal(string.Empty, await reader.ReadLineAsync(cts.Token));
        }

        channel.Writer.TryWrite("hello");
        Assert.True(await waitTask);
        Assert.Equal("hello", await channel.Reader.ReadAsync(cts.Token));
    }
}
