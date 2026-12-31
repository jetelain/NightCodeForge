using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.Storage.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Overwatch;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Services.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Overwatch;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests;

public sealed class OverwatchServicesTests : IDisposable
{
    private readonly string _tempDir;

    public OverwatchServicesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-ow-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    // ---- Helpers ----

    public static class FakeHangfireJob
    {
        public static void Run(int taskId) { _ = taskId; }
    }

    private static Job CreateTaskJob(int taskId) =>
        Job.FromExpression(() => FakeHangfireJob.Run(taskId));

    private static JobList<EnqueuedJobDto> MakeEnqueued(params (string Id, int TaskId, DateTime EnqueuedAt)[] items)
    {
        var list = new JobList<EnqueuedJobDto>(items.Select(i =>
            new KeyValuePair<string, EnqueuedJobDto>(
                i.Id,
                new EnqueuedJobDto
                {
                    Job = CreateTaskJob(i.TaskId),
                    State = "Enqueued",
                    EnqueuedAt = i.EnqueuedAt,
                    InEnqueuedState = true
                })));
        return list;
    }

    private sealed class FakeActivityStreamer : IAgentActivityStreamer
    {
        private readonly Channel<AgentActivityEvent> _channel = Channel.CreateUnbounded<AgentActivityEvent>();

