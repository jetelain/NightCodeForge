using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Ideation;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class ConversationStreamErgonomicsTests : BunitContext
{
    public ConversationStreamErgonomicsTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [Fact]
    public void ConversationStreamFilterHelper_CountsAndFiltersStageTurnsCorrectly()
    {
        var turns = new List<ConversationTurn>
        {
            new() { Id = 1, TurnIndex = 0, Role = StageTurnRole.User, Content = "Do work" },
            new() { Id = 2, TurnIndex = 1, Role = StageTurnRole.Thinking, Content = "Hmm..." },
            new() { Id = 3, TurnIndex = 2, Role = StageTurnRole.Tool, ToolName = "read_file", ToolArguments = "{}", ToolResult = "ok", IsError = false },
            new() { Id = 4, TurnIndex = 3, Role = StageTurnRole.Tool, ToolName = "bash", ToolArguments = "{}", ToolResult = "boom", IsError = true },
            new() { Id = 5, TurnIndex = 4, Role = StageTurnRole.Tool, ToolName = CanonicalToolNames.Ask, ToolArguments = "{\"questions\":[{\"prompt\":\"Q?\"}]},", ToolResult = "" },
            new() { Id = 6, TurnIndex = 5, Role = StageTurnRole.Assistant, Content = "Done", ThinkingTrace = "final check" }
        };
        var (merged, hidden) = StageConversationParser.PairToolResults(turns);

        var counts = ConversationStreamFilterHelper.CountStageTurns(turns, merged, hidden, hasLiveThinking: true, hasLiveRunningTool: true);
        // Thinking: turn 2 + turn 6 inline + live thinking = 3
        Assert.Equal(3, counts.ThinkingCount);
        // Tool: read_file + bash + live running tool (ask card excluded) = 3
        Assert.Equal(3, counts.ToolCount);
        // Error: bash = 1
        Assert.Equal(1, counts.ErrorCount);

        var state = new ConversationStreamFilterState();
        Assert.False(state.ResolveThinkingExpanded(isLiveStreaming: false));
        Assert.True(state.ResolveThinkingExpanded(isLiveStreaming: true));

        state.ToggleThinking();
        Assert.False(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[1], null, false, false, state));
        Assert.False(ConversationStreamFilterHelper.ShouldShowStageInlineThinking(true, state));
        Assert.True(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[5], null, false, false, state));

        state.ToggleThinking();
        state.ToggleTools();
        Assert.False(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[2], null, false, false, state));
        Assert.True(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[4], null, isAskCard: true, isAskError: false, state));

        Assert.False(state.ShowTools);
        state.ToggleErrorsOnly();
        // Enabling Errors Only automatically re-enables Tools so reported errors are visible.
        Assert.True(state.ShowTools);
        Assert.True(state.ErrorsOnly);
        Assert.False(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[0], null, false, false, state));
        Assert.False(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[2], null, false, false, state));
        Assert.True(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[3], null, false, false, state));
        Assert.False(ConversationStreamFilterHelper.ShouldShowStageTurn(turns[5], null, false, false, state));

        var genBefore = state.ExpandGeneration;
        state.ExpandAll();
        Assert.True(state.BulkExpandedOverride);
        Assert.True(state.ResolveThinkingExpanded(isLiveStreaming: false));
        Assert.Equal(genBefore + 1, state.ExpandGeneration);

        state.CollapseAll();
        Assert.False(state.BulkExpandedOverride);
        Assert.False(state.ResolveThinkingExpanded(isLiveStreaming: true));
        Assert.Equal(genBefore + 2, state.ExpandGeneration);
    }

    [Fact]
    public void ConversationStreamFilterHelper_TryMatchAttachment_MatchesByShaAndPaths()
    {
        var att = new TaskAttachment
        {
            Id = 42,
            WorkspaceId = 1,
            Title = "diagram.png",
            RelativePath = "001-diagram.png",
            MarkdownPath = "001-diagram.png",
            SourceRef = @"C:\shots\diagram.png",
            Sha256 = "abcdef1234567890"
        };

        // Match by SHA-256
        Assert.Equal(42, ConversationStreamFilterHelper.TryMatchAttachment(
            new ConversationHistorySerializer.SerializedImageRef("/repo/other.png", "image/png", "ABCDEF1234567890"), [att])?.Id);

        // Match by resolved virtual path
        Assert.Equal(42, ConversationStreamFilterHelper.TryMatchAttachment(
            new ConversationHistorySerializer.SerializedImageRef("/workspace/attachments/001-diagram.png", "image/png", null), [att])?.Id);

        // Match by RelativePath
        Assert.Equal(42, ConversationStreamFilterHelper.TryMatchAttachment(
            new ConversationHistorySerializer.SerializedImageRef("001-diagram.png", "image/png", null), [att])?.Id);

        // Match by SourceRef with normalized slashes
        Assert.Equal(42, ConversationStreamFilterHelper.TryMatchAttachment(
            new ConversationHistorySerializer.SerializedImageRef("C:/shots/diagram.png", "image/png", null), [att])?.Id);

        // Unmatched repository file path
        Assert.Null(ConversationStreamFilterHelper.TryMatchAttachment(
            new ConversationHistorySerializer.SerializedImageRef("docs/screenshots/home.png", "image/png", "00000000"), [att]));
    }

    [Fact]
    public void TaskInspectorPresentationHelper_ShouldShowOpenInReviewCta_EnforcesPredicate()
    {
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(null));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 1, Status = TaskOverallStatus.Ready, CurrentStageId = StandardStageIds.Triage }));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 2, Status = TaskOverallStatus.Triage }));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 3, Status = TaskOverallStatus.Open, HasExecutionRun = true }));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 4, Status = TaskOverallStatus.Failed, HasExecutionRun = true }));
        Assert.False(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 5, Status = TaskOverallStatus.Closed }));

        Assert.True(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 6, Status = TaskOverallStatus.Ready }));
        Assert.True(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 7, Status = TaskOverallStatus.Closed, HasExecutionRun = true }));
        Assert.True(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 8, Status = TaskOverallStatus.Closed, SquashCommitSha = "abc123" }));
        Assert.True(TaskInspectorPresentationHelper.ShouldShowOpenInReviewCta(new ForgeTask { Id = 9, Status = TaskOverallStatus.Closed, FeatureBranch = "feature/task-9" }));

        var path = TaskInspectorPresentationHelper.BuildReviewRoomPath(new ForgeTask { Id = 42, WorkspaceId = 7 });
        Assert.Equal("/w/7/review/42", path);
    }

    [Fact]
    public void MarkdownHelper_PreservesXssInvariantsAndFencedCodeLanguageClass()
    {
        var html = MarkdownHelper.ToHtml(
            """
            <script>alert('xss')</script>
            <img src=x onerror=alert(1)>
            [bad](javascript:alert(1))
            [attr](https://example.com){onclick=alert(1)}

            ```csharp
            var x = "<script>";
            ```
            """);

        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        // GenericAttributesExtension is disabled: `{onclick=...}` stays plain text outside the <a> element.
        Assert.Contains("<a href=\"https://example.com\">attr</a>{onclick=alert(1)}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<a onclick=", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("language-csharp", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void StageConversationViewer_HistoricalThinkingDefaultsCollapsed_LiveThinkingExpanded_AndToolbarWorks()
    {
        Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());

        var conv = new Conversation
        {
            Id = 1,
            TaskId = 20,
            StageId = StandardStageIds.Implementation,
            Status = StageExecutionStatus.Running,
            StartedAt = DateTime.UtcNow,
            Turns =
            [
                new ConversationTurn { Id = 1, TurnIndex = 0, Role = StageTurnRole.User, Content = "Run check" },
                new ConversationTurn { Id = 2, TurnIndex = 1, Role = StageTurnRole.Thinking, Content = "Historical thought" },
                new ConversationTurn { Id = 3, TurnIndex = 2, Role = StageTurnRole.Tool, ToolName = "read_file", ToolArguments = "{\"path\":\"a.cs\"}", ToolResult = "ok", IsError = false },
                new ConversationTurn { Id = 4, TurnIndex = 3, Role = StageTurnRole.Tool, ToolName = "bash", ToolArguments = "{\"command\":\"fail\"}", ToolResult = "exit 1", IsError = true },
                new ConversationTurn { Id = 5, TurnIndex = 4, Role = StageTurnRole.Assistant, Content = "Summary done", ThinkingTrace = "Inline trace" }
            ]
        };

        var cut = Render<StageConversationViewer>(p => p
            .Add(x => x.Conversation, conv)
            .Add(x => x.IsActiveStage, true)
            .Add(x => x.LiveStreamingThinking, "Active streaming thought"));

        // Historical thinking collapsed by default
        Assert.False(cut.Find(".turn-thinking details.think-trace").HasAttribute("open"));
        Assert.False(cut.Find(".turn-assistant details.think-trace").HasAttribute("open"));
        // Live streaming thinking expanded by default
        Assert.True(cut.Find(".turn-live-thinking details.think-trace").HasAttribute("open"));

        // Toolbar counts: Thinking (3 = historical + inline + live), Tools (2), Errors (1)
        Assert.Contains("(3)", cut.Find("[data-testid='stream-toggle-thinking']").TextContent);
        Assert.Contains("(2)", cut.Find("[data-testid='stream-toggle-tools']").TextContent);
        Assert.Contains("(1)", cut.Find("[data-testid='stream-toggle-errors']").TextContent);

        // Expand All expands all thinking and tool cards
        cut.Find("[data-testid='stream-expand-all']").Click();
        Assert.True(cut.Find(".turn-thinking details.think-trace").HasAttribute("open"));
        Assert.True(cut.Find(".turn-assistant details.think-trace").HasAttribute("open"));
        Assert.All(cut.FindAll("details.tool-trace"), d => Assert.True(d.HasAttribute("open")));

        // Collapse All collapses everything (including live thinking and errored tool card)
        cut.Find("[data-testid='stream-collapse-all']").Click();
        Assert.False(cut.Find(".turn-thinking details.think-trace").HasAttribute("open"));
        Assert.False(cut.Find(".turn-live-thinking details.think-trace").HasAttribute("open"));
        Assert.All(cut.FindAll("details.tool-trace"), d => Assert.False(d.HasAttribute("open")));

        // Toggle Thinking hides reasoning traces
        cut.Find("[data-testid='stream-toggle-thinking']").Click();
        Assert.Empty(cut.FindAll(".turn-thinking"));
        Assert.Empty(cut.FindAll(".turn-live-thinking"));
        Assert.Empty(cut.FindAll(".turn-assistant details.think-trace"));

        // Toggle Tools hides tool cards
        cut.Find("[data-testid='stream-toggle-tools']").Click();
        Assert.Empty(cut.FindAll(".turn-tool"));

        // Turning on Errors Only while Tools is off automatically re-enables Tools and shows only the errored bash card
        cut.Find("[data-testid='stream-toggle-errors']").Click();
        Assert.Single(cut.FindAll(".turn-tool"));
        Assert.Empty(cut.FindAll(".turn-user"));
        Assert.Empty(cut.FindAll(".turn-assistant"));
        Assert.NotNull(cut.Find("[data-testid='stream-errors-indicator']"));

        // Explicitly disabling Tools while Errors Only is active reports an accurate empty-filter message
        cut.Find("[data-testid='stream-toggle-tools']").Click();
        Assert.Contains("Tools filter is off", cut.Find("[data-testid='scv-filter-empty']").TextContent);
        cut.Find("[data-testid='stream-toggle-tools']").Click();

        // Jump to Latest invokes JS helper
        cut.Find("[data-testid='stream-jump-latest']").Click();
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.jumpToElementOrBottom");
    }

    [Fact]
    public void StageConversationViewer_VisualChip_OpensDrawerWhenMatched_AndLightboxWhenUnmatched()
    {
        var matchedAtt = new TaskAttachment
        {
            Id = 77,
            WorkspaceId = 3,
            Title = "bug.png",
            RelativePath = "001-bug.png",
            ContentKind = TaskAttachmentContentKind.Image,
            MediaType = "image/png",
            WidthPx = 800,
            HeightPx = 600,
            Sha256 = "matchsha1234"
        };

        var attachmentUiMock = new Mock<IAttachmentUiService>();
        attachmentUiMock.Setup(s => s.LoadWorkspaceAttachmentsAsync(3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([matchedAtt]);
        attachmentUiMock.Setup(s => s.LoadPreviewAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AttachmentPreviewModel
            {
                Attachment = matchedAtt,
                IsTargetReachable = true
            });

        Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        Services.AddSingleton(attachmentUiMock.Object);
        Services.AddSingleton(TestServices.CreateToastService());

        var meta = ConversationHistorySerializer.BuildVisualTurnMetadataJson(
            [
                new ConversationHistorySerializer.SerializedImageRef("/workspace/attachments/001-bug.png", "image/png", "matchsha1234", 800, 600, "call_1"),
                new ConversationHistorySerializer.SerializedImageRef("docs/repo-shot.png", "image/png", "unmatchedsha", 1024, 768, "call_2")
            ],
            isInjectedVisual: true,
            callId: "call_1");

        var conv = new Conversation
        {
            Id = 5,
            StageId = StandardStageIds.Implementation,
            StartedAt = DateTime.UtcNow,
            Turns =
            [
                new ConversationTurn { Id = 1, TurnIndex = 0, Role = StageTurnRole.User, Content = "Visual", MetadataJson = meta, Timestamp = DateTime.UtcNow }
            ]
        };

        var cut = Render<StageConversationViewer>(p => p
            .Add(x => x.Conversation, conv)
            .Add(x => x.Task, new ForgeTask { Id = 10, WorkspaceId = 3 }));

        var chips = cut.FindAll("[data-testid='visual-image-ref-chip']");
        Assert.Equal(2, chips.Count);

        // Matched chip opens AttachmentPreviewDrawer
        chips[0].Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<AttachmentPreviewDrawer>()));

        // Re-query after re-render; unmatched chip opens inline lightbox modal with structured metadata & Escape closes it
        cut.FindAll("[data-testid='visual-image-ref-chip']")[1].Click();
        var lightbox = cut.Find("[data-testid='visual-image-lightbox']");
        Assert.Contains("docs/repo-shot.png", lightbox.TextContent);
        Assert.Contains("1024×768 px", lightbox.TextContent);
        Assert.Contains("image/png", lightbox.TextContent);
        Assert.Contains("unmatchedsha", lightbox.TextContent);

        lightbox.KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll("[data-testid='visual-image-lightbox']"));

        // Switching to a different conversation closes any open lightbox/preview modal
        cut.FindAll("[data-testid='visual-image-ref-chip']")[1].Click();
        Assert.Single(cut.FindAll("[data-testid='visual-image-lightbox']"));
        cut.Render(p => p.Add(x => x.Conversation, new Conversation
        {
            Id = 6,
            StageId = StandardStageIds.Implementation,
            StartedAt = DateTime.UtcNow,
            Turns = []
        }));
        Assert.Empty(cut.FindAll("[data-testid='visual-image-lightbox']"));
        Assert.Empty(cut.FindComponents<AttachmentPreviewDrawer>());
    }

    [Fact]
    public async Task Ideation_VisualChipsClickableInHistoricalAndLiveMessages_AndToolbarFiltersWork()
    {
        var workspaceState = new WorkspaceStateService();
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        var attachRepo = new InMemoryTaskAttachmentRepository(taskRepo);

        var ws = await workspaceRepo.CreateAsync(new Workspace { Id = 30, Name = "IdeationWS", RepositoryPath = "/repo" });
        workspaceState.SetActiveWorkspace(ws);

        var coordinator = new MockIdeationConversationCoordinator(taskRepo);
        var attachmentUiMock = new Mock<IAttachmentUiService>();
        attachmentUiMock.Setup(a => a.LoadWorkspaceAttachmentsAsync(ws.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TaskAttachment>());
        attachmentUiMock.Setup(a => a.EvaluateIdeationVisionAsync(ws.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VisionCapabilityStatus(true, "qwen3-vl:8b", false, null));

        var session = TestServices.CreateIdeationSessionState(
            coordinator: coordinator,
            taskRepository: taskRepo,
            workflowRepository: workflowRepo,
            attachmentRepository: attachRepo,
            attachmentUiService: attachmentUiMock.Object);

        Services.AddSingleton(workspaceState);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<IWorkflowRepository>(workflowRepo);
        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<ITaskAttachmentRepository>(attachRepo);
        Services.AddSingleton<IIdeationConversationCoordinator>(coordinator);
        Services.AddSingleton(session);
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);

        var cut = Render<Ideation>();
        await cut.InvokeAsync(() =>
        {
            session.AddMessage(new ChatMessage(
                "assistant",
                string.Empty,
                Parts:
                [
                    new ThinkingContentPart("historical ideation thought"),
                    new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "read_file", Arguments = "{}", Result = "ok", IsCompleted = true }),
                    new VisualInspectionContentPart(
                        [new ConversationHistorySerializer.SerializedImageRef("docs/hist.png", "image/png", "histsha", 640, 480, "c1")])
                ]));
        });

        Assert.NotNull(cut.Find("[data-testid='conversation-stream-toolbar']"));
        Assert.Contains("(1)", cut.Find("[data-testid='stream-toggle-thinking']").TextContent);
        Assert.Contains("(1)", cut.Find("[data-testid='stream-toggle-tools']").TextContent);
        // Ideation hides Errors Only when count == 0 and removes Jump to Latest button
        Assert.Empty(cut.FindAll("[data-testid='stream-toggle-errors']"));
        Assert.Empty(cut.FindAll("[data-testid='stream-jump-latest']"));
        // Merged expand/collapse toggle flips state cleanly
        cut.Find("[data-testid='stream-expand-all']").Click();
        Assert.NotNull(cut.Find("[data-testid='stream-collapse-all']"));
        cut.Find("[data-testid='stream-collapse-all']").Click();
        Assert.NotNull(cut.Find("[data-testid='stream-expand-all']"));

        // Historical visual chip opens lightbox
        cut.Find("[data-testid='visual-image-ref-chip']").Click();
        Assert.Contains("docs/hist.png", cut.Find("[data-testid='visual-image-lightbox']").TextContent);
        cut.Find("[data-testid='lightbox-close-btn']").Click();
        Assert.Empty(cut.FindAll("[data-testid='visual-image-lightbox']"));

        // Live-streaming visual chip is also clickable and opens lightbox
        await cut.InvokeAsync(() =>
        {
            typeof(IdeationSessionState)
                .GetProperty(nameof(IdeationSessionState.IsGenerating))!
                .SetValue(session, true);
            session.CurrentParts.Add(new VisualInspectionContentPart(
                [new ConversationHistorySerializer.SerializedImageRef("docs/live.png", "image/png", "livesha", 1280, 720, "c2")]));
            typeof(IdeationSessionState)
                .GetMethod("NotifyChange", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
                .Invoke(session, null);
        });
        cut.Render();
        var allChips = cut.FindAll("[data-testid='visual-image-ref-chip']");
        Assert.Equal(2, allChips.Count);
        allChips[1].Click();
        Assert.Contains("docs/live.png", cut.Find("[data-testid='visual-image-lightbox']").TextContent);
        cut.Find("[data-testid='lightbox-close-btn']").Click();

        // Adding an errored tool call reveals the Errors Only toggle and filters cleanly
        await cut.InvokeAsync(() =>
        {
            session.AddMessage(new ChatMessage(
                "assistant",
                string.Empty,
                Parts:
                [
                    new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "bash", Arguments = "{}", Result = "boom", IsError = true, IsCompleted = true })
                ]));
        });
        cut.Render();
        cut.Find("[data-testid='stream-toggle-errors']").Click();
        Assert.NotNull(cut.Find("[data-testid='stream-errors-indicator']"));
        Assert.Contains("1 error", cut.Find("[data-testid='stream-errors-indicator']").TextContent);
    }

    [Fact]
    public async Task TaskExecutionInspector_OpenInReviewCta_RespectsStatusAndWorkspacePrefix()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository([TestWorkflowFixtures.CreateStandardWorkflow()]);
        var reviewServiceMock = new Mock<ITaskReviewService>();
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton<ITaskMutationService>(new TaskMutationService(
            taskRepo,
            new InMemoryWorkspaceRepository(),
            new NightCodeForge.Core.Repositories.InMemoryWorkflowRepository(),
            new NightCodeForge.Core.Dependencies.InMemoryTaskDependencyStore(),
            new MockTaskMarkdownSyncService(),
            new MockTaskOrchestrator(),
            Mock.Of<IOperationsTelemetryService>(),
            Mock.Of<IIdeationConversationCoordinator>(),
            NullLogger<TaskMutationService>.Instance));
        Services.AddSingleton<IWorkflowRepository>(workflowRepo);
        Services.AddSingleton<IWorkspaceRepository>(new InMemoryWorkspaceRepository());
        Services.AddSingleton(TestHubConnectionHelper.Create());
        Services.AddSingleton(Mock.Of<IDevQueueService>());
        Services.AddSingleton(reviewServiceMock.Object);
        Services.AddSingleton<ITaskDiffService>(new TaskDiffService(reviewServiceMock.Object));
        Services.AddSingleton<ReviewCommentStateService>();
        Services.AddSingleton<ITaskHistoryDiffService, TaskHistoryDiffService>();
        Services.AddSingleton<ISyntaxHighlightingService>(new SimpleSyntaxHighlighter());

        var readyTask = new ForgeTask { Id = 201, WorkspaceId = 9, Title = "Ready Task", Status = TaskOverallStatus.Ready };
        var closedWithSha = new ForgeTask { Id = 202, WorkspaceId = 9, Title = "Closed With Sha", Status = TaskOverallStatus.Closed, SquashCommitSha = "deadbeef1234" };
        var closedNoProv = new ForgeTask { Id = 203, WorkspaceId = 9, Title = "Closed No Prov", Status = TaskOverallStatus.Closed };
        var triageTask = new ForgeTask { Id = 204, WorkspaceId = 9, Title = "Triage Task", Status = TaskOverallStatus.Triage };
        await taskRepo.CreateAsync(readyTask);
        await taskRepo.CreateAsync(closedWithSha);
        await taskRepo.CreateAsync(closedNoProv);
        await taskRepo.CreateAsync(triageTask);
        // InMemoryTaskRepository.CreateAsync populates FeatureBranch by default; clear it to simulate a closed task with no provenance.
        var storedClosedNoProv = await taskRepo.GetByIdAsync(203);
        Assert.NotNull(storedClosedNoProv);
        storedClosedNoProv.FeatureBranch = string.Empty;
        storedClosedNoProv.HasExecutionRun = false;
        storedClosedNoProv.SquashCommitSha = null;

        var cutReady = Render<TaskExecutionInspector>(p => p.Add(x => x.TaskId, 201));
        var readyCta = cutReady.Find("[data-testid='inspector-open-review-btn']");
        Assert.Equal("/w/9/review/201", readyCta.GetAttribute("href"));

        var cutClosedProv = Render<TaskExecutionInspector>(p => p.Add(x => x.TaskId, 202));
        Assert.Equal("/w/9/review/202", cutClosedProv.Find("[data-testid='inspector-open-review-btn']").GetAttribute("href"));

        var cutClosedNoProv = Render<TaskExecutionInspector>(p => p.Add(x => x.TaskId, 203));
        Assert.Empty(cutClosedNoProv.FindAll("[data-testid='inspector-open-review-btn']"));

        var cutTriage = Render<TaskExecutionInspector>(p => p.Add(x => x.TaskId, 204));
        Assert.Empty(cutTriage.FindAll("[data-testid='inspector-open-review-btn']"));
    }

    [Fact]
    public void TaskInspector_UsesColocatedScopedCss_WithZeroInlineStyleAttributes()
    {
        var webRoot = WebProjectTestHelper.FindWebProjectRoot();
        var razorPath = Path.Combine(webRoot, "Components", "Pages", "TaskInspector.razor");
        var cssPath = Path.Combine(webRoot, "Components", "Pages", "TaskInspector.razor.css");

        Assert.True(File.Exists(cssPath), "Expected colocated TaskInspector.razor.css");
        var razorContent = File.ReadAllText(razorPath);
        Assert.DoesNotContain("style=\"", razorContent, StringComparison.OrdinalIgnoreCase);
    }
}
