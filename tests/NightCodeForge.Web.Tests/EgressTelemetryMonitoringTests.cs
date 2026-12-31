using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Telemetry;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class EgressTelemetryMonitoringTests : BunitContext
{
    [Fact]
    public void OperationsTelemetryUiService_HydratesAndDeduplicatesByEventId()
    {
        var hub = TestHubConnectionHelper.Create();
        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);

        var initial = new EgressBlockedEvent(
            EventId: "evt-1",
            Timestamp: DateTimeOffset.UtcNow,
            Protocol: "TLS",
            Sni: "malicious-domain.com",
            Destination: "198.51.100.42:443",
            DisplayTarget: "malicious-domain.com:443",
            Message: "⚠️ Blocked outbound connection from sandbox: Attempted to reach 'malicious-domain.com:443' (not in allowed whitelist).",
            WorkspaceId: 1,
            TaskId: 12);

        telemetry.RecordEgressBlocked(initial);

        using var ui = new OperationsTelemetryUiService(hub, telemetry);
        Assert.Single(ui.RecentEgressBlockedEvents);

        // Delivering same EventId again over SignalR must be deduplicated
        hub.TriggerEgressBlocked(initial);
        Assert.Single(ui.RecentEgressBlockedEvents);

        // Distinct EventId must be prepended
        var second = initial with { EventId = "evt-2", DisplayTarget = "evil.org:443", Sni = "evil.org" };
        hub.TriggerEgressBlocked(second);
        Assert.Equal(2, ui.RecentEgressBlockedEvents.Count);
        Assert.Equal("evt-2", ui.RecentEgressBlockedEvents[0].EventId);
    }

    [Fact]
    public void MonitoringPage_RendersBlockedEgressBannerAndAlertsTab()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var hub = TestHubConnectionHelper.Create();
        var telemetry = new InMemoryOperationsTelemetryService(NullLogger<InMemoryOperationsTelemetryService>.Instance);
        var ui = new OperationsTelemetryUiService(hub, telemetry);

        Services.AddSingleton(hub);
        Services.AddSingleton<IOperationsTelemetryService>(telemetry);
        Services.AddSingleton(ui);
        Services.AddSingleton(new WorkspaceStateService());
        Services.AddSingleton<ILlmGatewayService>(Mock.Of<ILlmGatewayService>());
        Services.AddSingleton(TestServices.CreateOperationsControlService());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(WorkerStateTestHelper.Create(telemetry));
        Services.AddSingleton(TestServices.CreateToastService());

        var blocked = new EgressBlockedEvent(
            EventId: "evt-mon-1",
            Timestamp: DateTimeOffset.UtcNow,
            Protocol: "TLS",
            Sni: "malicious-domain.com",
            Destination: "198.51.100.42:443",
            DisplayTarget: "malicious-domain.com:443",
            Message: "⚠️ Blocked outbound connection from sandbox: Attempted to reach 'malicious-domain.com:443' (not in allowed whitelist).",
            WorkspaceId: 2,
            TaskId: 77);
        telemetry.RecordEgressBlocked(blocked);

        var cut = Render<Monitoring>();

        Assert.Contains(blocked.Message, cut.Find("#monitoring-egress-alert-banner").TextContent);

        cut.Find("#tab-egress-alerts").Click();
        var table = cut.Find("#monitoring-egress-alerts-table");
        Assert.Contains("malicious-domain.com:443", table.TextContent);
        Assert.Contains("#77", table.TextContent);
        Assert.Contains(blocked.Message, table.TextContent);
    }

    [Fact]
    public async Task TaskExecutionInspector_AppendsWarningToTerminalOnlyForMatchingTaskId()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository([TestWorkflowFixtures.CreateStandardWorkflow()]);
        var hub = TestHubConnectionHelper.Create();
        var mockOrchestrator = new MockTaskOrchestrator();

        await taskRepo.CreateAsync(new ForgeTask
        {
            Id = 55,
            WorkspaceId = 1,
            Title = "Egress Alert Inspector Task",
            BaseBranch = "main",
            FeatureBranch = "feat/egress-55",
            Status = TaskOverallStatus.Open
        });

        Services.AddSingleton<ReviewViewedStateService>();
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<ITaskOrchestrator>(mockOrchestrator);
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<ITaskMutationService>(new TaskMutationService(
            taskRepo,
            new InMemoryWorkspaceRepository(),
            new NightCodeForge.Core.Repositories.InMemoryWorkflowRepository(),
            new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore(),
            new MockTaskMarkdownSyncService(),
            mockOrchestrator,
            new Mock<IOperationsTelemetryService>().Object,
            Mock.Of<IIdeationConversationCoordinator>(),
            NullLogger<TaskMutationService>.Instance));
        Services.AddSingleton<IWorkflowRepository>(workflowRepo);
        Services.AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        Services.AddSingleton(hub);
        Services.AddSingleton<IDevQueueService>(Mock.Of<IDevQueueService>());
        Services.AddSingleton<ITaskReviewService>(Mock.Of<ITaskReviewService>());
        Services.AddSingleton<ITaskDiffService>(Mock.Of<ITaskDiffService>());
        Services.AddSingleton<ReviewCommentStateService>();
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());

        var cut = Render<TaskExecutionInspector>(p => p.Add(x => x.TaskId, 55));

        hub.TriggerEgressBlocked(new EgressBlockedEvent(
            EventId: "other-task",
            Timestamp: DateTimeOffset.UtcNow,
            Protocol: "TLS",
            Sni: "ignored.example",
            Destination: "198.51.100.42:443",
            DisplayTarget: "ignored.example:443",
            Message: "⚠️ Blocked outbound connection from sandbox: Attempted to reach 'ignored.example:443' (not in allowed whitelist).",
            WorkspaceId: 1,
            TaskId: 99));

        hub.TriggerEgressBlocked(new EgressBlockedEvent(
            EventId: "this-task",
            Timestamp: DateTimeOffset.UtcNow,
            Protocol: "TLS",
            Sni: "malicious-domain.com",
            Destination: "198.51.100.42:443",
            DisplayTarget: "malicious-domain.com:443",
            Message: "⚠️ Blocked outbound connection from sandbox: Attempted to reach 'malicious-domain.com:443' (not in allowed whitelist).",
            WorkspaceId: 1,
            TaskId: 55));

        cut.WaitForState(() => cut.Markup.Contains("malicious-domain.com:443"));
        Assert.DoesNotContain("ignored.example:443", cut.Markup);
    }
}
