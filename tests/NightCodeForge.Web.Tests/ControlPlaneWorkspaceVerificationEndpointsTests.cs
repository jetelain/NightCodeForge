using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneWorkspaceVerificationEndpointsTests
{
    private static WorkspaceVerificationResult MakeSampleResult(int wsId = 1, WorkspaceVerificationStatus status = WorkspaceVerificationStatus.Passed) =>
        new(
            WorkspaceId: wsId,
            WorkspaceName: "demo",
            Status: status,
            VerifiedAtUtc: new DateTime(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            BaseBranch: "main",
            VerifiedCommitSha: "0123456789abcdef0123456789abcdef01234567",
            ContainerImage: "ncf-agent-dotnet:v7",
            ContainerName: $"ncf-sandbox-{wsId}-verify",
            ExecutionMode: "ContainerSandbox",
            SkipTests: false,
            TotalDurationMs: 1234,
            Summary: "Build and fast tests passed (5/5 tests).",
            Phases:
            [
                new(WorkspaceVerificationPhaseKind.Build, "Build Gate", WorkspaceVerificationPhaseStatus.Passed, 0, 800, "dotnet build", "Build succeeded.")
            ],
            TestSummary: new(5, 5, 0, false, true),
            RemediationHints: []);

    [Fact]
    public async Task PostVerify_EnforcesAuthScopes_AdminAndAllAllowed_ReadAndTasksForbidden()
    {
        await using var host = await ControlPlaneStep1268CTestHost.CreateAsync();
        host.VerificationService
            .Setup(s => s.VerifyWorkspaceAsync(1, It.IsAny<WorkspaceVerificationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeSampleResult(1));

        var readKey = await host.MintKeyAsync("read", "api:read");
        var tasksKey = await host.MintKeyAsync("tasks", "api:tasks");
        var adminKey = await host.MintKeyAsync("admin", "api:admin");
        var fullKey = await host.MintKeyAsync("full", "api");

        using var anonClient = new HttpClient { BaseAddress = new Uri(host.Host.Urls.Single()) };
        var anonResp = await anonClient.PostAsync("/api/v1/workspaces/1/verify", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        using var readClient = host.CreateAuthorizedClient(readKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsync("/api/v1/workspaces/1/verify", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

        using var tasksClient = host.CreateAuthorizedClient(tasksKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await tasksClient.PostAsync("/api/v1/workspaces/1/verify", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

        using var adminClient = host.CreateAuthorizedClient(adminKey);
        var adminResp = await adminClient.PostAsync("/api/v1/workspaces/1/verify", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, adminResp.StatusCode);
        var json = await adminResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("Passed", doc.RootElement.GetProperty("status").GetString());

        using var fullClient = host.CreateAuthorizedClient(fullKey);
        Assert.Equal(HttpStatusCode.OK, (await fullClient.PostAsync("/api/v1/workspaces/1/verify", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
    }

    [Fact]
    public async Task PostVerify_Returns404ForUnknownWorkspace_And400ForInvalidTimeout()
    {
        await using var host = await ControlPlaneStep1268CTestHost.CreateAsync();
        var key = await host.MintKeyAsync("admin", "api:admin");
        using var client = host.CreateAuthorizedClient(key);

        host.VerificationService
            .Setup(s => s.VerifyWorkspaceAsync(999, It.IsAny<WorkspaceVerificationRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkspaceNotFoundException(999));

        var notFound = await client.PostAsync("/api/v1/workspaces/999/verify", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Contains("WORKSPACE_NOT_FOUND", await notFound.Content.ReadAsStringAsync());

        host.VerificationService
            .Setup(s => s.VerifyWorkspaceAsync(1, It.Is<WorkspaceVerificationRequest>(r => r.TimeoutSeconds == 2), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentOutOfRangeException("timeoutSeconds", "Invalid timeout."));

        var badReq = await client.PostAsync("/api/v1/workspaces/1/verify", new StringContent("""{"timeoutSeconds":2}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badReq.StatusCode);
    }

    [Fact]
    public async Task PostVerify_WhenStandby_Returns409InstanceStandby()
    {
        await using var host = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        var key = await host.MintKeyAsync("admin", "api:admin");
        using var client = host.CreateAuthorizedClient(key);

        var resp = await client.PostAsync("/api/v1/workspaces/1/verify", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Contains("INSTANCE_STANDBY", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PostVerify_WithInvalidActorHeader_Returns400()
    {
        await using var host = await ControlPlaneStep1268CTestHost.CreateAsync();
        var key = await host.MintKeyAsync("admin", "api:admin");
        using var client = host.CreateAuthorizedClient(key);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workspaces/1/verify")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Ncf-Actor", "invalid-actor");

        var resp = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task ControlPlaneQueryService_ListDoesNotReadGitHead_DetailComputesIsVerificationStale()
    {
        var ws = new Workspace
        {
            Id = 5,
            Name = "perf-check",
            RepositoryPath = "/repos/perf",
            DefaultBaseBranch = "main",
            LastVerificationStatus = WorkspaceVerificationStatus.Passed,
            LastVerifiedAtUtc = new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc),
            LastVerifiedCommitSha = "1111111111111111111111111111111111111111",
            LastVerificationSummary = "Passed"
        };

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([ws]);
        wsRepo.Setup(r => r.GetByIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(ws);

        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByWorkspaceIdAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var gitManager = new Mock<IGitWorkspaceManager>();
        gitManager.Setup(g => g.GetBaseBranchHeadShaAsync(ws, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync("2222222222222222222222222222222222222222");

        var securityMonitor = new Mock<IOptionsMonitor<SecurityOptions>>();
        securityMonitor.Setup(m => m.CurrentValue).Returns(new SecurityOptions());

        var queryService = new ControlPlaneQueryService(
            wsRepo.Object,
            taskRepo.Object,
            Mock.Of<ITaskDiffReader>(),
            Mock.Of<IEnvironmentDiagnosticShellService>(),
            Mock.Of<IInstanceOwnershipStore>(),
            Mock.Of<IOperationsControlService>(),
            securityMonitor.Object,
            SecretRedactor.CreatePatternOnly(),
            Mock.Of<IControlPlaneQueueProbe>(),
            gitManager.Object);

        var list = await queryService.GetWorkspacesAsync(CancellationToken.None);
        Assert.Single(list.Workspaces);
        Assert.Equal("Passed", list.Workspaces[0].Verification?.Status);
        Assert.Null(list.Workspaces[0].Verification?.IsVerificationStale);
        gitManager.Verify(g => g.GetBaseBranchHeadShaAsync(It.IsAny<Workspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var detail = await queryService.GetWorkspaceByIdAsync(5, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.True(detail!.Verification?.IsVerificationStale);
        gitManager.Verify(g => g.GetBaseBranchHeadShaAsync(ws, "main", It.IsAny<CancellationToken>()), Times.Once);

        gitManager.Setup(g => g.GetBaseBranchHeadShaAsync(ws, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var unavailableDetail = await queryService.GetWorkspaceByIdAsync(5, CancellationToken.None);
        Assert.Null(unavailableDetail!.Verification?.IsVerificationStale);
    }
}
