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
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public class ControlPlaneTriageEndpointsTests
{
    private const string FakeSecret = "sk-testsecret9876543210abcdef1234567890";

    [Fact]
    public async Task StartTriage_Returns202WithPersistedRunId_ReplaysBufferedEvents_AndPassiveDisconnectDoesNotCancelRun()
    {
        await using var host = await TriageTestHost.CreateAsync(isStandby: false);
        var workspace = new Workspace { Id = 7, Name = "alpha", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        var runGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancel = false;

        host.TriageService
            .Setup(t => t.RunTriageSessionAsync(
                It.IsAny<Workspace>(),
                It.IsAny<TriageReportRequest>(),
                It.IsAny<Action<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (Workspace ws, TriageReportRequest req, Action<int>? onCreated, CancellationToken ct) =>
            {
                var persisted = await host.TaskRepo.CreateWithBaselineAsync(
                    new ForgeTask
                    {
                        WorkspaceId = ws.Id,
                        Title = $"Triage: {req.Title}",
                        Description = req.Description,
                        BaseBranch = req.BaseBranch ?? "main",
                        Status = TaskOverallStatus.Triage,
                        HasExecutionRun = true,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    },
                    dependsOn: null,
                    createdBy: AuditActors.TriageAgent,
                    reason: "test",
                    cancellationToken: ct);

                onCreated?.Invoke(persisted.Id);

                await host.ActivityStreamer.BroadcastAsync(new AgentActivityEvent(
                    SessionId: $"triage-{persisted.Id}",
                    TaskId: persisted.Id,
                    StageId: StandardStageIds.Triage,
                    Kind: AgentActivityKind.MessageDelta,
                    Content: $"Analyzing report with key {FakeSecret}",
                    Timestamp: DateTime.UtcNow), ct);

                try
                {
                    await runGate.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    observedCancel = true;
                    throw;
                }

                return new TriageSessionResult(
                    persisted.Id,
                    Array.Empty<ForgeTask>(),
                    new HashSet<int> { 101 },
                    new HashSet<int> { 102 },
                    new HashSet<int> { 103 });
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        var startResp = await client.PostAsync(
            "/api/v1/workspaces/7/triage",
            TriageTestHost.JsonBody($$"""{"reportMarkdown":"Crash in parser {{FakeSecret}}","title":"Parser crash"}"""));

        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
        using var startJson = JsonDocument.Parse(await startResp.Content.ReadAsStringAsync());
        var runId = startJson.RootElement.GetProperty("runId").GetInt32();
        Assert.True(runId > 0);
        Assert.Equal($"/api/v1/triage/{runId}", startJson.RootElement.GetProperty("statusUrl").GetString());

        // Give activity streamer a moment to push buffered delta before late subscriber attaches.
        await Task.Delay(50);

        // Attach passive SSE observer, read buffered 'started' frame, then DISCONNECT abruptly.
        using (var observerCts = new CancellationTokenSource())
        {
            using var streamReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/triage/{runId}/stream");
            streamReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var streamResp = await client.SendAsync(streamReq, HttpCompletionOption.ResponseHeadersRead, observerCts.Token);
            Assert.Equal(HttpStatusCode.OK, streamResp.StatusCode);
            Assert.Equal("text/event-stream; charset=utf-8", streamResp.Content.Headers.ContentType?.ToString());
            Assert.Equal("no-cache", streamResp.Headers.CacheControl?.ToString());
            Assert.Equal("no", streamResp.Headers.GetValues("X-Accel-Buffering").Single());

            await using var stream = await streamResp.Content.ReadAsStreamAsync(observerCts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var firstLine = await reader.ReadLineAsync(observerCts.Token);
            Assert.Equal("event: started", firstLine);

            observerCts.Cancel();
        }

        // Wait briefly and confirm passive disconnect did NOT cancel the background run!
        await Task.Delay(100);
        Assert.False(observedCancel);
        var midStatus = await client.GetStringAsync($"/api/v1/triage/{runId}");
        using (var midDoc = JsonDocument.Parse(midStatus))
        {
            Assert.Equal("Running", midDoc.RootElement.GetProperty("status").GetString());
        }

        // Release the background run and verify late replay contains redacted delta + completed IDs.
        runGate.SetResult();
        await Task.Delay(150);

        var replay = await client.GetStringAsync($"/api/v1/triage/{runId}/stream");
        Assert.Contains("event: started", replay);
        Assert.Contains("event: completed", replay);
        Assert.Contains("101", replay);
        Assert.Contains("102", replay);
        Assert.Contains("103", replay);
        Assert.DoesNotContain(FakeSecret, replay);
    }

    [Fact]
    public async Task CancelTriage_CancelsActiveRunAndPersistsCancelledStatus()
    {
        await using var host = await TriageTestHost.CreateAsync(isStandby: false);
        var workspace = new Workspace { Id = 1, Name = "main-ws", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        var runCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int createdRunId = 0;

        host.TriageService
            .Setup(t => t.RunTriageSessionAsync(
                It.IsAny<Workspace>(),
                It.IsAny<TriageReportRequest>(),
                It.IsAny<Action<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (Workspace ws, TriageReportRequest req, Action<int>? onCreated, CancellationToken ct) =>
            {
                var task = await host.TaskRepo.CreateAsync(new ForgeTask
                {
                    WorkspaceId = ws.Id,
                    Title = $"Triage: {req.Title}",
                    Description = req.Description,
                    BaseBranch = "main",
                    Status = TaskOverallStatus.Triage,
                    HasExecutionRun = true,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                }, cancellationToken: ct);
                await host.TaskRepo.StartConversationAsync(task.Id, StandardStageIds.Triage, WorkflowStageKind.Agentic, 1, workspaceId: ws.Id, cancellationToken: ct);
                createdRunId = task.Id;
                onCreated?.Invoke(task.Id);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    runCancelled.TrySetResult();
                    throw;
                }
                throw new InvalidOperationException("Should have been cancelled.");
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        var startResp = await client.PostAsync(
            "/api/v1/workspaces/1/triage",
            TriageTestHost.JsonBody("""{"reportMarkdown":"Repro steps"}"""));
        Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);

        var cancelResp = await client.PostAsync($"/api/v1/triage/{createdRunId}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
        using var cancelDoc = JsonDocument.Parse(await cancelResp.Content.ReadAsStringAsync());
        Assert.Equal("Cancelled", cancelDoc.RootElement.GetProperty("status").GetString());

        await runCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var convs = await host.TaskRepo.GetStageConversationsWithTurnsAsync(createdRunId);
        Assert.Single(convs);
        Assert.Equal(StageExecutionStatus.Cancelled, convs[0].Status);
    }

    [Fact]
    public async Task GetTriageStatus_AndStream_FallbackToSqliteAfterRestart_AndRedactSecrets()
    {
        await using var host = await TriageTestHost.CreateAsync(isStandby: false);
        var task = await host.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = $"Triage: Crash {FakeSecret}",
            Description = "Persisted before restart",
            BaseBranch = "main",
            Status = TaskOverallStatus.Triage,
            HasExecutionRun = true,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-4)
        });
        var conv = await host.TaskRepo.StartConversationAsync(task.Id, StandardStageIds.Triage, WorkflowStageKind.Agentic, 1, workspaceId: 1);
        await host.TaskRepo.AddConversationTurnAsync(conv.Id, StageTurnRole.Assistant, content: $"Found leak {FakeSecret}");
        await host.TaskRepo.CompleteConversationAsync(conv.Id, StageExecutionStatus.Completed, summary: $"Done with {FakeSecret}");

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        var statusResp = await client.GetAsync($"/api/v1/triage/{task.Id}");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        var statusJson = await statusResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecret, statusJson);
        using var doc = JsonDocument.Parse(statusJson);
        Assert.Equal("Completed", doc.RootElement.GetProperty("status").GetString());

        var streamText = await client.GetStringAsync($"/api/v1/triage/{task.Id}/stream");
        Assert.Contains("event: started", streamText);
        Assert.Contains("event: delta", streamText);
        Assert.Contains("event: completed", streamText);
        Assert.DoesNotContain(FakeSecret, streamText);
    }

    [Fact]
    public async Task TriageEndpoints_EnforceValidation_ReadOnlyForbidden_AndStandby409()
    {
        await using var host = await TriageTestHost.CreateAsync(isStandby: false);
        var workspace = new Workspace { Id = 1, Name = "ws", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        var readKey = await host.MintKeyAsync("ro", ControlPlaneScopes.ApiRead);
        using var roClient = host.CreateAuthorizedClient(readKey);
        using var fullClient = host.CreateAuthorizedClient(host.GetDefaultKey());

        var forbiddenStart = await roClient.PostAsync("/api/v1/workspaces/1/triage", TriageTestHost.JsonBody("""{"reportMarkdown":"hi"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenStart.StatusCode);

        var forbiddenCancel = await roClient.PostAsync("/api/v1/triage/1/cancel", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCancel.StatusCode);

        var blankResp = await fullClient.PostAsync("/api/v1/workspaces/1/triage", TriageTestHost.JsonBody("""{"reportMarkdown":"   "}"""));
        Assert.Equal(HttpStatusCode.BadRequest, blankResp.StatusCode);

        var missingRun = await fullClient.GetAsync("/api/v1/triage/99999");
        Assert.Equal(HttpStatusCode.NotFound, missingRun.StatusCode);

        await using var standbyHost = await TriageTestHost.CreateAsync(isStandby: true);
        using var standbyClient = standbyHost.CreateAuthorizedClient(standbyHost.GetDefaultKey());
        var standbyStart = await standbyClient.PostAsync("/api/v1/workspaces/1/triage", TriageTestHost.JsonBody("""{"reportMarkdown":"hi"}"""));
        Assert.Equal(HttpStatusCode.Conflict, standbyStart.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.InstanceStandby, await standbyStart.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StartTriage_FailsFastWhenTriageTaskIdIsInvalid()
    {
        await using var host = await TriageTestHost.CreateAsync(isStandby: false);
        var workspace = new Workspace { Id = 1, Name = "ws", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        host.TriageService
            .Setup(t => t.RunTriageSessionAsync(
                It.IsAny<Workspace>(),
                It.IsAny<TriageReportRequest>(),
                It.IsAny<Action<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns((Workspace _, TriageReportRequest __, Action<int>? onCreated, CancellationToken ___) =>
            {
                onCreated?.Invoke(0);
                return Task.FromResult(new TriageSessionResult(
                    0,
                    Array.Empty<ForgeTask>(),
                    new HashSet<int>(),
                    new HashSet<int>(),
                    new HashSet<int>()));
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        var resp = await client.PostAsync(
            "/api/v1/workspaces/1/triage",
            TriageTestHost.JsonBody("""{"reportMarkdown":"Invalid id test"}"""));

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("invalid persisted task ID", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StreamRunAsync_MultipleIdleKeepalives_DoNotThrow_AndStillStreamsEvents()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workspaceRepo = new Mock<IWorkspaceRepository>();
        var workspace = new Workspace { Id = 1, Name = "ws", DefaultBaseBranch = "main", RepositoryPath = Path.GetTempPath() };
        workspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        var redactor = SecretRedactor.CreatePatternOnly();
        var streamer = new InMemoryAgentActivityStreamer(redactor);
        var runGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var triageMock = new Mock<ITriageService>();
        triageMock
            .Setup(t => t.RunTriageSessionAsync(
                It.IsAny<Workspace>(),
                It.IsAny<TriageReportRequest>(),
                It.IsAny<Action<int>>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (Workspace ws, TriageReportRequest req, Action<int>? onCreated, CancellationToken ct) =>
            {
                var task = await taskRepo.CreateWithBaselineAsync(
                    new ForgeTask
                    {
                        WorkspaceId = ws.Id,
                        Title = req.Title,
                        Description = req.Description,
                        BaseBranch = req.BaseBranch ?? "main",
                        Status = TaskOverallStatus.Triage,
                        HasExecutionRun = true,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    },
                    dependsOn: null,
                    createdBy: AuditActors.TriageAgent,
                    reason: "test",
                    cancellationToken: ct);
                onCreated?.Invoke(task.Id);

                await runGate.Task.WaitAsync(ct);

                await streamer.BroadcastAsync(new AgentActivityEvent(
                    SessionId: $"triage-{task.Id}",
                    TaskId: task.Id,
                    StageId: StandardStageIds.Triage,
                    Kind: AgentActivityKind.MessageDelta,
                    Content: "Triage after keepalives",
                    Timestamp: DateTime.UtcNow), ct);

                return new TriageSessionResult(task.Id, Array.Empty<ForgeTask>(), new HashSet<int>(), new HashSet<int>(), new HashSet<int>());
            });

        var services = new ServiceCollection();
        services.AddSingleton(workspaceRepo.Object);
        services.AddSingleton<ITaskRepository>(taskRepo);
        services.AddSingleton(triageMock.Object);
        await using var sp = services.BuildServiceProvider();

        using var service = new ControlPlaneTriageService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            streamer,
            redactor,
            TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlaneTriageService>.Instance)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(25)
        };

        var started = await service.StartTriageAsync(
            1,
            new ControlPlaneStartTriageRequest("Report text", "Keepalive run"),
            CancellationToken.None);

        var pipe = new System.IO.Pipelines.Pipe();
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Response.Body = pipe.Writer.AsStream();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var streamTask = service.StreamRunAsync(started.RunId, httpContext.Response, cts.Token);

        await using var readerStream = pipe.Reader.AsStream();
        using var reader = new StreamReader(readerStream, Encoding.UTF8);

        // Drain initial 'started' frame.
        var firstEvent = await reader.ReadLineAsync(cts.Token);
        Assert.Equal("event: started", firstEvent);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cts.Token))) { }

        // Verify multiple consecutive idle keepalive ticks do not throw InvalidOperationException.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(": keepalive", await reader.ReadLineAsync(cts.Token));
            Assert.Equal(string.Empty, await reader.ReadLineAsync(cts.Token));
        }

        runGate.SetResult();
        Assert.True(await streamTask);
        await pipe.Writer.CompleteAsync();

        var remaining = await reader.ReadToEndAsync(cts.Token);
        Assert.Contains("Triage after keepalives", remaining);
        Assert.Contains("event: completed", remaining);
    }

    private sealed class TriageTestHost : IAsyncDisposable
    {
        public string TempRoot { get; }
        public WebApplication Host { get; }
        public Mock<IWorkspaceRepository> WorkspaceRepo { get; } = new();
        public InMemoryTaskRepository TaskRepo { get; } = new();
        public Mock<ITriageService> TriageService { get; } = new();
        public InMemoryAgentActivityStreamer ActivityStreamer { get; }

        private TriageTestHost(string tempRoot, WebApplication host, InMemoryAgentActivityStreamer activityStreamer)
        {
            TempRoot = tempRoot;
            Host = host;
            ActivityStreamer = activityStreamer;
        }

        public static async Task<TriageTestHost> CreateAsync(bool isStandby)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-1268d-triage-{Guid.NewGuid():N}");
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

            var redactor = SecretRedactor.CreatePatternOnly();
            var streamer = new InMemoryAgentActivityStreamer(redactor);
            var ctx = new TriageTestHost(tempRoot, null!, streamer);

            builder.Services.AddNightCodeForgeWebAuth(tempRoot, isShowcaseMode: false, bootstrapLogger: null);
            builder.Services.AddSingleton<ISecretRedactor>(redactor);
            builder.Services.AddSingleton<IAgentActivityStreamer>(streamer);
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton(ownership.Object);
            builder.Services.AddSingleton(ctx.WorkspaceRepo.Object);
            builder.Services.AddSingleton<ITaskRepository>(ctx.TaskRepo);
            builder.Services.AddSingleton(ctx.TriageService.Object);
            builder.Services.AddSingleton(Mock.Of<IControlPlaneQueryService>());
            builder.Services.AddSingleton(Mock.Of<IControlPlaneMutationService>());
            builder.Services.AddSingleton(Mock.Of<NightCodeForge.Core.Interfaces.IContainerStackImageMaintenanceService>());
            builder.Services.AddSingleton<IControlPlaneTriageService, ControlPlaneTriageService>();

            var app = builder.Build();
            app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
            app.UseControlPlaneJsonStatusCodes();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControlPlaneEndpoints();
            await app.StartAsync();

            var field = typeof(TriageTestHost).GetField("<Host>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            field.SetValue(ctx, app);
            return ctx;
        }

        public HttpClient CreateAuthorizedClient(string apiKey)
        {
            var client = new HttpClient { BaseAddress = new Uri(Host.Urls.Single()) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return client;
        }

        public string GetDefaultKey() => Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

        public async Task<string> MintKeyAsync(string name, params string[] scopes)
        {
            var store = Host.Services.GetRequiredService<IApiKeyStore>();
            var res = await store.CreateUserKeyAsync(name, new ApiKeyCreateOptions
            {
                Scopes = scopes,
                ValidFor = TimeSpan.FromHours(1)
            });
            Assert.True(res.Success);
            return res.Created!.Key;
        }

        public static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync();
            await Host.DisposeAsync();
            try { Directory.Delete(TempRoot, recursive: true); } catch { /* temp cleanup */ }
        }
    }
}
