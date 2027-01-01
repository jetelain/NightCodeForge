using System.Net;
using System.Net.Http.Headers;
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

public sealed class ControlPlaneEndpointsTests : IDisposable
{
    private const string FakeSecretValue = "ghp_ABCDEF1234567890SECRETTOKENVALUE99";
    private const string FakeOpenAiKey = "sk-proj-99999988887777666655554444";

    private readonly string _tempRoot;

    public ControlPlaneEndpointsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-web-test-{Guid.NewGuid():N}");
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
    public async Task ControlPlane_FullAuthMatrix_AndCookieRejection()
    {
        await using var ctx = await CreateTestHostAsync();
        var keyStore = ctx.Host.Services.GetRequiredService<IApiKeyStore>();
        var defaultKey = keyStore.GetDefaultKey();

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(ctx.Host.Urls.Single()) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 Chrome/130.0.0.0 Safari/537.36");

        // 1. Missing credentials -> 401 JSON + WWW-Authenticate: Bearer
        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/status"),
            HttpStatusCode.Unauthorized,
            ApiAuthErrorCodes.Unauthorized,
            expectBearerChallenge: true);

        // 2. Invalid Bearer -> 401 JSON
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-real-key");
            await AssertErrorEnvelopeAsync(await client.SendAsync(req), HttpStatusCode.Unauthorized, ApiAuthErrorCodes.Unauthorized, true);
        }

        // 3. Expired key -> 401 JSON
        var expiredCreated = await keyStore.CreateUserKeyAsync("expired-read", new ApiKeyCreateOptions
        {
            Scopes = [ControlPlaneScopes.ApiRead],
            ValidFor = TimeSpan.FromMilliseconds(1)
        });
        Assert.True(expiredCreated.Success);
        await Task.Delay(50);
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", expiredCreated.Created!.Key);
            await AssertErrorEnvelopeAsync(await client.SendAsync(req), HttpStatusCode.Unauthorized, ApiAuthErrorCodes.Unauthorized, true);
        }

        // 4. Duplicate Authorization header -> 401 JSON
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
        {
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {defaultKey}");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {defaultKey}");
            await AssertErrorEnvelopeAsync(await client.SendAsync(req), HttpStatusCode.Unauthorized, ApiAuthErrorCodes.Unauthorized, true);
        }

        // 5. Duplicate X-Api-Key header -> 401 JSON
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
        {
            req.Headers.TryAddWithoutValidation("X-Api-Key", defaultKey);
            req.Headers.TryAddWithoutValidation("X-Api-Key", defaultKey);
            await AssertErrorEnvelopeAsync(await client.SendAsync(req), HttpStatusCode.Unauthorized, ApiAuthErrorCodes.Unauthorized, true);
        }

        // 6. Valid keys lacking api or api:read -> 403 FORBIDDEN JSON
        foreach (var wrongScope in new[] { ApiKeyScopes.WebUi, "handoff", ControlPlaneScopes.ApiTasks, ControlPlaneScopes.ApiAdmin })
        {
            var created = await keyStore.CreateUserKeyAsync($"cp-wrong-{wrongScope.Replace(':', '-')}", new ApiKeyCreateOptions
            {
                Scopes = [wrongScope],
                ValidFor = TimeSpan.FromHours(1)
            });
            Assert.True(created.Success);

            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Created!.Key);
            await AssertErrorEnvelopeAsync(await client.SendAsync(req), HttpStatusCode.Forbidden, ApiAuthErrorCodes.Forbidden, false);
        }

        // 7. Browser webui session cookie WITHOUT API key -> 401 JSON
        var otpStore = ctx.Host.Services.GetRequiredService<IOneTimePasswordStore>();
        var issuedOtp = otpStore.Issue(new OneTimePasswordIssueOptions
        {
            Scopes = [ApiKeyScopes.WebUi],
            OtpValidFor = TimeSpan.FromMinutes(5),
            KeyValidFor = TimeSpan.FromHours(1),
            KeyNamePrefix = "test-ui",
            OtpConstraints = new ApiKeyConstraints(AllowedNetworks: ApiKeyNetworkType.Local),
            BindKeyToRedeemContext = OneTimePasswordKeyBinding.All
        });
        Assert.True(issuedOtp.Success);
        var exchangeResp = await client.GetAsync($"{AuthEndpoints.OtpExchangePath}?otp={Uri.EscapeDataString(issuedOtp.Issued!.Token)}&returnUrl=/");
        Assert.Equal(HttpStatusCode.Redirect, exchangeResp.StatusCode);

        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/status"),
            HttpStatusCode.Unauthorized,
            ApiAuthErrorCodes.Unauthorized,
            expectBearerChallenge: true);

        // 8. Least-privilege api:read key -> 200 OK
        var readCreated = await keyStore.CreateUserKeyAsync("cp-read-only", new ApiKeyCreateOptions
        {
            Scopes = [ControlPlaneScopes.ApiRead],
            ValidFor = TimeSpan.FromHours(1)
        });
        Assert.True(readCreated.Success);
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readCreated.Created!.Key);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(req)).StatusCode);
        }

        // 9. Default api key -> 200 OK
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/status"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", defaultKey);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(req)).StatusCode);
        }
    }

    [Fact]
    public async Task ControlPlane_DevelopmentEnv_ReturnsJsonFor404_405_And500_AndNoRawSqlEndpoints()
    {
        await using var ctx = await CreateTestHostAsync(environmentName: Environments.Development);
        var defaultKey = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host, defaultKey);

        // Unmatched route under /api/v1 -> 404 JSON
        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/does-not-exist"),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.NotFound,
            false);

        // Wrong HTTP method -> 405 JSON
        await AssertErrorEnvelopeAsync(
            await client.PostAsync("/api/v1/status", content: null),
            HttpStatusCode.MethodNotAllowed,
            ControlPlaneErrorCodes.MethodNotAllowed,
            false);

        // Unhandled exception in Development -> 500 JSON (never HTML developer exception page!)
        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/test-boom"),
            HttpStatusCode.InternalServerError,
            ApiAuthErrorCodes.InternalError,
            false);

        // Zero raw SQL endpoints exposed
        foreach (var rawSqlPath in new[] { "/api/v1/query", "/api/v1/sql", "/api/v1/database", "/api/v1/query_database" })
        {
            await AssertErrorEnvelopeAsync(
                await client.GetAsync(rawSqlPath),
                HttpStatusCode.NotFound,
                ControlPlaneErrorCodes.NotFound,
                false);
        }
    }

    [Fact]
    public async Task ControlPlane_StandbyMode_AllNineReadOnlyEndpointsWork_WithWave5AndRedaction()
    {
        await using var ctx = await CreateTestHostAsync(isStandby: true, operationsPaused: true, airGapped: true);
        var seed = await SeedSampleDataAsync(ctx);

        var defaultKey = ctx.Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
        using var client = CreateAuthorizedClient(ctx.Host, defaultKey);

        // 1. GET /api/v1/status
        var statusResp = await client.GetAsync("/api/v1/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        using (var doc = JsonDocument.Parse(await statusResp.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("Standby", root.GetProperty("ownershipState").GetString());
            Assert.True(root.GetProperty("operationsPaused").GetBoolean());
            Assert.True(root.GetProperty("airGappedMode").GetBoolean());
            Assert.Equal(1, root.GetProperty("internalCounts").GetProperty("Draft").GetInt32());
            Assert.Equal(1, root.GetProperty("internalCounts").GetProperty("Triage").GetInt32());
            Assert.False(root.GetProperty("statusCounts").TryGetProperty("Draft", out _));
            Assert.False(root.GetProperty("statusCounts").TryGetProperty("Triage", out _));
            Assert.True(root.GetProperty("inFlightCount").GetInt32() >= 1);
            Assert.Equal(1, root.GetProperty("waitingForHumanCount").GetInt32());
        }

        // 2. GET /api/v1/workspaces
        var wsListResp = await client.GetAsync("/api/v1/workspaces");
        Assert.Equal(HttpStatusCode.OK, wsListResp.StatusCode);
        using (var doc = JsonDocument.Parse(await wsListResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("workspaces").GetArrayLength());
        }

        // 3. GET /api/v1/workspaces/{id} & 404
        var wsDetailResp = await client.GetAsync($"/api/v1/workspaces/{seed.WorkspaceId}");
        Assert.Equal(HttpStatusCode.OK, wsDetailResp.StatusCode);
        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/workspaces/9999"),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.WorkspaceNotFound,
            false);

        // 4. GET /api/v1/tasks (repeatable + comma-separated status, kind filter, invalid -> 400)
        var tasksResp = await client.GetAsync($"/api/v1/tasks?workspaceId={seed.WorkspaceId}&status=Open,Failed&status=Reviewed&limit=20");
        Assert.Equal(HttpStatusCode.OK, tasksResp.StatusCode);
        using (var doc = JsonDocument.Parse(await tasksResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("tasks").GetArrayLength() >= 2);
        }

        var epicsResp = await client.GetAsync("/api/v1/tasks?kind=Epic");
        Assert.Equal(HttpStatusCode.OK, epicsResp.StatusCode);
        using (var doc = JsonDocument.Parse(await epicsResp.Content.ReadAsStringAsync()))
        {
            var tasks = doc.RootElement.GetProperty("tasks");
            Assert.Equal(1, tasks.GetArrayLength());
            Assert.Equal(seed.EpicId, tasks[0].GetProperty("id").GetInt32());
            Assert.Equal("Epic", tasks[0].GetProperty("kind").GetString());
        }

        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/tasks?status=Bogus"),
            HttpStatusCode.BadRequest,
            ControlPlaneErrorCodes.BadRequest,
            false);

        // 5. GET /api/v1/tasks/{id} (Epic + child task + unrounded metrics + failure reasons + redacted errors)
        var epicDetailResp = await client.GetAsync($"/api/v1/tasks/{seed.EpicId}");
        Assert.Equal(HttpStatusCode.OK, epicDetailResp.StatusCode);
        using (var doc = JsonDocument.Parse(await epicDetailResp.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("Epic", root.GetProperty("kind").GetString());
            Assert.Equal(1, root.GetProperty("childTaskIds").GetArrayLength());
            Assert.Equal(seed.ChildTaskId, root.GetProperty("childTaskIds")[0].GetInt32());
            Assert.Equal(1, root.GetProperty("blockingChildCount").GetInt32());
        }

        var taskDetailBody = await (await client.GetAsync($"/api/v1/tasks/{seed.ChildTaskId}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, taskDetailBody);
        Assert.DoesNotContain(FakeOpenAiKey, taskDetailBody);
        using (var doc = JsonDocument.Parse(taskDetailBody))
        {
            var root = doc.RootElement;
            Assert.Equal("Task", root.GetProperty("kind").GetString());
            Assert.Equal(seed.EpicId, root.GetProperty("parentTaskId").GetInt32());
            Assert.Equal("standard-3-agent", root.GetProperty("workflowCode").GetString());
            var cov = root.GetProperty("qualityGateMetrics").GetProperty("coverage");
            Assert.Equal(0.7512345, cov.GetProperty("baselineLineRate").GetDouble());
            Assert.Equal(0.7898765, cov.GetProperty("currentLineRate").GetDouble());
            var reasons = root.GetProperty("qualityGateMetrics").GetProperty("failureReasons");
            Assert.Equal("coverage dropped", reasons.GetProperty("coverage").GetString());
            Assert.Equal("ratchet tripped", reasons.GetProperty("ratchet").GetString());
            Assert.Single(root.GetProperty("stageExecutions").EnumerateArray());
            Assert.Single(root.GetProperty("questions").EnumerateArray());
        }

        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/tasks/99999"),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.TaskNotFound,
            false);

        // 6. GET /api/v1/tasks/{id}/logs (default includeStageOutput=false; explicit true includes stage outputs; redacted)
        var logsDefaultBody = await (await client.GetAsync($"/api/v1/tasks/{seed.ChildTaskId}/logs?tail=10")).Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(logsDefaultBody))
        {
            Assert.True(doc.RootElement.GetProperty("logs").GetArrayLength() >= 1);
            Assert.Equal(0, doc.RootElement.GetProperty("stageOutputs").GetArrayLength());
        }

        var logsBody = await (await client.GetAsync($"/api/v1/tasks/{seed.ChildTaskId}/logs?includeStageOutput=true&tail=10")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, logsBody);
        Assert.DoesNotContain(FakeOpenAiKey, logsBody);
        Assert.Contains("[REDACTED]", logsBody);
        using (var doc = JsonDocument.Parse(logsBody))
        {
            Assert.True(doc.RootElement.GetProperty("logs").GetArrayLength() >= 1);
            Assert.True(doc.RootElement.GetProperty("stageOutputs").GetArrayLength() >= 1);
        }

        // 7. GET /api/v1/tasks/{id}/diff (redacted pipeline snapshot + strict 409 DIFF_UNAVAILABLE with redacted error message)
        var diffBody = await (await client.GetAsync($"/api/v1/tasks/{seed.ChildTaskId}/diff")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, diffBody);
        Assert.Contains("[REDACTED]", diffBody);

        ctx.GitMock.Setup(g => g.GenerateLiveDiffAsync(It.IsAny<Workspace>(), seed.FailingDiffTaskId, "main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"fatal: bad revision with {FakeSecretValue} and {FakeOpenAiKey}"));
        var diffErrorResp = await client.GetAsync($"/api/v1/tasks/{seed.FailingDiffTaskId}/diff");
        Assert.Equal(HttpStatusCode.Conflict, diffErrorResp.StatusCode);
        Assert.Equal("application/json", diffErrorResp.Content.Headers.ContentType?.MediaType);
        var diffErrorBody = await diffErrorResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, diffErrorBody);
        Assert.DoesNotContain(FakeOpenAiKey, diffErrorBody);
        Assert.Contains("[REDACTED]", diffErrorBody);
        using (var doc = JsonDocument.Parse(diffErrorBody))
        {
            Assert.Equal(ControlPlaneErrorCodes.DiffUnavailable, doc.RootElement.GetProperty("code").GetString());
        }

        // 8. GET /api/v1/tasks/{id}/conversations (StageRun ONLY, redacted)
        var convBody = await (await client.GetAsync($"/api/v1/tasks/{seed.ChildTaskId}/conversations")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, convBody);
        Assert.DoesNotContain("IDEATION_ONLY_TEXT", convBody);
        Assert.Contains("[REDACTED]", convBody);
        using (var doc = JsonDocument.Parse(convBody))
        {
            var convs = doc.RootElement.GetProperty("conversations");
            Assert.Equal(1, convs.GetArrayLength());
            Assert.Equal("implement", convs[0].GetProperty("stageId").GetString());
        }

        // 9. GET /api/v1/diagnostics/doctor (all 3 scopes + redaction)
        var sysDoctorBody = await (await client.GetAsync("/api/v1/diagnostics/doctor")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecretValue, sysDoctorBody);
        using (var doc = JsonDocument.Parse(sysDoctorBody))
        {
            Assert.Equal("SystemNightwatch", doc.RootElement.GetProperty("scopeKind").GetString());
            Assert.True(doc.RootElement.GetProperty("isHealthy").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(await (await client.GetAsync($"/api/v1/diagnostics/doctor?workspaceId={seed.WorkspaceId}")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("WorkspaceClone", doc.RootElement.GetProperty("scopeKind").GetString());
            Assert.True(doc.RootElement.GetProperty("isHealthy").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(await (await client.GetAsync($"/api/v1/diagnostics/doctor?taskId={seed.ChildTaskId}")).Content.ReadAsStringAsync()))
        {
            Assert.Equal("TaskWorktree", doc.RootElement.GetProperty("scopeKind").GetString());
            Assert.Equal(seed.WorkspaceId, doc.RootElement.GetProperty("workspaceId").GetInt32());
            Assert.True(doc.RootElement.GetProperty("isHealthy").GetBoolean());
        }

        await AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/diagnostics/doctor?workspaceId=99999"),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.WorkspaceNotFound,
            false);

        await AssertErrorEnvelopeAsync(
            await client.GetAsync($"/api/v1/diagnostics/doctor?workspaceId=99999&taskId={seed.ChildTaskId}"),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.WorkspaceNotFound,
            false);

        var otherWs = await ctx.WorkspaceRepo.CreateAsync(new Workspace
        {
            Name = "OtherRepo",
            RepositoryPath = "/repos/other",
            DefaultBaseBranch = "main"
        });
        await AssertErrorEnvelopeAsync(
            await client.GetAsync($"/api/v1/diagnostics/doctor?workspaceId={otherWs.Id}&taskId={seed.ChildTaskId}"),
            HttpStatusCode.BadRequest,
            ControlPlaneErrorCodes.BadRequest,
            false);
    }

    private sealed record SeededIds(int WorkspaceId, int EpicId, int ChildTaskId, int FailingDiffTaskId);

    private static async Task<SeededIds> SeedSampleDataAsync(TestHostContext ctx)
    {
        var ws = await ctx.WorkspaceRepo.CreateAsync(new Workspace
        {
            Name = "DemoRepo",
            RepositoryPath = "/repos/demo",
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.ContainerSandbox
        });

        var workflow = new WorkflowDefinition { Id = 1, Code = "standard-3-agent", Name = "Standard" };

        var epic = await ctx.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Wave 6 Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            CurrentStageId = "plan"
        });

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.CoverageBaselineLineRate, 0.7512345);
        bag.Set(PipelineDataBagKeys.CoverageCurrentLineRate, 0.7898765);
        bag.Set(PipelineDataBagKeys.CoverageFailureReason, "coverage dropped");
        bag.Set(PipelineDataBagKeys.RatchetFailureReason, "ratchet tripped");
        bag.Set(PipelineDataBagKeys.StageCommand("build"), "dotnet build");
        bag.Set(PipelineDataBagKeys.StageOutput("build"), $"Build log with {FakeSecretValue}");
        bag.Set(PipelineDataBagKeys.CompilerErrors, new List<string> { $"error CS0001 with {FakeOpenAiKey}" });
        bag.Set(PipelineDataBagKeys.ReviewFiles, new List<FileDiffSummary>
        {
            new("Program.cs", FileChangeType.Modified, 2, 1, "var a = 1;", $"var token = \"{FakeSecretValue}\";")
        });

        var child = await ctx.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Implement API",
            Kind = TaskKind.Task,
            ParentTaskId = epic.Id,
            WorkflowId = workflow.Id,
            Workflow = workflow,
            Status = TaskOverallStatus.Open,
            HasExecutionRun = true,
            IsWaitingForHuman = true,
            CurrentStageId = "implement",
            PipelineDataJson = bag.ToJson()
        });

        await ctx.TaskRepo.AddExecutionRecordAsync(new StageExecutionRecord
        {
            TaskId = child.Id,
            StageId = "implement",
            StageKind = "Agentic",
            HarnessId = "crucible",
            ModelName = "test-model",
            Status = StageExecutionStatus.Completed,
            DurationMs = 1234,
            PromptTokens = 100,
            CompletionTokens = 50,
            TotalTokens = 150
        });

        await ctx.TaskRepo.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = child.Id,
            StageId = "implement",
            Level = LogLevel.Error,
            Source = "Runner",
            Message = $"Failed with token {FakeSecretValue} and key {FakeOpenAiKey}"
        });

        var question = new Question
        {
            TaskId = child.Id,
            StageId = "implement",
            Prompt = "Clarify auth scope?",
            OptionsJson = "[\"api:read\",\"api\"]",
            Status = QuestionStatus.Pending
        };
        ((InMemoryTaskRepository)ctx.TaskRepo).AddQuestion(question);
        child.Questions.Add(question);

        var stageConv = await ctx.TaskRepo.StartConversationAsync(
            child.Id, "implement", WorkflowStageKind.Agentic, 1,
            modelName: "test-model", conversationType: ConversationType.StageRun);
        await ctx.TaskRepo.AddConversationTurnAsync(
            stageConv.Id, StageTurnRole.Tool,
            content: $"Calling tool with {FakeSecretValue}",
            toolName: "bash",
            toolArguments: $"{{\"token\":\"{FakeSecretValue}\"}}",
            toolResult: $"{{\"output\":\"{FakeOpenAiKey}\"}}");

        var ideationConv = await ctx.TaskRepo.StartConversationAsync(
            child.Id, "ideation", WorkflowStageKind.Agentic, 1,
            conversationType: ConversationType.Ideation);
        await ctx.TaskRepo.AddConversationTurnAsync(ideationConv.Id, StageTurnRole.User, "IDEATION_ONLY_TEXT");

        // Internal rows excluded from backlog statusCounts
        await ctx.TaskRepo.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Title = "Draft item", Status = TaskOverallStatus.Draft });
        await ctx.TaskRepo.CreateAsync(new ForgeTask { WorkspaceId = ws.Id, Title = "Triage item", Status = TaskOverallStatus.Triage });

        var failingDiffTask = await ctx.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Broken diff task",
            Status = TaskOverallStatus.Failed,
            CurrentStageId = "verify",
            BaseBranch = "main"
        });

        return new SeededIds(ws.Id, epic.Id, child.Id, failingDiffTask.Id);
    }

    private sealed record TestHostContext(
        WebApplication Host,
        InMemoryWorkspaceRepository WorkspaceRepo,
        InMemoryTaskRepository TaskRepo,
        Mock<IGitWorkspaceManager> GitMock) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync();
            await Host.DisposeAsync();
        }
    }

    private async Task<TestHostContext> CreateTestHostAsync(
        string? environmentName = null,
        bool isStandby = false,
        bool operationsPaused = false,
        bool airGapped = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _tempRoot,
            EnvironmentName = environmentName ?? Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var wsRepo = new InMemoryWorkspaceRepository();
        var taskRepo = new InMemoryTaskRepository();
        var gitMock = new Mock<IGitWorkspaceManager>();
        var doctorMock = new Mock<IEnvironmentDiagnosticShellService>();
        doctorMock.Setup(d => d.RunEnvironmentDoctorAsync(It.IsAny<EnvironmentDiagnosticTarget>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new EnvironmentDoctorCheckItem("Git", "version", DoctorCheckStatus.Passed, "ok", $"diag {FakeSecretValue}")
            ]);

        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
        });
        ownershipMock.Setup(o => o.IsStandby).Returns(isStandby);

        var opsMock = new Mock<IOperationsControlService>();
        opsMock.Setup(o => o.IsPaused).Returns(operationsPaused);

        var apiSecretStoreMock = new Mock<IApiKeySecretStore>();
        apiSecretStoreMock.Setup(s => s.GetKnownActiveSecrets()).Returns([FakeOpenAiKey]);
        var ghTokenStoreMock = new Mock<IGitHubTokenStore>();
        ghTokenStoreMock.Setup(s => s.GetKnownActiveSecrets()).Returns([FakeSecretValue]);
        var sandboxSecretStoreMock = new Mock<ISandboxSecretStore>();
        sandboxSecretStoreMock.Setup(s => s.GetKnownActiveSecrets()).Returns(Array.Empty<string>());
        var redactor = new SecretRedactor(apiSecretStoreMock.Object, ghTokenStoreMock.Object, sandboxSecretStoreMock.Object);

        builder.Services.Configure<SecurityOptions>(opts => opts.AirGappedMode = airGapped);
        builder.Services.AddNightCodeForgeWebAuth(_tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        builder.Services.AddSingleton<IWorkspaceRepository>(wsRepo);
        builder.Services.AddSingleton<ITaskRepository>(taskRepo);
        builder.Services.AddSingleton<IGitWorkspaceManager>(gitMock.Object);
        builder.Services.AddSingleton<ITaskDiffReader>(sp => new TaskDiffReader(
            sp.GetRequiredService<ITaskRepository>(),
            sp.GetRequiredService<IWorkspaceRepository>(),
            sp.GetRequiredService<IGitWorkspaceManager>(),
            NullLogger<TaskDiffReader>.Instance));
        builder.Services.AddSingleton<IEnvironmentDiagnosticShellService>(doctorMock.Object);
        builder.Services.AddSingleton<IInstanceOwnershipStore>(ownershipMock.Object);
        builder.Services.AddSingleton<IOperationsControlService>(opsMock.Object);
        builder.Services.AddSingleton<ISecretRedactor>(redactor);
        builder.Services.AddSingleton<IControlPlaneQueueProbe>(UnavailableControlPlaneQueueProbe.Instance);
        builder.Services.AddScoped<IControlPlaneQueryService, ControlPlaneQueryService>();
        builder.Services.AddSingleton<IControlPlaneMutationService>(Mock.Of<IControlPlaneMutationService>());
        builder.Services.AddSingleton<IContainerStackImageMaintenanceService>(Mock.Of<IContainerStackImageMaintenanceService>());

        var app = builder.Build();
        app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
        }
        else
        {
            app.UseWhen(
                static context => ApiAuthorizationMiddlewareResultHandler.IsApiRequest(context.Request.Path),
                static apiApp => apiApp.UseExceptionHandler("/Error", createScopeForErrors: true));
        }

        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.Use(static async (context, next) =>
        {
            if (ApiAuthorizationMiddlewareResultHandler.IsApiRequest(context.Request.Path))
            {
                var statusCodePagesFeature = context.Features.Get<IStatusCodePagesFeature>();
                if (statusCodePagesFeature is not null)
                {
                    statusCodePagesFeature.Enabled = false;
                }
            }

            await next(context);
        });
        app.UseControlPlaneJsonStatusCodes();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapLocalApiOtpExchange(AuthEndpoints.OtpExchangePath, options =>
        {
            options.FailureRedirectPath = $"{AuthEndpoints.LoginPagePath}?error={AuthEndpoints.ErrorInvalidOtp}";
        });
        var group = app.MapControlPlaneEndpoints();
        group.MapGet("/test-boom", (Func<IResult>)(() => throw new InvalidOperationException("Boom secret error")));

        await app.StartAsync();
        return new TestHostContext(app, wsRepo, taskRepo, gitMock);
    }

    private static HttpClient CreateAuthorizedClient(WebApplication host, string apiKey)
    {
        var client = new HttpClient { BaseAddress = new Uri(host.Urls.Single()) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static async Task AssertErrorEnvelopeAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string expectedCode,
        bool expectBearerChallenge)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        if (expectBearerChallenge)
        {
            Assert.Contains("Bearer", response.Headers.WwwAuthenticate.Select(h => h.Scheme));
        }

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(expectedCode, doc.RootElement.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }
}
