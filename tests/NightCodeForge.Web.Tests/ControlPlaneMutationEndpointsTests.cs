using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneMutationEndpointsTests : IDisposable
{
    private const string FakeSecretValue = "ghp_MUTATIONSECRETTOKENVALUE123456789";

    private readonly string _tempRoot;

    public ControlPlaneMutationEndpointsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-mut-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp folder.
            }
        }
    }

    [Fact]
    public async Task AllMutatingEndpoints_Return409InstanceStandby_WhenInStandbyMode()
    {
        await using var ctx = await CreateTestHostAsync(isStandby: true);
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        var routes = new[]
        {
            "/api/v1/workspaces/1/sync-tasks",
            "/api/v1/tasks/1/promote",
            "/api/v1/tasks/promote-batch",
            "/api/v1/tasks/1/reject",
            "/api/v1/tasks/1/cancel",
            "/api/v1/tasks/1/demote",
            "/api/v1/tasks/1/answer",
            "/api/v1/tasks/1/request-changes",
            "/api/v1/tasks/1/retry-stage",
            "/api/v1/tasks/1/restart",
            "/api/v1/tasks/1/approve",
            "/api/v1/tasks/1/hard-reset",
            "/api/v1/remediation/purge-git-locks",
            "/api/v1/remediation/recreate-container",
            "/api/v1/remediation/reset-router-affinity",
            "/api/v1/operations/pause",
            "/api/v1/operations/resume"
        };

        foreach (var route in routes)
        {
            var response = await PostJsonAsync(client, route, "{}");
            await AssertErrorEnvelopeAsync(response, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
        }
    }

    [Fact]
    public async Task MutatingEndpoints_EnforceDeclarativeRbacMatrix()
    {
        await using var ctx = await CreateTestHostAsync();
        var keyStore = ctx.Host.Services.GetRequiredService<IApiKeyStore>();

        async Task<string> MintKeyAsync(string name, params string[] scopes)
        {
            var res = await keyStore.CreateUserKeyAsync(name, new ApiKeyCreateOptions
            {
                Scopes = scopes,
                ValidFor = TimeSpan.FromHours(1)
            });
            Assert.True(res.Success);
            return res.Created!.Key;
        }

        var readKey = await MintKeyAsync("read-only", ControlPlaneScopes.ApiRead);
        var tasksKey = await MintKeyAsync("tasks-only", ControlPlaneScopes.ApiTasks);
        var adminKey = await MintKeyAsync("admin-only", ControlPlaneScopes.ApiAdmin);
        var fullKey = await MintKeyAsync("full-api", ControlPlaneScopes.Api);
        var webUiKey = await MintKeyAsync("webui-only", ControlPlaneScopes.WebUi);

        var baseUrl = ctx.Host.Urls.Single();

        // Unauthenticated -> 401
        using (var anon = new HttpClient { BaseAddress = new Uri(baseUrl) })
        {
            await AssertErrorEnvelopeAsync(await PostJsonAsync(anon, "/api/v1/tasks/1/promote", "{}"), HttpStatusCode.Unauthorized, ApiAuthErrorCodes.Unauthorized);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(anon, "/api/v1/tasks/1/approve", "{}"), HttpStatusCode.Unauthorized, ApiAuthErrorCodes.Unauthorized);
        }

        // api:read and webui -> 403 on BOTH tasks and admin endpoints
        foreach (var key in new[] { readKey, webUiKey })
        {
            using var client = CreateAuthorizedClient(baseUrl, key);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/workspaces/1/sync-tasks", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/tasks/1/promote", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/tasks/1/approve", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/tasks/1/hard-reset", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/remediation/purge-git-locks", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
        }

        // api:tasks -> ALLOWED on tasks routes, 403 on admin routes
        using (var client = CreateAuthorizedClient(baseUrl, tasksKey))
        {
            ctx.SetupSuggestedTask(10);
            var promoteResp = await PostJsonAsync(client, "/api/v1/tasks/10/promote", """{"priority":2,"mergeMode":"manual"}""");
            Assert.Equal(HttpStatusCode.OK, promoteResp.StatusCode);

            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/tasks/10/approve", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/tasks/10/hard-reset", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/remediation/purge-git-locks", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/remediation/recreate-container", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/remediation/reset-router-affinity", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/operations/pause", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/operations/resume", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);
        }

        // api:admin -> ALLOWED on admin routes, 403 on tasks-only routes
        using (var client = CreateAuthorizedClient(baseUrl, adminKey))
        {
            await AssertErrorEnvelopeAsync(await PostJsonAsync(client, "/api/v1/tasks/10/promote", "{}"), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden);

            var pauseResp = await PostJsonAsync(client, "/api/v1/operations/pause", """{"reason":"maint"}""");
            Assert.Equal(HttpStatusCode.OK, pauseResp.StatusCode);
        }

        // api (wildcard) -> ALLOWED on both tasks and admin routes
        using (var client = CreateAuthorizedClient(baseUrl, fullKey))
        {
            var resumeResp = await PostJsonAsync(client, "/api/v1/operations/resume", "{}");
            Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
        }
    }

    [Fact]
    public async Task ActorHeader_StrictAllowlist_AndAuditAttribution()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        ctx.SetupSuggestedTask(21);

        // Invalid actor -> 400 INVALID_ACTOR_HEADER
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tasks/21/promote")
        {
            Content = new StringContent("""{"priority":2,"mergeMode":"manual"}""", Encoding.UTF8, "application/json")
        })
        {
            req.Headers.Add(ControlPlaneHeaders.Actor, "spoofed:admin");
            await AssertErrorEnvelopeAsync(await client.SendAsync(req), HttpStatusCode.BadRequest, ControlPlaneErrorCodes.InvalidActorHeader);
        }

        // Omitted actor -> defaults to AuditActors.Cli
        var omittedResp = await PostJsonAsync(client, "/api/v1/tasks/21/promote", """{"priority":2,"mergeMode":"manual"}""");
        Assert.Equal(HttpStatusCode.OK, omittedResp.StatusCode);
        ctx.Orchestrator.Verify(o => o.PromoteSuggestedTaskAsync(
            21, TaskOverallStatus.Open, 2, MergeMode.ManualReviewRequired, null, null, AuditActors.Cli, It.IsAny<CancellationToken>()), Times.Once);

        // cli:agent actor -> propagated cleanly
        using (var agentReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tasks/21/retry-stage")
        {
            Content = new StringContent("""{"hint":"Rebuild with clean NuGet cache","purgeGitLocks":true,"recreateContainer":true}""", Encoding.UTF8, "application/json")
        })
        {
            agentReq.Headers.Add(ControlPlaneHeaders.Actor, ControlPlaneActorValues.CliAgent);
            var agentResp = await client.SendAsync(agentReq);
            Assert.Equal(HttpStatusCode.OK, agentResp.StatusCode);
        }

        ctx.Orchestrator.Verify(o => o.RestartCurrentStageAsync(
            21,
            It.Is<StageRestartOptions>(opt =>
                opt.ChangedBy == ControlPlaneActorValues.CliAgent &&
                opt.RecoveryHint == "Rebuild with clean NuGet cache" &&
                opt.PurgeGitLocks &&
                opt.RecreateContainer &&
                opt.ReleaseSessionAffinity),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncTasks_ReturnsStructuredReport_AndMapsValidationErrorTo422WithFile()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "Main", RepositoryPath = _tempRoot, DefaultBaseBranch = "main" });

        var createdTask = new ForgeTask { Id = 101, WorkspaceId = 1, Title = "Created", Status = TaskOverallStatus.Suggested };
        var updatedTask = new ForgeTask { Id = 102, WorkspaceId = 1, Title = "Updated", Status = TaskOverallStatus.Open };

        ctx.DiskSync.Setup(d => d.SyncWorkspaceDocsTasksAsync(It.IsAny<Workspace>(), ControlPlaneActorValues.CliUser, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TaskDiskSyncResult(
                2,
                3,
                [createdTask, updatedTask],
                new Dictionary<int, string>(),
                [new TaskMarkdownSyncItem(createdTask, "docs/tasks/created.md")],
                [new TaskMarkdownSyncItem(updatedTask, "docs/tasks/updated.md")],
                UnchangedCount: 5));

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workspaces/1/sync-tasks")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        {
            req.Headers.Add(ControlPlaneHeaders.Actor, ControlPlaneActorValues.CliUser);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("created").GetArrayLength());
            Assert.Equal(1, doc.RootElement.GetProperty("updated").GetArrayLength());
            Assert.Equal(5, doc.RootElement.GetProperty("unchangedCount").GetInt32());
            Assert.Equal("docs/tasks/created.md", doc.RootElement.GetProperty("created")[0].GetProperty("markdownPath").GetString());
        }

        // Validation error -> 422 with file & code
        ctx.DiskSync.Setup(d => d.SyncWorkspaceDocsTasksAsync(It.IsAny<Workspace>(), AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskMarkdownSyncException("Invalid frontmatter.", "docs/tasks/bad.md"));

        var errResp = await PostJsonAsync(client, "/api/v1/workspaces/1/sync-tasks", "{}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, errResp.StatusCode);
        using var errDoc = JsonDocument.Parse(await errResp.Content.ReadAsStringAsync());
        Assert.Equal(ControlPlaneErrorCodes.SyncValidationFailed, errDoc.RootElement.GetProperty("code").GetString());
        Assert.Equal("docs/tasks/bad.md", errDoc.RootElement.GetProperty("file").GetString());
    }

    [Fact]
    public async Task ApproveTask_RoutesEpic_PullRequest_AndConflict202()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        // 1. Epic -> ApproveAndCloseEpicAsync
        ctx.TaskRepo.Setup(r => r.GetByIdAsync(30, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 30, WorkspaceId = 1, Kind = TaskKind.Epic, Title = "Epic", Status = TaskOverallStatus.Ready });
        ctx.Orchestrator.Setup(o => o.ApproveAndCloseEpicAsync(30, "LGTM", AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompleteTaskResult(CompleteTaskStatus.Completed));

        var epicResp = await PostJsonAsync(client, "/api/v1/tasks/30/approve", """{"commitMessage":"LGTM"}""");
        Assert.Equal(HttpStatusCode.OK, epicResp.StatusCode);
        ctx.Orchestrator.Verify(o => o.ApproveAndCloseEpicAsync(30, "LGTM", AuditActors.Cli, It.IsAny<CancellationToken>()), Times.Once);

        // 2. ExternalPullRequest -> CreateOrSyncPullRequestAsync
        ctx.TaskRepo.Setup(r => r.GetByIdAsync(31, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 31, WorkspaceId = 1, Title = "PR Task", Status = TaskOverallStatus.Ready, MergeMode = MergeMode.ExternalPullRequest });
        ctx.PrService.Setup(p => p.CreateOrSyncPullRequestAsync(31, AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequest { Number = 77, HtmlUrl = "https://github.com/org/repo/pull/77", State = "open", Merged = false, Title = "PR Task" });

        var prResp = await PostJsonAsync(client, "/api/v1/tasks/31/approve", "{}");
        Assert.Equal(HttpStatusCode.OK, prResp.StatusCode);
        using (var doc = JsonDocument.Parse(await prResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(77, doc.RootElement.GetProperty("pullRequestNumber").GetInt32());
            Assert.Equal("PullRequestSynchronized", doc.RootElement.GetProperty("outcome").GetString());
        }

        // 3. Local merge conflict -> 202 Accepted with redacted message
        ctx.TaskRepo.Setup(r => r.GetByIdAsync(32, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 32, WorkspaceId = 1, Title = "Conflict Task", Status = TaskOverallStatus.Ready, MergeMode = MergeMode.ManualReviewRequired });
        ctx.Orchestrator.Setup(o => o.CompleteTaskAndCascadeAsync(32, "merge msg", AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CompleteTaskResult(CompleteTaskStatus.ConflictResolutionDispatched, $"Conflict while using token {FakeSecretValue}", ["src/A.cs"]));

        var conflictResp = await PostJsonAsync(client, "/api/v1/tasks/32/approve", """{"commitMessage":"merge msg"}""");
        Assert.Equal(HttpStatusCode.Accepted, conflictResp.StatusCode);
        var conflictBody = await conflictResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, conflictBody, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(conflictBody))
        {
            Assert.Equal("ConflictResolutionDispatched", doc.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("src/A.cs", doc.RootElement.GetProperty("conflictFiles")[0].GetString());
        }
    }

    [Fact]
    public async Task RemediationEndpoints_DelegateToEnvironmentRemediationService()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        ctx.Remediation.Setup(r => r.PurgeGitLocksAsync(1, 5, AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitLockPurgeResult(1, 5, ["/repo/.git/index.lock"], ["/repo"]));
        ctx.Remediation.Setup(r => r.RecreateContainerAsync(1, 5, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentInspectionSnapshot(
                SandboxScopeKind.TaskWorktree, 1, "WS", ExecutionMode.ContainerSandbox, ExecutionTier.ContainerSandbox, 5,
                SandboxSecurityTier.RestrictedReadOnly, "/ws", "ncf-5", "img", true, null, "1000:1000", false, null, "/usr/bin", []));
        ctx.Remediation.Setup(r => r.ReleaseRouterSessionAffinityAsync("task-5-implementation", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var purgeResp = await PostJsonAsync(client, "/api/v1/remediation/purge-git-locks", """{"workspaceId":1,"taskId":5}""");
        Assert.Equal(HttpStatusCode.OK, purgeResp.StatusCode);

        var recreateResp = await PostJsonAsync(client, "/api/v1/remediation/recreate-container", """{"workspaceId":1,"taskId":5,"readOnly":true}""");
        Assert.Equal(HttpStatusCode.OK, recreateResp.StatusCode);

        var affinityResp = await PostJsonAsync(client, "/api/v1/remediation/reset-router-affinity", """{"taskId":5,"stageId":"implementation"}""");
        Assert.Equal(HttpStatusCode.OK, affinityResp.StatusCode);
    }

    [Fact]
    public async Task ErrorPaths_RedactSecrets_AndDistinguishInvalidTransitionFromMergeConflict()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        // 1. sync-tasks error redacts error, file, and details fields
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "Main", RepositoryPath = _tempRoot, DefaultBaseBranch = "main" });
        ctx.DiskSync.Setup(d => d.SyncWorkspaceDocsTasksAsync(It.IsAny<Workspace>(), AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskMarkdownSyncException(
                $"Failed reading {FakeSecretValue}",
                new InvalidOperationException($"Inner secret {FakeSecretValue}"),
                $"docs/tasks/{FakeSecretValue}.md"));

        var syncErr = await PostJsonAsync(client, "/api/v1/workspaces/1/sync-tasks", "{}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, syncErr.StatusCode);
        var syncBody = await syncErr.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, syncBody, StringComparison.Ordinal);

        // 2. Approving a non-Ready task returns 409 INVALID_TRANSITION (not MERGE_CONFLICT)
        ctx.TaskRepo.Setup(r => r.GetByIdAsync(40, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 40, WorkspaceId = 1, Title = "Open Task", Status = TaskOverallStatus.Open });

        var notReadyResp = await PostJsonAsync(client, "/api/v1/tasks/40/approve", "{}");
        await AssertErrorEnvelopeAsync(notReadyResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InvalidTransition);

        // 3. Real merge conflict returns 409 MERGE_CONFLICT with redacted message
        ctx.TaskRepo.Setup(r => r.GetByIdAsync(41, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ForgeTask { Id = 41, WorkspaceId = 1, Title = "Ready Conflict", Status = TaskOverallStatus.Ready, MergeMode = MergeMode.ManualReviewRequired });
        ctx.Orchestrator.Setup(o => o.CompleteTaskAndCascadeAsync(41, It.IsAny<string>(), AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ControlPlaneMergeConflictException(41, $"Merge failed with {FakeSecretValue}"));

        var conflictResp = await PostJsonAsync(client, "/api/v1/tasks/41/approve", "{}");
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        var conflictBody = await conflictResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, conflictBody, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(conflictBody);
        Assert.Equal(ControlPlaneErrorCodes.MergeConflict, doc.RootElement.GetProperty("code").GetString());
    }

    private static HttpClient CreateAuthorizedClient(string baseUrl, string apiKey)
    {
        var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient client, string path, string json) =>
        client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task AssertErrorEnvelopeAsync(HttpResponseMessage response, HttpStatusCode expectedStatus, string expectedCode)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(expectedCode, doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    private async Task<TestHostContext> CreateTestHostAsync(bool isStandby = false)
    {
        var wsRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new Mock<ITaskRepository>();
        var diskSync = new Mock<ITaskDiskSyncCoordinator>();
        var orchestrator = new Mock<ITaskOrchestrator>();
        var prService = new Mock<ITaskPullRequestService>();
        var remediation = new Mock<IEnvironmentRemediationService>();
        var opsControl = new Mock<IOperationsControlService>();
        opsControl.Setup(o => o.PauseOperationsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        opsControl.Setup(o => o.ResumeOperationsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var pipelineProvider = new Mock<IWorkflowPipelineProvider>();
        var ownershipStore = new Mock<IInstanceOwnershipStore>();
        ownershipStore.Setup(o => o.IsStandby).Returns(isStandby);
        ownershipStore.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
        });

        var redactor = SecretRedactor.CreatePatternOnly();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _tempRoot,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        builder.Services.Configure<SecurityOptions>(opts => opts.AirGappedMode = false);
        builder.Services.AddNightCodeForgeWebAuth(_tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        builder.Services.AddSingleton<ISecretRedactor>(redactor);
        builder.Services.AddSingleton<IInstanceOwnershipStore>(ownershipStore.Object);
        builder.Services.AddSingleton<IWorkspaceRepository>(wsRepo.Object);
        builder.Services.AddSingleton<ITaskRepository>(taskRepo.Object);
        builder.Services.AddSingleton<ITaskDiskSyncCoordinator>(diskSync.Object);
        builder.Services.AddSingleton<ITaskOrchestrator>(orchestrator.Object);
        builder.Services.AddSingleton<ITaskPullRequestService>(prService.Object);
        builder.Services.AddSingleton<IEnvironmentRemediationService>(remediation.Object);
        builder.Services.AddSingleton<IOperationsControlService>(opsControl.Object);
        builder.Services.AddSingleton<IWorkflowPipelineProvider>(pipelineProvider.Object);
        builder.Services.AddSingleton<IControlPlaneQueryService>(Mock.Of<IControlPlaneQueryService>());
        builder.Services.AddScoped<IControlPlaneMutationService, ControlPlaneMutationService>();
        builder.Services.AddSingleton(Mock.Of<NightCodeForge.Core.Interfaces.IContainerStackImageMaintenanceService>());

        var app = builder.Build();
        app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        app.UseControlPlaneJsonStatusCodes();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControlPlaneEndpoints();
        await app.StartAsync();

        return new TestHostContext(app, wsRepo, taskRepo, diskSync, orchestrator, prService, remediation);
    }

    private sealed class TestHostContext : IAsyncDisposable
    {
        public WebApplication Host { get; }
        public Mock<IWorkspaceRepository> WorkspaceRepo { get; }
        public Mock<ITaskRepository> TaskRepo { get; }
        public Mock<ITaskDiskSyncCoordinator> DiskSync { get; }
        public Mock<ITaskOrchestrator> Orchestrator { get; }
        public Mock<ITaskPullRequestService> PrService { get; }
        public Mock<IEnvironmentRemediationService> Remediation { get; }

        public TestHostContext(
            WebApplication host,
            Mock<IWorkspaceRepository> workspaceRepo,
            Mock<ITaskRepository> taskRepo,
            Mock<ITaskDiskSyncCoordinator> diskSync,
            Mock<ITaskOrchestrator> orchestrator,
            Mock<ITaskPullRequestService> prService,
            Mock<IEnvironmentRemediationService> remediation)
        {
            Host = host;
            WorkspaceRepo = workspaceRepo;
            TaskRepo = taskRepo;
            DiskSync = diskSync;
            Orchestrator = orchestrator;
            PrService = prService;
            Remediation = remediation;
        }

        public void SetupSuggestedTask(int taskId)
        {
            TaskRepo.Setup(r => r.GetByIdAsync(taskId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ForgeTask
                {
                    Id = taskId,
                    WorkspaceId = 1,
                    Title = $"Task {taskId}",
                    Status = TaskOverallStatus.Suggested,
                    Priority = TaskPriority.Normal,
                    MergeMode = MergeMode.ManualReviewRequired
                });
        }

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync();
            await Host.DisposeAsync();
        }
    }

    [Fact]
    public async Task DemoteTask_Returns200_ForwardsActorAndConfirmDiscardWork()
    {
        await using var ctx = await CreateTestHostAsync();
        var keyStore = ctx.Host.Services.GetRequiredService<IApiKeyStore>();
        var res = await keyStore.CreateUserKeyAsync("tasks-key", new ApiKeyCreateOptions
        {
            Scopes = [ControlPlaneScopes.ApiTasks],
            ValidFor = TimeSpan.FromHours(1)
        });
        Assert.True(res.Success);
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), res.Created!.Key);
        client.DefaultRequestHeaders.Add(ControlPlaneHeaders.Actor, ControlPlaneActorValues.CliAgent);

        ctx.Orchestrator
            .Setup(o => o.ReturnToSuggestedAsync(12, "Rework spec", true, ControlPlaneActorValues.CliAgent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReturnToSuggestedResult(12, TaskOverallStatus.Suggested, true, true, 88, 2, [15, 16]));

        var response = await PostJsonAsync(client, "/api/v1/tasks/12/demote", """{"reason":"Rework spec","confirmDiscardWork":true}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(12, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("Suggested", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("hadExecutionRun").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("discardedWork").GetBoolean());
        Assert.Equal(88, doc.RootElement.GetProperty("clearedPullRequestNumber").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("skippedQuestionCount").GetInt32());
        Assert.Equal([15, 16], doc.RootElement.GetProperty("dependentTaskIds").EnumerateArray().Select(e => e.GetInt32()).ToArray());
    }

    [Fact]
    public async Task DemoteTask_Returns403_ForReadOnlyScope()
    {
        await using var ctx = await CreateTestHostAsync();
        var keyStore = ctx.Host.Services.GetRequiredService<IApiKeyStore>();
        var res = await keyStore.CreateUserKeyAsync("read-key", new ApiKeyCreateOptions
        {
            Scopes = [ControlPlaneScopes.ApiRead],
            ValidFor = TimeSpan.FromHours(1)
        });
        Assert.True(res.Success);
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), res.Created!.Key);

        var response = await PostJsonAsync(client, "/api/v1/tasks/12/demote", "{}");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DemoteTask_Returns409ConfirmationRequired_WithDetailsAndRedaction()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        ctx.Orchestrator
            .Setup(o => o.ReturnToSuggestedAsync(12, null, false, AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ReturnToSuggestedConfirmationRequiredException(
                12,
                hasExecutionRun: true,
                hasOpenPullRequest: true,
                dependentTaskIds: [21, 22],
                message: $"Needs confirm; leaked={FakeSecretValue}"));

        var response = await PostJsonAsync(client, "/api/v1/tasks/12/demote", "{}");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, body, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        Assert.Equal(ControlPlaneErrorCodes.ConfirmationRequired, doc.RootElement.GetProperty("code").GetString());
        Assert.True(doc.RootElement.GetProperty("hasExecutionRun").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("hasOpenPullRequest").GetBoolean());
        Assert.Equal([21, 22], doc.RootElement.GetProperty("dependentTaskIds").EnumerateArray().Select(e => e.GetInt32()).ToArray());
    }

    [Fact]
    public async Task DemoteTask_Returns404And409_ForMissingAndForbiddenTasks()
    {
        await using var ctx = await CreateTestHostAsync();
        var key = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host.Urls.Single(), key);

        ctx.Orchestrator
            .Setup(o => o.ReturnToSuggestedAsync(404, null, false, AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskNotFoundException(404));
        var missingResp = await PostJsonAsync(client, "/api/v1/tasks/404/demote", "{}");
        await AssertErrorEnvelopeAsync(missingResp, HttpStatusCode.NotFound, ControlPlaneErrorCodes.TaskNotFound);

        ctx.Orchestrator
            .Setup(o => o.ReturnToSuggestedAsync(409, null, false, AuditActors.Cli, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCannotBeModifiedException(409, "already closed"));
        var forbiddenResp = await PostJsonAsync(client, "/api/v1/tasks/409/demote", "{}");
        await AssertErrorEnvelopeAsync(forbiddenResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InvalidTransition);
    }
}
