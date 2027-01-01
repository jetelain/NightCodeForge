using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneWorkspaceEndpointsTests : IDisposable
{
    private readonly string _repoDir;

    public ControlPlaneWorkspaceEndpointsTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), $"ncf-cp-ws-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_repoDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoDir))
        {
            try { Directory.Delete(_repoDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Probe_RequiresAdminScope_Returns403ForReadAndTasksKeys()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        var readKey = await ctx.MintKeyAsync("read-key", ControlPlaneScopes.ApiRead);
        var tasksKey = await ctx.MintKeyAsync("tasks-key", ControlPlaneScopes.ApiTasks);

        foreach (var key in new[] { readKey, tasksKey })
        {
            using var client = ctx.CreateAuthorizedClient(key);
            var resp = await client.PostAsync(
                "/api/v1/workspaces/probe",
                ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(_repoDir)}}}"""));
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Probe_WorksInStandbyMode_AndRedactsRemoteCredentials()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        ctx.ProvisioningService
            .Setup(p => p.ProbeRepositoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryProbeResult(
                Exists: true,
                IsGitRepository: true,
                SuggestedName: "demo",
                AvailableBranches: ["main"],
                DetectedBaseBranch: "main",
                DetectedTechStack: ".NET",
                HasAgentsMarkdown: true,
                WarningMessage: null,
                CanonicalPath: _repoDir,
                RemoteUrls: ["https://user:ghp_SUPERSECRET123456@github.com/org/repo.git"]));

        var resp = await client.PostAsync(
            "/api/v1/workspaces/probe",
            ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(_repoDir)}}}"""));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("ghp_SUPERSECRET123456", body, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MutatingWorkspaceEndpoints_EnforceStandby409()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var postResp = await client.PostAsync("/api/v1/workspaces", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(postResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);

        var patchResp = await client.PatchAsync("/api/v1/workspaces/1", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(patchResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);

        var delResp = await client.DeleteAsync("/api/v1/workspaces/1");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(delResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
    }

    [Fact]
    public async Task CreateWorkspace_Returns201_AndMapsDuplicateConflictTo409()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        ctx.ProvisioningService
            .Setup(p => p.ProbeRepositoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryProbeResult(true, true, "demo", ["main"], "main", ".NET", true, null, CanonicalPath: _repoDir, RemoteUrls: []));
        ctx.ProvisioningService
            .Setup(p => p.ProvisionWorkspaceAsync(It.IsAny<WorkspaceCreationModel>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 42, Name = "demo", RepositoryPath = _repoDir });
        ctx.QueryService
            .Setup(q => q.GetWorkspaceByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ControlPlaneWorkspaceDetailDto(
                42, Guid.NewGuid(), "demo", "📦", "#6366f1", _repoDir, "main", "ContainerSandbox",
                null, null, null, null, 180, 180, null, "Inherit",
                new ControlPlaneWorkspaceGitHubSummaryDto(false, null, null, false, false, false, 5),
                new Dictionary<string, int>(), new Dictionary<string, int>(), 0, 0, 0, DateTime.UtcNow));

        var created = await client.PostAsync(
            "/api/v1/workspaces",
            ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(_repoDir)}},"name":"demo"}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        ctx.ProvisioningService
            .Setup(p => p.ProvisionWorkspaceAsync(It.IsAny<WorkspaceCreationModel>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(WorkspaceConflictException.DuplicateName("demo"));

        var conflict = await client.PostAsync(
            "/api/v1/workspaces",
            ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(_repoDir)}},"name":"demo"}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(conflict, HttpStatusCode.Conflict, ControlPlaneErrorCodes.WorkspaceConflict);
    }

    [Fact]
    public async Task RemoveWorkspace_Returns409WorkspaceInUse_WhenBlocked()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        ctx.LifecycleService
            .Setup(s => s.RemoveWorkspaceAsync(7, It.IsAny<CancellationToken>()))
            .ThrowsAsync(WorkspaceConflictException.InUse(7, "active task(s) [#99]"));

        var resp = await client.DeleteAsync("/api/v1/workspaces/7");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(resp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.WorkspaceInUse);
    }

    [Fact]
    public async Task WorkspaceDeletionGuard_AllowsFinishedTriage_BlocksActiveTriageIdeationTasksAndHangfire()
    {
        var ws = new Workspace { Id = 1, Name = "ws", RepositoryPath = _repoDir };

        // 1. Finished triage task (Status == Triage, HasExecutionRun == true) MUST NOT block!
        var finishedTriage = new ForgeTask { Id = 10, WorkspaceId = 1, Status = TaskOverallStatus.Triage, HasExecutionRun = true };
        var taskRepo = new Mock<ITaskRepository>();
        taskRepo.Setup(r => r.GetByWorkspaceIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([finishedTriage]);
        var telemetry = new Mock<IOperationsTelemetryService>();
        telemetry.Setup(t => t.GetActiveTasks()).Returns([]);
        var ideation = new Mock<IIdeationConversationCoordinator>();
        ideation.Setup(i => i.GetWorkspaceConversationsAsync(1, It.IsAny<CancellationToken>(), null)).ReturnsAsync([new Conversation { Id = 100 }]);
        ideation.Setup(i => i.IsConversationGenerating(100)).Returns(false);
        ideation.Setup(i => i.HasActiveTurn).Returns(true); // Another workspace is generating — MUST NOT block workspace 1!
        var queue = new Mock<IControlPlaneQueueProbe>();
        queue.Setup(q => q.HasActiveJobsForTasks(It.IsAny<IReadOnlySet<int>>())).Returns(false);

        var guard = new WorkspaceDeletionGuard(taskRepo.Object, telemetry.Object, ideation.Object, queue.Object);
        Assert.Null(await guard.CheckDeletionBlockedAsync(ws));

        // 2. Active triage in telemetry MUST block!
        telemetry.Setup(t => t.GetActiveTasks()).Returns([new ActiveTaskSummary(10, "Triage Task", "triage", TaskPriority.Normal, "triage", DateTime.UtcNow)]);
        var activeTriageBlock = await guard.CheckDeletionBlockedAsync(ws);
        Assert.NotNull(activeTriageBlock);
        Assert.Contains(10, activeTriageBlock!.BlockingTaskIds);

        // 3. Active ideation turn in workspace conversation MUST block!
        telemetry.Setup(t => t.GetActiveTasks()).Returns([]);
        ideation.Setup(i => i.IsConversationGenerating(100)).Returns(true);
        var ideationBlock = await guard.CheckDeletionBlockedAsync(ws);
        Assert.NotNull(ideationBlock);
        Assert.Contains(100, ideationBlock!.BlockingConversationIds);

        // 4. Active Hangfire job MUST block!
        ideation.Setup(i => i.IsConversationGenerating(100)).Returns(false);
        queue.Setup(q => q.HasActiveJobsForTasks(It.IsAny<IReadOnlySet<int>>())).Returns(true);
        var hangfireBlock = await guard.CheckDeletionBlockedAsync(ws);
        Assert.NotNull(hangfireBlock);
        Assert.True(hangfireBlock!.HasActiveHangfireJobs);

        // 5. Active task state (Open && HasExecutionRun / Reviewed / Implemented / Ready) MUST block!
        queue.Setup(q => q.HasActiveJobsForTasks(It.IsAny<IReadOnlySet<int>>())).Returns(false);
        foreach (var (status, hasRun) in new[]
                 {
                     (TaskOverallStatus.Open, true),
                     (TaskOverallStatus.Reviewed, false),
                     (TaskOverallStatus.Implemented, false),
                     (TaskOverallStatus.Ready, false)
                 })
        {
            taskRepo.Setup(r => r.GetByWorkspaceIdAsync(1, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new ForgeTask { Id = 20, WorkspaceId = 1, Status = status, HasExecutionRun = hasRun }]);
            var taskBlock = await guard.CheckDeletionBlockedAsync(ws);
            Assert.NotNull(taskBlock);
            Assert.Contains(20, taskBlock!.BlockingTaskIds);
        }
    }

    [Fact]
    public async Task WorkspaceProvisioningService_ProbePassesNoFsMonitor_AndRedactsRemoteUrls()
    {
        var gitRunner = new Mock<IGitCliRunner>();
        var recordedArgs = new List<IReadOnlyList<string>>();

        gitRunner.Setup(g => g.ExecuteAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<int?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<string>, int?, IReadOnlyDictionary<string, string>?, CancellationToken>((_, args, _, _, _) =>
                recordedArgs.Add(args.ToList()))
            .ReturnsAsync((string _, IEnumerable<string> args, int? _, IReadOnlyDictionary<string, string>? _, CancellationToken _) =>
            {
                var list = args.ToList();
                if (list.Contains("branch"))
                {
                    return new GitCommandResult(0, "main\n", "", TimeSpan.Zero);
                }
                if (list.Contains("remote"))
                {
                    return new GitCommandResult(0, "origin\thttps://user:ghp_TOKENSECRET12345@github.com/org/app.git (fetch)\n", "", TimeSpan.Zero);
                }
                return new GitCommandResult(0, "true", "", TimeSpan.Zero);
            });

        var service = new WorkspaceProvisioningService(
            Mock.Of<IWorkspaceRepository>(),
            Mock.Of<IGitMirrorSyncService>(),
            Mock.Of<IWorkspacePathResolver>(),
            Mock.Of<IWslMetadataService>(),
            gitRunner.Object,
            Mock.Of<ITaskMarkdownSyncService>(),
            Mock.Of<ITaskDiskSyncCoordinator>(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            NullLogger<WorkspaceProvisioningService>.Instance);

        var probe = await service.ProbeRepositoryAsync(_repoDir);

        Assert.True(probe.IsGitRepository);
        Assert.NotEmpty(recordedArgs);
        Assert.All(recordedArgs, args =>
        {
            Assert.True(args.Count >= 2);
            Assert.Equal("-c", args[0]);
            Assert.Equal("core.fsmonitor=false", args[1]);
        });
        Assert.NotNull(probe.RemoteUrls);
        Assert.Single(probe.RemoteUrls!);
        Assert.DoesNotContain("ghp_TOKENSECRET12345", probe.RemoteUrls![0], StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", probe.RemoteUrls![0], StringComparison.Ordinal);
    }

    [Fact]
    public void HangfireQueueProbe_ChecksScheduledJobs_FailsClosed_AndIgnoresUnrelatedWorkspaceIdIntArg()
    {
        var taskIdSet = new HashSet<int> { 7 };

        // Unrelated method with workspaceId = 7 MUST NOT match taskId 7!
        var unrelatedMethod = typeof(FakeUnrelatedJob).GetMethod(nameof(FakeUnrelatedJob.CleanupWorkspace))!;
        var unrelatedJob = new Hangfire.Common.Job(unrelatedMethod, 7);
        Assert.False(HangfireControlPlaneQueueProbe.JobReferencesAnyTask(unrelatedJob, taskIdSet));

        // Method with taskId parameter MUST match!
        var taskMethod = typeof(FakeTaskJob).GetMethod(nameof(FakeTaskJob.RunTask))!;
        var taskJob = new Hangfire.Common.Job(taskMethod, 7);
        Assert.True(HangfireControlPlaneQueueProbe.JobReferencesAnyTask(taskJob, taskIdSet));

        // ScheduledJobs MUST be inspected by HasActiveJobsForTasks
        var scheduledList = new Hangfire.Storage.Monitoring.JobList<Hangfire.Storage.Monitoring.ScheduledJobDto>(
            [new KeyValuePair<string, Hangfire.Storage.Monitoring.ScheduledJobDto>(
                "job-1",
                new Hangfire.Storage.Monitoring.ScheduledJobDto { Job = taskJob })]);

        var monitoring = new Mock<Hangfire.Storage.IMonitoringApi>();
        monitoring.Setup(m => m.ProcessingJobs(It.IsAny<int>(), It.IsAny<int>()))
            .Returns(new Hangfire.Storage.Monitoring.JobList<Hangfire.Storage.Monitoring.ProcessingJobDto>([]));
        monitoring.Setup(m => m.ScheduledJobs(It.IsAny<int>(), It.IsAny<int>()))
            .Returns(scheduledList);
        monitoring.Setup(m => m.EnqueuedJobs(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
            .Returns(new Hangfire.Storage.Monitoring.JobList<Hangfire.Storage.Monitoring.EnqueuedJobDto>([]));

        var storage = new Mock<Hangfire.JobStorage>();
        storage.Setup(s => s.GetMonitoringApi()).Returns(monitoring.Object);

        var probe = new HangfireControlPlaneQueueProbe(storage.Object, NullLogger<HangfireControlPlaneQueueProbe>.Instance);
        Assert.True(probe.HasActiveJobsForTasks(taskIdSet));

        // Monitoring failure MUST fail closed (throw InvalidOperationException, NOT return false)
        var brokenStorage = new Mock<Hangfire.JobStorage>();
        brokenStorage.Setup(s => s.GetMonitoringApi()).Throws(new TimeoutException("db busy"));
        var brokenProbe = new HangfireControlPlaneQueueProbe(brokenStorage.Object, NullLogger<HangfireControlPlaneQueueProbe>.Instance);
        Assert.Throws<InvalidOperationException>(() => brokenProbe.HasActiveJobsForTasks(taskIdSet));
    }

    private sealed class FakeUnrelatedJob
    {
        public void CleanupWorkspace(int workspaceId) { _ = workspaceId; }
    }

    private sealed class FakeTaskJob
    {
        public void RunTask(int taskId) { _ = taskId; }
    }

    [Fact]
    public async Task Probe_SurfacesSubmoduleFields_AndRedactsCredentialsInSubmoduleWarning()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        ctx.ProvisioningService
            .Setup(p => p.ProbeRepositoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryProbeResult(
                Exists: true,
                IsGitRepository: true,
                SuggestedName: "sub-demo",
                AvailableBranches: ["main"],
                DetectedBaseBranch: "main",
                DetectedTechStack: ".NET",
                HasAgentsMarkdown: false,
                WarningMessage: null,
                CanonicalPath: _repoDir,
                RemoteUrls: [],
                HasSubmodules: true,
                SubmoduleCount: 2,
                UninitializedSubmoduleCount: 1,
                DirtySubmoduleCount: 1,
                SubmoduleWarning: "Failed cloning https://user:ghp_SUBMODSECRET999@github.com/org/sub.git"));

        var resp = await client.PostAsync(
            "/api/v1/workspaces/probe",
            ControlPlaneStep1268CTestHost.JsonBody($$"""{"path":{{JsonSerializer.Serialize(_repoDir)}}}"""));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("ghp_SUBMODSECRET999", body, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", body, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("hasSubmodules").GetBoolean());
        Assert.Equal(2, root.GetProperty("submoduleCount").GetInt32());
        Assert.Equal(1, root.GetProperty("uninitializedSubmoduleCount").GetInt32());
        Assert.Equal(1, root.GetProperty("dirtySubmoduleCount").GetInt32());
    }
}
