using System.Net;
using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneGitHubEndpointsTests
{
    [Fact]
    public async Task GitHubEndpoints_RequireAuthAndExpectedScopes()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        using var anon = new HttpClient { BaseAddress = new Uri(ctx.Host.Urls.Single()) };

        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/workspaces/1/settings/github")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/github/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/api/v1/workspaces/1/github/test", ControlPlaneStep1268CTestHost.JsonBody("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PatchAsync("/api/v1/workspaces/1/settings/github", ControlPlaneStep1268CTestHost.JsonBody("{}"))).StatusCode);

        var readKey = await ctx.MintKeyAsync("read-only", ControlPlaneScopes.ApiRead);
        using var readClient = ctx.CreateAuthorizedClient(readKey);

        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PostAsync("/api/v1/workspaces/1/github/test", ControlPlaneStep1268CTestHost.JsonBody("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PatchAsync("/api/v1/workspaces/1/settings/github", ControlPlaneStep1268CTestHost.JsonBody("{}"))).StatusCode);
    }

    [Fact]
    public async Task StandbyMatrix_AllowsReadsAndTest_BlocksMutationsWith409()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        var workspace = CreateWorkspace(ctx.TempRoot, enabled: true, owner: "octo", repo: "demo");
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);
        ctx.GitHubDeviceAuthService.Setup(a => a.IsConnectedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        ctx.GitHubDeviceAuthService.Setup(a => a.GetAuthenticatedUserAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubUser { Login = "octocat" });
        ctx.GitHubClientService.Setup(c => c.GetRepositoryAsync("octo", "demo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepository
            {
                Owner = "octo",
                Name = "demo",
                FullName = "octo/demo",
                Permissions = new GitHubRepositoryPermissions { Push = true, Admin = false }
            });

        var readKey = await ctx.MintKeyAsync("read-standby", ControlPlaneScopes.ApiRead);
        using var readClient = ctx.CreateAuthorizedClient(readKey);
        Assert.Equal(HttpStatusCode.OK, (await readClient.GetAsync("/api/v1/workspaces/1/settings/github")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await readClient.GetAsync("/api/v1/github/status")).StatusCode);

        using var adminClient = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var testResp = await adminClient.PostAsync("/api/v1/workspaces/1/github/test", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        Assert.Equal(HttpStatusCode.OK, testResp.StatusCode);

        var patchResp = await adminClient.PatchAsync("/api/v1/workspaces/1/settings/github", ControlPlaneStep1268CTestHost.JsonBody("""{"enabled":false}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(patchResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);

        var createResp = await adminClient.PostAsync("/api/v1/workspaces", ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(ctx.TempRoot)}}}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(createResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
    }

    [Fact]
    public async Task GitHubSettings_UnknownWorkspace_Returns404WorkspaceNotFound()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(999, It.IsAny<CancellationToken>())).ReturnsAsync((Workspace?)null);
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(
            await client.GetAsync("/api/v1/workspaces/999/settings/github"),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.WorkspaceNotFound);

        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(
            await client.PatchAsync("/api/v1/workspaces/999/settings/github", ControlPlaneStep1268CTestHost.JsonBody("""{"enabled":false}""")),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.WorkspaceNotFound);

        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(
            await client.PostAsync("/api/v1/workspaces/999/github/test", ControlPlaneStep1268CTestHost.JsonBody("{}")),
            HttpStatusCode.NotFound,
            ControlPlaneErrorCodes.WorkspaceNotFound);
    }

    [Theory]
    [InlineData("""{"pollingIntervalMinutes":0}""")]
    [InlineData("""{"pollingIntervalMinutes":1441}""")]
    [InlineData("""{"enabled":true,"repositoryOwner":"  ","repositoryName":"demo"}""")]
    [InlineData("""{"enabled":true,"repositoryOwner":"octo","repositoryName":""}""")]
    [InlineData("""{"issueTriageScope":1}""")]
    [InlineData("""{"issueTriageScope":"InvalidScope"}""")]
    public async Task PatchGitHubSettings_RejectsInvalidPayloadsWith400(string json)
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        var workspace = CreateWorkspace(ctx.TempRoot, enabled: false, owner: null, repo: null);
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(workspace);

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var resp = await client.PatchAsync("/api/v1/workspaces/1/settings/github", ControlPlaneStep1268CTestHost.JsonBody(json));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(resp, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.BadRequest);
        ctx.WorkspaceRepo.Verify(r => r.UpdateAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PatchGitHubSettings_PreservesWatermarkOnSameRepo_ResetsOnRepoChange_AndSyncsJobs()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        var workspace = CreateWorkspace(ctx.TempRoot, enabled: true, owner: "octo", repo: "demo");
        workspace.GitHubSettings.TriagedIssueNumbers = [10, 42];
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(() => workspace);
        ctx.WorkspaceRepo.Setup(r => r.UpdateAsync(It.IsAny<Workspace>(), It.IsAny<CancellationToken>()))
            .Callback<Workspace, CancellationToken>((w, _) => workspace = w)
            .Returns(Task.CompletedTask);

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        // Same repo, trimmed strings, incoming triagedIssueNumbers must be ignored and existing watermark preserved.
        var sameRepoResp = await client.PatchAsync(
            "/api/v1/workspaces/1/settings/github",
            ControlPlaneStep1268CTestHost.JsonBody("""
                {
                  "repositoryOwner": "  octo  ",
                  "repositoryName": " demo ",
                  "issueFilterLabel": " triage-me ",
                  "issueTriageEnabled": true,
                  "issueTriageScope": "AssignedToMeOnly",
                  "pullRequestDeliveryEnabled": true,
                  "taskMirroringEnabled": true,
                  "pollingIntervalMinutes": 10,
                  "triagedIssueNumbers": []
                }
                """));
        Assert.Equal(HttpStatusCode.OK, sameRepoResp.StatusCode);
        var sameBody = await sameRepoResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("token", sameBody, StringComparison.OrdinalIgnoreCase);

        using (var doc = JsonDocument.Parse(sameBody))
        {
            var settings = doc.RootElement.GetProperty("settings");
            Assert.Equal("octo", settings.GetProperty("repositoryOwner").GetString());
            Assert.Equal("demo", settings.GetProperty("repositoryName").GetString());
            Assert.Equal("triage-me", settings.GetProperty("issueFilterLabel").GetString());
            Assert.Equal("AssignedToMeOnly", settings.GetProperty("issueTriageScope").GetString());
            Assert.Equal([10, 42], settings.GetProperty("triagedIssueNumbers").EnumerateArray().Select(e => e.GetInt32()).ToArray());
        }

        // Switching repository clears triagedIssueNumbers watermark.
        var switchResp = await client.PatchAsync(
            "/api/v1/workspaces/1/settings/github",
            ControlPlaneStep1268CTestHost.JsonBody("""{"repositoryOwner":"octo","repositoryName":"other-repo"}"""));
        Assert.Equal(HttpStatusCode.OK, switchResp.StatusCode);
        Assert.Empty(workspace.GitHubSettings.TriagedIssueNumbers);

        // Verify Hangfire recurring jobs synchronized on save.
        ctx.RecurringJobManager.Verify(
            m => m.AddOrUpdate(It.IsAny<string>(), It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task GitHubStatusAndTest_RedactSecrets_AndReturnSuccessFalseWhenIncomplete()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        var unconfigured = CreateWorkspace(ctx.TempRoot, enabled: false, owner: null, repo: null);
        var configured = CreateWorkspace(ctx.TempRoot, enabled: true, owner: "octo", repo: "demo");
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(unconfigured);
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(configured);

        ctx.GitHubDeviceAuthService.Setup(a => a.IsConnectedAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("leak https://user:ghp_SECRETTOKEN123456@github.com/octo/demo.git"));

        ctx.GitHubClientService.Setup(c => c.GetRepositoryAsync("octo", "demo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepository
            {
                Owner = "octo",
                Name = "demo",
                FullName = "octo/demo",
                Permissions = new GitHubRepositoryPermissions { Push = true, Admin = true }
            });

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var statusBody = await client.GetStringAsync("/api/v1/github/status");
        Assert.DoesNotContain("ghp_SECRETTOKEN123456", statusBody, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(statusBody))
        {
            Assert.False(doc.RootElement.GetProperty("isConnected").GetBoolean());
            Assert.DoesNotContain("accessToken", statusBody, StringComparison.OrdinalIgnoreCase);
        }

        // Unconfigured workspace returns 200 OK with success: false so CLI exits 3.
        var incompleteResp = await client.PostAsync("/api/v1/workspaces/1/github/test", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        Assert.Equal(HttpStatusCode.OK, incompleteResp.StatusCode);
        using (var doc = JsonDocument.Parse(await incompleteResp.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        }

        var okResp = await client.PostAsync("/api/v1/workspaces/2/github/test", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        using (var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("octo/demo", doc.RootElement.GetProperty("repositoryFullName").GetString());
            Assert.True(doc.RootElement.GetProperty("hasPushAccess").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("hasAdminAccess").GetBoolean());
        }
    }

    [Fact]
    public async Task CreateWorkspace_ValidatesGitHubBeforeProvisioning_AndSyncsJobsWhenEnabled()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        // Invalid GitHub payload MUST fail fast with 400 BEFORE ProvisionWorkspaceAsync!
        var badCreate = await client.PostAsync(
            "/api/v1/workspaces",
            ControlPlaneStep1268CTestHost.JsonBody($$"""
                {
                  "path": {{JsonSerializer.Serialize(ctx.TempRoot)}},
                  "gitHub": { "enabled": true, "repositoryOwner": "", "repositoryName": "demo" }
                }
                """));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(badCreate, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.BadRequest);
        ctx.ProvisioningService.Verify(
            p => p.ProvisionWorkspaceAsync(It.IsAny<WorkspaceCreationModel>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Valid payload forwards GitHub + container capabilities and syncs Hangfire jobs.
        WorkspaceCreationModel? capturedModel = null;
        var createdWorkspace = CreateWorkspace(ctx.TempRoot, enabled: true, owner: "octo", repo: "demo");
        createdWorkspace.Id = 7;
        createdWorkspace.GitHubSettings.IssueTriageEnabled = true;

        ctx.ProvisioningService.Setup(p => p.ProbeRepositoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryProbeResult(true, true, "demo", ["main"], "main", ".NET", true, null));
        ctx.ProvisioningService.Setup(p => p.ProvisionWorkspaceAsync(It.IsAny<WorkspaceCreationModel>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .Callback<WorkspaceCreationModel, IProgress<string>?, CancellationToken>((m, _, _) => capturedModel = m)
            .ReturnsAsync(createdWorkspace);
        ctx.QueryService.Setup(q => q.GetWorkspaceByIdAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ControlPlaneWorkspaceDetailDto(
                7, Guid.NewGuid(), "demo", "📦", "#6366f1", ctx.TempRoot, "main", "ContainerSandbox",
                null, null, null, null, 180, 180, null, "Inherit",
                new ControlPlaneWorkspaceGitHubSummaryDto(true, "octo", "demo", true, true, true, 15),
                new Dictionary<string, int>(), new Dictionary<string, int>(), 0, 0, 0, DateTime.UtcNow));

        var okCreate = await client.PostAsync(
            "/api/v1/workspaces",
            ControlPlaneStep1268CTestHost.JsonBody($$"""
                {
                  "path": {{JsonSerializer.Serialize(ctx.TempRoot)}},
                  "name": "demo",
                  "configureCrossPlatformHygiene": true,
                  "includePlaywrightDeps": true,
                  "includeAndroidSdk": true,
                  "dotnetWorkloads": ["maui-android", "wasm-tools"],
                  "gitHub": {
                    "enabled": true,
                    "repositoryOwner": " octo ",
                    "repositoryName": " demo ",
                    "issueTriageEnabled": true,
                    "pullRequestDeliveryEnabled": true,
                    "taskMirroringEnabled": true
                  }
                }
                """));

        Assert.Equal(HttpStatusCode.Created, okCreate.StatusCode);
        Assert.NotNull(capturedModel);
        Assert.True(capturedModel!.ConfigureCrossPlatformHygiene);
        Assert.True(capturedModel.HasContainerCapabilityOverrides);
        Assert.True(capturedModel.IncludePlaywrightDeps);
        Assert.True(capturedModel.IncludeAndroidSdk);
        Assert.Equal("maui-android, wasm-tools", capturedModel.DotnetWorkloadsText);
        Assert.NotNull(capturedModel.GitHubSettings);
        Assert.Equal("octo", capturedModel.GitHubSettings!.RepositoryOwner);
        Assert.Equal("demo", capturedModel.GitHubSettings.RepositoryName);

        ctx.RecurringJobManager.Verify(
            m => m.AddOrUpdate(It.IsAny<string>(), It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task ProbeWorkspace_RedactsOriginRemoteUrl()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        ctx.ProvisioningService.Setup(p => p.ProbeRepositoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryProbeResult(
                Exists: true,
                IsGitRepository: true,
                SuggestedName: "demo",
                AvailableBranches: ["main"],
                DetectedBaseBranch: "main",
                DetectedTechStack: ".NET",
                HasAgentsMarkdown: true,
                WarningMessage: null,
                CanonicalPath: ctx.TempRoot,
                RemoteUrls: ["https://user:ghp_SECRET999@github.com/octo/demo.git"],
                OriginRemoteUrl: "https://user:ghp_SECRET999@github.com/octo/demo.git"));

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var resp = await client.PostAsync(
            "/api/v1/workspaces/probe",
            ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(ctx.TempRoot)}}}"""));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("ghp_SECRET999", body, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(body);
        Assert.Contains("github.com/octo/demo.git", doc.RootElement.GetProperty("originRemoteUrl").GetString());
    }

    [Fact]
    public async Task WorkspaceProvisioningService_ProbeRepositoryAsync_PrefersOriginFetchAndRedactsCredentials()
    {
        var tempRepo = Path.Combine(Path.GetTempPath(), $"ncf-probe-origin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRepo, ".git"));
        try
        {
            var gitRunner = new Mock<IGitCliRunner>();
            gitRunner.Setup(g => g.ExecuteAsync(
                    It.IsAny<string>(),
                    It.Is<IEnumerable<string>>(args => args.Contains("remote") && args.Contains("-v")),
                    It.IsAny<int?>(),
                    It.IsAny<IReadOnlyDictionary<string, string>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitCommandResult(
                    0,
                    "upstream\thttps://github.com/upstream/other.git (fetch)\n" +
                    "origin\thttps://user:ghp_PUSHTOKEN@github.com/octo/push-demo.git (push)\n" +
                    "origin\thttps://user:ghp_FETCHTOKEN@github.com/octo/fetch-demo.git (fetch)\n",
                    string.Empty,
                    TimeSpan.Zero));
            gitRunner.Setup(g => g.ExecuteAsync(
                    It.IsAny<string>(),
                    It.Is<IEnumerable<string>>(args => !args.Contains("remote")),
                    It.IsAny<int?>(),
                    It.IsAny<IReadOnlyDictionary<string, string>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitCommandResult(0, "main\n", string.Empty, TimeSpan.Zero));

            var svc = new WorkspaceProvisioningService(
                Mock.Of<NightCodeForge.Core.Repositories.IWorkspaceRepository>(),
                Mock.Of<IGitMirrorSyncService>(),
                Mock.Of<IWorkspacePathResolver>(),
                Mock.Of<IWslMetadataService>(),
                gitRunner.Object,
                Mock.Of<ITaskMarkdownSyncService>(),
                Mock.Of<ITaskDiskSyncCoordinator>(),
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkspaceProvisioningService>.Instance);

            var probe = await svc.ProbeRepositoryAsync(tempRepo, CancellationToken.None);

            Assert.NotNull(probe.OriginRemoteUrl);
            Assert.Contains("github.com/octo/fetch-demo.git", probe.OriginRemoteUrl, StringComparison.Ordinal);
            Assert.DoesNotContain("ghp_FETCHTOKEN", probe.OriginRemoteUrl, StringComparison.Ordinal);
            Assert.DoesNotContain("ghp_PUSHTOKEN", probe.OriginRemoteUrl, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempRepo))
            {
                try { Directory.Delete(tempRepo, recursive: true); } catch (IOException) { }
            }
        }
    }

    private static Workspace CreateWorkspace(string repoPath, bool enabled, string? owner, string? repo) =>
        new()
        {
            Id = 1,
            Name = "demo",
            RepositoryPath = repoPath,
            DefaultBaseBranch = "main",
            GitHubSettings = new GitHubIntegrationSettings
            {
                Enabled = enabled,
                RepositoryOwner = owner,
                RepositoryName = repo
            }
        };
}
