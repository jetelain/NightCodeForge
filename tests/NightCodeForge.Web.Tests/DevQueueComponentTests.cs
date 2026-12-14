using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Web.Components.DevQueue;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class DevQueueComponentTests : BunitContext
{
    private readonly MockDevQueueService _queueService;
    private readonly ToastService _toastService;

    public DevQueueComponentTests()
    {
        _queueService = new MockDevQueueService();
        _toastService = TestServices.CreateToastService();

        Services.AddSingleton<IDevQueueService>(_queueService);
        Services.AddSingleton(new WorkspaceStateService());
        Services.AddSingleton(WorkerStateTestHelper.Create(new Moq.Mock<IOperationsTelemetryService>().Object));
        Services.AddSingleton(_toastService);
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IBackgroundTaskRunner>(new BackgroundTaskRunner(Microsoft.Extensions.Logging.Abstractions.NullLogger<BackgroundTaskRunner>.Instance));
        Services.AddSingleton<Microsoft.Extensions.Logging.ILogger<DevQueue>>(Microsoft.Extensions.Logging.Abstractions.NullLogger<DevQueue>.Instance);
    }

    [Fact]
    public void DevQueuePage_RendersHeader_AndHangfireDashboardLink()
    {
        var cut = Render<DevQueue>();

        Assert.Contains("Dev-Queue &amp; Concurrency Operations", cut.Markup);
        var hangfireLink = cut.Find("#open-hangfire-link");
        Assert.NotNull(hangfireLink);
        Assert.Equal("/hangfire", hangfireLink.GetAttribute("href"));
        Assert.Equal("_blank", hangfireLink.GetAttribute("target"));
    }

    [Fact]
    public void DevQueuePage_RendersQueueMetricCards_WithCorrectCounts()
    {
        _queueService.Snapshot = new DevQueueSnapshot(
            UrgentJobs: new List<QueuedJobItem>
            {
                new("u-1", "llm-urgent", 101, "Urgent Task 1", "Stage1", DateTime.UtcNow, "Urgent"),
                new("u-2", "llm-urgent", 102, "Urgent Task 2", "Stage2", DateTime.UtcNow, "Urgent")
            },
            InferenceJobs: new List<QueuedJobItem>
            {
                new("i-1", "llm-inference", 201, "Inference Task 1", "Stage3", DateTime.UtcNow, "Queued"),
                new("i-2", "llm-inference", 202, "Inference Task 2", "Stage3", DateTime.UtcNow, "Queued"),
                new("i-3", "llm-inference", 203, "Inference Task 3", "Stage3", DateTime.UtcNow, "Queued")
            },
            UtilityJobs: new List<QueuedJobItem>
            {
                new("d-1", "default", 0, "Git Fetch", "Utility", DateTime.UtcNow, "Queued")
            },
            ProcessingJobs: new List<QueuedJobItem>(),
            FailedJobs: new List<QueuedJobItem>(),
            ActiveLocks: new List<ActiveLockSnapshot>());

        var cut = Render<DevQueue>();

        Assert.Contains("llm-urgent (Priority 1)", cut.Markup);
        Assert.Contains("llm-inference (Legacy)", cut.Markup);
        Assert.Contains("default (Utility)", cut.Markup);

        Assert.Contains("Worker: 1", cut.Markup);
        Assert.Contains("Workers: 4", cut.Markup);

        // Counts
        Assert.Contains(">2<", cut.Markup);
        Assert.Contains(">3<", cut.Markup);
        Assert.Contains(">1<", cut.Markup);
    }

    [Fact]
    public void DevQueuePage_RendersActiveLocks_AndAllowsEmergencyRelease()
    {
        _queueService.Snapshot = new DevQueueSnapshot(
            UrgentJobs: new List<QueuedJobItem>(),
            InferenceJobs: new List<QueuedJobItem>(),
            UtilityJobs: new List<QueuedJobItem>(),
            ProcessingJobs: new List<QueuedJobItem>(),
            FailedJobs: new List<QueuedJobItem>(),
            ActiveLocks: new List<ActiveLockSnapshot>
            {
                new(WorkspaceId: 42, TaskId: 105, LockType: "TaskExclusive", AcquiredAt: DateTime.UtcNow.AddMinutes(-3), DurationHeld: TimeSpan.FromMinutes(3))
            });

        var cut = Render<DevQueue>();

        Assert.Contains("Workspace #42", cut.Markup);
        Assert.Contains("ForgeTask #105", cut.Markup);
        Assert.Contains("TaskExclusive", cut.Markup);

        var releaseBtn = cut.Find("#emergency-release-btn-42");
        Assert.NotNull(releaseBtn);
        releaseBtn.Click();

        Assert.Equal(42, _queueService.LastReleasedWorkspaceId);
        Assert.Equal(105, _queueService.LastReleasedTaskId);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Lock Released");
    }

    [Fact]
    public void DevQueuePage_RendersSequentialTable_AndAllowsPrioritizing()
    {
        _queueService.Snapshot = new DevQueueSnapshot(
            UrgentJobs: new List<QueuedJobItem>
            {
                new("u-1", "llm-urgent", 101, "Clarification Fix", "Stage 1", DateTime.UtcNow, "Urgent")
            },
            InferenceJobs: new List<QueuedJobItem>
            {
                new("i-1", "llm-inference", 201, "Implement Auth Feature", "Stage 3", DateTime.UtcNow, "Queued")
            },
            UtilityJobs: new List<QueuedJobItem>(),
            ProcessingJobs: new List<QueuedJobItem>(),
            FailedJobs: new List<QueuedJobItem>(),
            ActiveLocks: new List<ActiveLockSnapshot>());

        var cut = Render<DevQueue>();

        Assert.Contains("URGENT", cut.Markup);
        Assert.Contains("NORMAL", cut.Markup);
        Assert.Contains("Clarification Fix", cut.Markup);
        Assert.Contains("Implement Auth Feature", cut.Markup);

        var prioritizeBtn = cut.Find("#prioritize-btn-i-1");
        Assert.NotNull(prioritizeBtn);
        prioritizeBtn.Click();

        Assert.Equal("i-1", _queueService.LastPromotedJobId);
        Assert.Equal(201, _queueService.LastPromotedTaskId);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Prioritized");
    }

    [Fact]
    public void DevQueuePage_SortByPriority_CallsServiceAndShowsToast()
    {
        var cut = Render<DevQueue>();

        var sortBtn = cut.Find("#sort-priority-btn");
        Assert.NotNull(sortBtn);
        sortBtn.Click();

        Assert.Equal(1, _queueService.ReorderCallsCount);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Queue Reordered");
    }

    [Fact]
    public void DevQueuePage_AllowsCancellingJob()
    {
        _queueService.Snapshot = new DevQueueSnapshot(
            UrgentJobs: new List<QueuedJobItem>
            {
                new("u-10", "llm-urgent", 999, "Task to Cancel", "Stage 2", DateTime.UtcNow, "Urgent")
            },
            InferenceJobs: new List<QueuedJobItem>(),
            UtilityJobs: new List<QueuedJobItem>(),
            ProcessingJobs: new List<QueuedJobItem>(),
            FailedJobs: new List<QueuedJobItem>(),
            ActiveLocks: new List<ActiveLockSnapshot>());

        var cut = Render<DevQueue>();

        var cancelBtn = cut.Find("#cancel-btn-u-10");
        Assert.NotNull(cancelBtn);
        cancelBtn.Click();

        Assert.Equal("u-10", _queueService.LastCancelledJobId);
        Assert.Equal(999, _queueService.LastCancelledTaskId);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Job Cancelled");
    }

    [Fact]
    public void DevQueuePage_RendersFailedJobs_AndAllowsRequeue()
    {
        _queueService.Snapshot = new DevQueueSnapshot(
            UrgentJobs: new List<QueuedJobItem>(),
            InferenceJobs: new List<QueuedJobItem>(),
            UtilityJobs: new List<QueuedJobItem>(),
            ProcessingJobs: new List<QueuedJobItem>(),
            FailedJobs: new List<QueuedJobItem>
            {
                new("failed-1", "failed", 333, "Failed LLM Reasoning", "Implementation", DateTime.UtcNow, "Failed")
            },
            ActiveLocks: new List<ActiveLockSnapshot>());

        var cut = Render<DevQueue>();

        Assert.Contains("Failed Background Jobs", cut.Markup);
        Assert.Contains("Failed LLM Reasoning", cut.Markup);

        var requeueBtn = cut.Find("#requeue-btn-failed-1");
        Assert.NotNull(requeueBtn);
        requeueBtn.Click();

        Assert.Equal("failed-1", _queueService.LastRequeuedJobId);
        Assert.Equal(333, _queueService.LastRequeuedTaskId);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Job Requeued");
    }

    [Fact]
    public void ActiveLocksGrid_RendersEmptyMessage_WhenNoLocksHeld()
    {
        var cut = Render<ActiveLocksGrid>(p => p.Add(x => x.Locks, Array.Empty<ActiveLockSnapshot>()));

        Assert.Contains("No active locks held", cut.Markup);
        Assert.Empty(cut.FindAll("#active-locks-table"));
    }

    [Fact]
    public void DevQueueTable_RendersEmptyMessage_WhenNoJobsQueued()
    {
        var cut = Render<DevQueueTable>(p => p.Add(x => x.Jobs, Array.Empty<QueuedJobItem>()));

        Assert.Contains("No pending tasks in GPU queue", cut.Markup);
        Assert.Empty(cut.FindAll("#sequential-queue-table"));
    }

    [Fact]
    public void DevQueueTable_WhenCriticalOrUrgentJob_RendersUrgentBadge_AndHidesPromoteButton()
    {
        var jobs = new List<QueuedJobItem>
        {
            new("job-urgent", "llm-urgent", 101, "Urgent Task", "Impl", DateTime.UtcNow, "Queued", TaskPriority.Critical),
            new("job-inference", "llm-inference", 102, "Standard Task", "Review", DateTime.UtcNow, "Queued", TaskPriority.Normal)
        };

        var cut = Render<DevQueueTable>(p => p.Add(x => x.Jobs, jobs));

        // Urgent job has P1 (URGENT) badge and NO promote button
        Assert.Contains("🚨 P1 (URGENT)", cut.Markup);
        Assert.Empty(cut.FindAll("#prioritize-btn-job-urgent"));

        // Standard inference job has P3 (NORMAL) badge and HAS promote button
        Assert.Contains("P3 (NORMAL)", cut.Markup);
        Assert.NotEmpty(cut.FindAll("#prioritize-btn-job-inference"));
    }

    [Fact]
    public async Task DevQueuePage_WhenRefreshThrowsException_DoesNotCrashAndShowsToast()
    {
        _queueService.ShouldThrowOnGetSnapshot = true;
        var cut = Render<DevQueue>();

        await cut.Instance.RefreshQueueStateAsync();

        Assert.Contains("Dev-Queue &amp; Concurrency Operations", cut.Markup);
        Assert.Contains(_toastService.Toasts, t => t.Title == "Refresh Failed");
    }

    [Fact]
    public void DevQueueStyles_AreDefinedInLayeredAndScopedCss()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var componentsCssPath = Path.Combine(webRoot, "wwwroot", "css", "components.css");
        var devQueueScopedCssPath = Path.Combine(webRoot, "Components", "Pages", "DevQueue.razor.css");
        Assert.True(File.Exists(componentsCssPath), $"Missing components.css at {componentsCssPath}");
        Assert.True(File.Exists(devQueueScopedCssPath), $"Missing scoped DevQueue.razor.css at {devQueueScopedCssPath}");

        var componentsCss = File.ReadAllText(componentsCssPath);
        var devQueueScopedCss = File.ReadAllText(devQueueScopedCssPath);

        Assert.True(
            WebProjectTestHelper.ContainsCssSelector(devQueueScopedCss, ".devqueue-metrics-grid"),
            "Expected CSS selector '.devqueue-metrics-grid' to be defined in DevQueue.razor.css");

        string[] sharedSelectors =
        [
            ".table-responsive",
            ".table",
            ".table-dark",
            ".table-hover",
            ".responsive-card-table tbody td",
            ".badge",
            ".alert-warning",
            ".fs-1",
            ".text-center",
            ".text-end",
            ".ms-2",
            ".me-2",
            ".forge-btn-outline-warning",
            ".forge-btn-outline-danger"
        ];

        foreach (var selector in sharedSelectors)
        {
            Assert.True(
                WebProjectTestHelper.ContainsCssSelector(componentsCss, selector),
                $"Expected CSS selector '{selector}' to be defined in components.css");
        }
    }

    [Fact]
    public void DevQueueTable_HidesPromoteForProcessingQueue_AndNormalizesUnspecifiedUtcTimestamp()
    {
        var unspecifiedUtc = DateTime.SpecifyKind(DateTime.UtcNow.AddMinutes(-5), DateTimeKind.Unspecified);
        var expectedLocal = QueuedJobItem.FormatLocalTime(unspecifiedUtc);

        var jobs = new List<QueuedJobItem>
        {
            new("proc-1", QueuedJobItem.ProcessingQueueName, 101, "Active Processing", "implementation", unspecifiedUtc, "Running", TaskPriority.Normal)
        };

        var cut = Render<DevQueueTable>(p => p.Add(x => x.Jobs, jobs));

        Assert.Empty(cut.FindAll("#prioritize-btn-proc-1"));
        Assert.Contains(expectedLocal, cut.Markup);
        Assert.Contains("5m", cut.Markup);
    }

    [Fact]
    public void FailedJobsTable_NormalizesUnspecifiedUtcTimestampToLocalTime()
    {
        var unspecifiedUtc = new DateTime(2026, 11, 30, 14, 15, 30, DateTimeKind.Unspecified);
        var expectedLocal = DateTime.SpecifyKind(unspecifiedUtc, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        var jobs = new List<QueuedJobItem>
        {
            new("fail-1", "failed", 202, "Failed Task", "post-gates", unspecifiedUtc, "Failed", TaskPriority.High)
        };

        var cut = Render<FailedJobsTable>(p => p.Add(x => x.FailedJobs, jobs));

        Assert.Equal(expectedLocal, cut.Find("td[data-label='Failed At']").TextContent.Trim());
    }

    [Fact]
    public void DevQueuePage_BindsGpuWorkerCountAndBadgesToWorkerStateService_AndUpdatesOnChange()
    {
        var workerState = Services.GetRequiredService<WorkerStateService>();
        var cut = Render<DevQueue>();

        Assert.Contains("WorkerCount = 1", cut.Markup);
        Assert.Contains("sequential GPU inference queue", cut.Markup);
        Assert.Contains("Worker: 1", cut.Markup);
        Assert.Contains("Workers: 4", cut.Markup);

        workerState.SetConfiguredWorkerCountOverride(3);

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("WorkerCount = 3", cut.Markup);
            Assert.Contains("concurrent GPU inference queue", cut.Markup);
            Assert.Contains("Workers: 3", cut.Markup);
            Assert.Contains("Workers: 4", cut.Markup);
            Assert.DoesNotContain("Worker: 1", cut.Markup);
        });
    }

    [Fact]
    public void DevQueuePage_AfterDisposal_IgnoresWorkerStateChangesSafely()
    {
        var workerState = Services.GetRequiredService<WorkerStateService>();
        var cut = Render<DevQueue>();

        cut.Instance.Dispose();

        var ex = Record.Exception(() => workerState.SetConfiguredWorkerCountOverride(2));
        Assert.Null(ex);
    }
}