        public Task BroadcastAsync(AgentActivityEvent activityEvent, CancellationToken cancellationToken = default)
        {
            _channel.Writer.TryWrite(activityEvent);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<AgentActivityEvent> SubscribeAsync(
            int? taskId = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var ev in _channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!taskId.HasValue || ev.TaskId == taskId.Value)
                {
                    yield return ev;
                }
            }
        }
    }

    // ---- QueueControlService Tests ----

    [Fact]
    public async Task QueueControlService_GetSnapshot_GroupsLegacyAndPriorityBuckets()
    {
        var taskRepo = new InMemoryTaskRepository();
        var t1 = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Urgent task", Priority = TaskPriority.Critical, CurrentStageId = "implementation" });
        var t2 = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Legacy task", Priority = TaskPriority.Normal, CurrentStageId = "task-review" });

        var now = DateTime.UtcNow.AddMinutes(-2);
        var monitoring = new Mock<IMonitoringApi>();
        monitoring.Setup(m => m.Servers()).Returns([]);
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, It.IsAny<int>())).Returns(MakeEnqueued(("u1", t1.Id, now)));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmInference, 0, It.IsAny<int>())).Returns(MakeEnqueued(("leg1", t2.Id, now)));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.Default, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.ProcessingJobs(0, It.IsAny<int>())).Returns(new JobList<ProcessingJobDto>([]));
        monitoring.Setup(m => m.FailedJobs(0, It.IsAny<int>())).Returns(new JobList<FailedJobDto>([]));

        var storage = new Mock<JobStorage>();
        storage.Setup(s => s.GetMonitoringApi()).Returns(monitoring.Object);

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        using var sp = services.BuildServiceProvider();

        var sut = new QueueControlService(
            storage.Object,
            Mock.Of<IBackgroundJobClient>(),
            Mock.Of<ITaskJobQueue>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IControlPlaneEventStreamService>(),
            NullLogger<QueueControlService>.Instance);

        var snapshot = await sut.GetSnapshotAsync(CancellationToken.None);

        Assert.Single(snapshot.Urgent);
        Assert.Equal("u1", snapshot.Urgent[0].JobId);
        Assert.Equal(t1.Id, snapshot.Urgent[0].TaskId);
        Assert.Single(snapshot.Legacy);
        Assert.Equal("leg1", snapshot.Legacy[0].JobId);
        Assert.Equal(HangfireQueues.LlmInference, snapshot.Legacy[0].QueueName);
    }

    [Fact]
    public async Task QueueControlService_PromoteUrgent_MovesJobAndThrowsWhenMissing()
    {
        var taskRepo = new InMemoryTaskRepository();
        var t1 = await taskRepo.CreateAsync(new ForgeTask { WorkspaceId = 1, Title = "Queued", Priority = TaskPriority.Normal, CurrentStageId = "implementation" });

        var monitoring = new Mock<IMonitoringApi>();
        monitoring.Setup(m => m.Servers()).Returns([]);
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmUrgent, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmCodeReview, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmImplementation, 0, It.IsAny<int>())).Returns(MakeEnqueued(("impl-1", t1.Id, DateTime.UtcNow)));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmTaskReview, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.LlmInference, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.EnqueuedJobs(HangfireQueues.Default, 0, It.IsAny<int>())).Returns(new JobList<EnqueuedJobDto>([]));
        monitoring.Setup(m => m.ProcessingJobs(0, It.IsAny<int>())).Returns(new JobList<ProcessingJobDto>([]));
        monitoring.Setup(m => m.FailedJobs(0, It.IsAny<int>())).Returns(new JobList<FailedJobDto>([]));

        var storage = new Mock<JobStorage>();
        storage.Setup(s => s.GetMonitoringApi()).Returns(monitoring.Object);

        var jobClient = new Mock<IBackgroundJobClient>();
        jobClient.Setup(c => c.ChangeState("impl-1", It.Is<IState>(s => s is EnqueuedState && ((EnqueuedState)s).Queue == HangfireQueues.LlmUrgent), null))
            .Returns(true);

        var eventStream = new Mock<IControlPlaneEventStreamService>();
        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(taskRepo);
        using var sp = services.BuildServiceProvider();

        var sut = new QueueControlService(
            storage.Object,
            jobClient.Object,
            Mock.Of<ITaskJobQueue>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            eventStream.Object,
            NullLogger<QueueControlService>.Instance);

        var promoted = await sut.PromoteUrgentAsync(t1.Id, AuditActors.Cli, CancellationToken.None);
        Assert.Equal("impl-1", promoted.JobId);
        Assert.False(promoted.AlreadyUrgent);
        Assert.Equal(TaskPriority.Critical, (await taskRepo.GetByIdAsync(t1.Id))!.Priority);
        eventStream.Verify(e => e.Publish(It.Is<ControlPlaneEventRecord>(r => r.EventType == ControlPlaneEventTypes.QueueChanged)), Times.Once);

        await Assert.ThrowsAsync<QueueJobNotFoundException>(() => sut.PromoteUrgentAsync(9999, AuditActors.Cli, CancellationToken.None));
    }

    // ---- LlmRuntimeControlService Tests ----

    [Fact]
    public async Task LlmRuntimeControlService_SanitizesEndpointsFiltersCatalogAndValidatesPreload()
    {
        var gateway = new Mock<ILlmGatewayService>();
        gateway.Setup(g => g.ProviderType).Returns(LlmProviderType.OpenAiCompatible);
        gateway.Setup(g => g.GetGatewayStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new GatewayStatusReport(
            IsConnected: true,
            ProviderType: LlmProviderType.OpenAiCompatible,
            BaseUrl: "https://user:supersecret@api.example.com:8443/v1?api_key=sk-1234567890abcdef",
            Version: "1.2.3",
            FleetTargets:
            [
                new FleetTargetStatus(
                    Name: "node-1",
                    Url: "http://admin:pw@10.0.0.5:11434/?token=secret",
                    Enabled: true,
                    Liveness: FleetLiveness.Online,
                    LatencyMs: 12,
                    Hardware: new FleetTargetHardware("RTX", "NVIDIA", ["GPU0"], 24576, 2),
                    Execution: new FleetTargetExecution(1, "qwen3:32b", "32k"))
            ]));
        gateway.Setup(g => g.GetResidentModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ResidentModelInfo("qwen3:32b", "qwen3:32b", 20_000_000_000, 18_000_000_000, DateTimeOffset.UtcNow.AddMinutes(10))
        ]);

        var catalog = new Mock<ILlmModelCatalogService>();
        catalog.Setup(c => c.GetAvailableModelsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new AvailableModelInfo("qwen/qwen3-32b", "Qwen 3 32B", 32768, ProviderType: LlmProviderType.OpenAiCompatible, SupportsReasoning: true, SupportsTools: true),
            new AvailableModelInfo("anthropic/claude-sonnet", "Claude Sonnet", 200000, ProviderType: LlmProviderType.OpenAiCompatible, SupportsVision: true, SupportsTools: true)
        ]);

        var preload = new Mock<ILlmModelPreloadService>();
        preload.Setup(p => p.PreloadModelAsync("qwen/qwen3-32b", It.IsAny<ModelPreloadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPreloadResult(true, "qwen/qwen3-32b", SelectedTarget: "node-1", PreloadDurationMs: 420));

        var sut = new LlmRuntimeControlService(
            gateway.Object,
            catalog.Object,
            preload.Object,
            SecretRedactor.CreatePatternOnly(),
            NullLogger<LlmRuntimeControlService>.Instance);

        var status = await sut.GetStatusAsync(CancellationToken.None);
        Assert.Equal("https://api.example.com:8443/v1", status.Endpoint);
        Assert.DoesNotContain("supersecret", status.Endpoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-123456", status.Endpoint, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("http://10.0.0.5:11434", status.Nodes[0].Endpoint);
        Assert.DoesNotContain("pw", status.Nodes[0].Endpoint!, StringComparison.OrdinalIgnoreCase);
        Assert.Single(status.ResidentModels);

        var filtered = await sut.GetModelsAsync("qwen", CancellationToken.None);
        Assert.Equal(1, filtered.TotalCount);
        Assert.Equal("qwen/qwen3-32b", filtered.Models[0].ModelId);

        var preloadRes = await sut.PreloadModelAsync("qwen/qwen3-32b", 32768, AuditActors.Cli, CancellationToken.None);
        Assert.True(preloadRes.Success);
        Assert.Equal(420, preloadRes.DurationMs);

        await Assert.ThrowsAsync<ModelNotFoundException>(() =>
            sut.PreloadModelAsync("does-not-exist", null, AuditActors.Cli, CancellationToken.None));
    }

    // ---- OverwatchDiagnosticsService Tests ----

    [Fact]
    public async Task OverwatchDiagnosticsService_LogsAllowlistRedactionAndMissingDir()
    {
        var logsDir = Path.Combine(_tempDir, "logs");
        Directory.CreateDirectory(logsDir);
        var secretKey = "sk-proj-TestSecretKeyValue1234567890abcdef";
        var logFile = Path.Combine(logsDir, "nightcodeforge-20261231.log");
        await File.WriteAllLinesAsync(logFile,
        [
            "[2026-12-31 12:00:00.000 +00:00 INF] NightCodeForge.Web.App: Starting server normally",
            $"[2026-12-31 12:00:01.000 +00:00 WRN] Hangfire.BackgroundJobServer: Retrying job with key {secretKey}",
            "[2026-12-31 12:00:02.000 +00:00 ERR] NightCodeForge.Web.Worker: Unhandled error occurred"
        ]);

        var sut = new OverwatchDiagnosticsService(
            new TranscriptAnalysisService(),
            Mock.Of<IEnvoyEgressAuditService>(),
            Mock.Of<IContainerEgressSettingsService>(),
            new InMemoryTaskRepository(),
            new InMemoryWorkspaceRepository(),
            new OverwatchLogDirectoryProvider(logsDir),
            SecretRedactor.CreatePatternOnly(),
            NullLogger<OverwatchDiagnosticsService>.Instance);

        var appLogs = await sut.GetLogsAsync("app", "Warning", 10, CancellationToken.None);
        Assert.Equal(2, appLogs.Entries.Count);
        Assert.All(appLogs.Entries, e => Assert.DoesNotContain(secretKey, e.Message, StringComparison.Ordinal));

        var hfLogs = await sut.GetLogsAsync("hangfire", null, 10, CancellationToken.None);
        Assert.Single(hfLogs.Entries);
        Assert.Contains("Hangfire", hfLogs.Entries[0].SourceContext);
        Assert.DoesNotContain(secretKey, hfLogs.Entries[0].Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<InvalidLogSourceException>(() => sut.GetLogsAsync("../secrets", null, 10, CancellationToken.None));

        var missingDirSut = new OverwatchDiagnosticsService(
            new TranscriptAnalysisService(),
            Mock.Of<IEnvoyEgressAuditService>(),
            Mock.Of<IContainerEgressSettingsService>(),
            new InMemoryTaskRepository(),
            new InMemoryWorkspaceRepository(),
            new OverwatchLogDirectoryProvider(Path.Combine(_tempDir, "nonexistent-logs")),
            SecretRedactor.CreatePatternOnly(),
            NullLogger<OverwatchDiagnosticsService>.Instance);

        var emptyLogs = await missingDirSut.GetLogsAsync("app", null, 10, CancellationToken.None);
        Assert.Empty(emptyLogs.Entries);
        Assert.Null(emptyLogs.LogFileName);
    }

    [Fact]
    public async Task OverwatchDiagnosticsService_TaskFrictionMetricsAndBlockedEgress()
    {
        var repoDir = Path.Combine(_tempDir, "repo");
        var transcriptsDir = Path.Combine(repoDir, "docs", "transcripts");
        Directory.CreateDirectory(transcriptsDir);

        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace { Name = "Demo", RepositoryPath = repoDir });
        var taskRepo = new InMemoryTaskRepository();
        var task = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Fix build",
            Status = TaskOverallStatus.Failed,
            UpdatedAt = DateTime.UtcNow
        });

        await taskRepo.AddExecutionRecordAsync(new StageExecutionRecord
        {
            TaskId = task.Id,
            StageId = "implementation",
            PromptTokens = 1000,
            CachedInputTokens = 200,
            CompletionTokens = 300,
            Cost = 0.05,
            CloudSavings = 0.25,
            Currency = "USD",
            Status = StageExecutionStatus.Failed,
            StartedAt = DateTime.UtcNow.AddHours(-1)
        });
        await taskRepo.AddExecutionRecordAsync(new StageExecutionRecord
        {
            TaskId = task.Id,
            StageId = "implementation",
            PromptTokens = 500,
            CompletionTokens = 100,
            Cost = 0.02,
            Currency = "EUR",
            Status = StageExecutionStatus.Completed,
            StartedAt = DateTime.UtcNow
        });

        await File.WriteAllTextAsync(
            Path.Combine(transcriptsDir, $"2026-12-31-task-{task.Id}-implementation-failed.md"),
            $"---\ntask_id: {task.Id}\nstage_id: implementation\nstatus: Failed\n---\n### [00:01] Assistant\nerror CS0103: missing\n");

        var egressAudit = new Mock<IEnvoyEgressAuditService>();
        egressAudit.Setup(a => a.GetRecentEntries(It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .Returns([new EgressConnectionLogEntry("e1", DateTimeOffset.UtcNow, "TLS", "evil.example", "evil.example:443", ContainerEgressConstants.ActionBlocked, ws.Id, task.Id)]);

        var egressSettings = new Mock<IContainerEgressSettingsService>();
        egressSettings.Setup(s => s.GetConfig()).Returns(new ContainerEgressOptions { Enabled = false, Profile = EgressProfile.Unrestricted });

        var sut = new OverwatchDiagnosticsService(
            new TranscriptAnalysisService(),
            egressAudit.Object,
            egressSettings.Object,
            taskRepo,
            wsRepo,
            new OverwatchLogDirectoryProvider(Path.Combine(_tempDir, "logs")),
            SecretRedactor.CreatePatternOnly(),
            NullLogger<OverwatchDiagnosticsService>.Instance);

        var friction = await sut.GetTaskFrictionAsync(task.Id, CancellationToken.None);
        Assert.Equal(1, friction.TranscriptCount);
        Assert.Contains("implementation", friction.AffectedStages);
        await Assert.ThrowsAsync<TaskNotFoundException>(() => sut.GetTaskFrictionAsync(99999, CancellationToken.None));

        var metrics = await sut.GetMetricsSummaryAsync(ws.Id, 7, CancellationToken.None);
        Assert.Equal(1500, metrics.PromptTokens);
        Assert.Equal(200, metrics.CachedInputTokens);
        Assert.Equal(400, metrics.CompletionTokens);
        Assert.Equal(2, metrics.CostsByCurrency.Count);
        Assert.Single(metrics.StageFailures);
        Assert.Single(metrics.RetryHotspots);
        await Assert.ThrowsAsync<ArgumentException>(() => sut.GetMetricsSummaryAsync(ws.Id, 0, CancellationToken.None));

        var blocked = sut.GetBlockedEgress(ws.Id, task.Id, 10);
        Assert.False(blocked.EgressEnabled);
        Assert.Single(blocked.Entries);
        Assert.Equal("evil.example", blocked.Entries[0].DestinationHost);
        Assert.Equal(443, blocked.Entries[0].Port);
    }

    [Fact]
    public void OverwatchDiagnosticsService_GetBlockedEgress_ReturnsNewestEntriesFirst()
    {
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        var entries = new[]
        {
            new EgressConnectionLogEntry("newest", t0.AddMinutes(3), "TLS", "new.example", "new.example:443", ContainerEgressConstants.ActionBlocked, 1, 1),
            new EgressConnectionLogEntry("mid", t0.AddMinutes(2), "TLS", "mid.example", "mid.example:443", ContainerEgressConstants.ActionBlocked, 1, 1),
            new EgressConnectionLogEntry("oldest", t0.AddMinutes(1), "TLS", "old.example", "old.example:443", ContainerEgressConstants.ActionBlocked, 1, 1)
        };

        var egressAudit = new Mock<IEnvoyEgressAuditService>();
        egressAudit.Setup(a => a.GetRecentEntries(It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .Returns(entries);

        var egressSettings = new Mock<IContainerEgressSettingsService>();
        egressSettings.Setup(s => s.GetConfig()).Returns(new ContainerEgressOptions { Enabled = true, Profile = EgressProfile.StrictAirGapped });

        var sut = new OverwatchDiagnosticsService(
            new TranscriptAnalysisService(),
            egressAudit.Object,
            egressSettings.Object,
            new InMemoryTaskRepository(),
            new InMemoryWorkspaceRepository(),
            new OverwatchLogDirectoryProvider(Path.Combine(_tempDir, "logs")),
            SecretRedactor.CreatePatternOnly(),
            NullLogger<OverwatchDiagnosticsService>.Instance);

        var report = sut.GetBlockedEgress(1, 1, tail: 2);
        Assert.True(report.EgressEnabled);
        Assert.Equal(["newest", "mid"], report.Entries.Select(e => e.EntryId).ToArray());
    }

    [Fact]
    public async Task OverwatchDiagnosticsService_GetLogs_StreamsBoundedTailAndIgnoresContextlessHangfireMessage()
    {
        var logsDir = Path.Combine(_tempDir, "logs-bounded");
        Directory.CreateDirectory(logsDir);
        var logFile = Path.Combine(logsDir, "nightcodeforge-20261231.log");
        await File.WriteAllLinesAsync(logFile,
        [
            "[2026-12-31 12:00:00.000 +00:00 INF] : Hangfire: false positive contextless line",
            "[2026-12-31 12:00:01.000 +00:00 INF] Hangfire.Server: entry 1",
            "[2026-12-31 12:00:02.000 +00:00 INF] Hangfire.Worker: entry 2",
            "[2026-12-31 12:00:03.000 +00:00 ERR] Hangfire.Worker: entry 3",
            "   stack frame line"
        ]);

        var sut = new OverwatchDiagnosticsService(
            new TranscriptAnalysisService(),
            Mock.Of<IEnvoyEgressAuditService>(),
            Mock.Of<IContainerEgressSettingsService>(),
            new InMemoryTaskRepository(),
            new InMemoryWorkspaceRepository(),
            new OverwatchLogDirectoryProvider(logsDir),
            SecretRedactor.CreatePatternOnly(),
            NullLogger<OverwatchDiagnosticsService>.Instance);

        var report = await sut.GetLogsAsync("hangfire", null, tail: 2, CancellationToken.None);
        Assert.Equal(3, report.TotalMatchedCount);
        Assert.Equal(2, report.Entries.Count);
        Assert.Equal("entry 2", report.Entries[0].Message);
        Assert.Contains("entry 3\n   stack frame line", report.Entries[1].Message);
    }

    [Fact]
    public async Task QueueControlService_PromoteUrgent_PropagatesStorageErrorInsteadOf404()
    {
        var storage = new Mock<JobStorage>();
        storage.Setup(s => s.GetMonitoringApi()).Throws(new InvalidOperationException("hangfire down"));

        var services = new ServiceCollection();
        services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        using var sp = services.BuildServiceProvider();

        var sut = new QueueControlService(
            storage.Object,
            Mock.Of<IBackgroundJobClient>(),
            Mock.Of<ITaskJobQueue>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IControlPlaneEventStreamService>(),
            NullLogger<QueueControlService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.PromoteUrgentAsync(1, AuditActors.Cli, CancellationToken.None));
    }

    // ---- ControlPlaneEventStreamService Tests ----

    [Fact]
    public async Task ControlPlaneEventStreamService_FiltersRedactsBackpressuresAndCleansUp()
    {
        var streamer = new FakeActivityStreamer();
        var egressAudit = new Mock<IEnvoyEgressAuditService>();
        var concurrency = new Mock<ILlmWorkerConcurrencyManager>();
        var opsControl = new Mock<IOperationsControlService>();
        var secret = "sk-ant-api03-VerySecretTestToken1234567890abcdefghij";

        using var sut = new ControlPlaneEventStreamService(
            streamer,
            egressAudit.Object,
            concurrency.Object,
            opsControl.Object,
            SecretRedactor.CreatePatternOnly(),
            NullLogger<ControlPlaneEventStreamService>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var filter = new HashSet<string> { ControlPlaneEventTypes.EgressBlocked, ControlPlaneEventTypes.ConcurrencyChanged };
        await using var sub = sut.SubscribeAsync(workspaceId: null, filter, cts.Token).GetAsyncEnumerator(cts.Token);

        // Wait briefly for subscription registration
        var waitTask = sub.MoveNextAsync().AsTask();
        Assert.Equal(1, sut.SubscriberCount);

        // Filtered-out event should not arrive
        sut.Publish(new ControlPlaneEventRecord(ControlPlaneEventTypes.QueueChanged, DateTimeOffset.UtcNow, 1, 1, "impl", "ignored"));

        // Egress event with secret should arrive redacted
        egressAudit.Raise(e => e.OnBlockedConnectionDetected += null, new EgressBlockedEvent("e1", DateTimeOffset.UtcNow, "TLS", "bad.host", "bad.host:443", "bad.host:443", $"Blocked with {secret}", 1, 2));
        Assert.True(await waitTask);
        Assert.Equal(ControlPlaneEventTypes.EgressBlocked, sub.Current.EventType);
        Assert.DoesNotContain(secret, sub.Current.Summary, StringComparison.Ordinal);

        // Concurrency changed forwarded
        concurrency.Raise(c => c.ConcurrencyChanged += null, new LlmWorkerConcurrencySnapshot(4, 4, null, 0, 0, true, false, 1, 16));
        Assert.True(await sub.MoveNextAsync());
        Assert.Equal(ControlPlaneEventTypes.ConcurrencyChanged, sub.Current.EventType);

        // Slow-subscriber bounded DropOldest: publish > capacity without blocking producer
        for (var i = 0; i < OverwatchConstants.DefaultEventChannelCapacity + 20; i++)
        {
            sut.Publish(new ControlPlaneEventRecord(ControlPlaneEventTypes.ConcurrencyChanged, DateTimeOffset.UtcNow, null, null, null, $"evt-{i}"));
        }

        // First remaining event must not be evt-0 (oldest dropped)
        Assert.True(await sub.MoveNextAsync());
        Assert.NotEqual("evt-0", sub.Current.Summary);

        // Passive disconnect cleans up subscriber
        await sub.DisposeAsync();
        Assert.Equal(0, sut.SubscriberCount);
    }
}
