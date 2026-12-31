using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class Step1269IdeationStreamlinedLayoutTests : BunitContext
{
    public Step1269IdeationStreamlinedLayoutTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    // -------------------------------------------------------------------------
    // TaskPriorityPresentationHelper Unit Tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(TaskPriority.Critical, "P1 · Critical")]
    [InlineData(TaskPriority.High, "P2 · High")]
    [InlineData(TaskPriority.Normal, "P3 · Normal")]
    [InlineData(TaskPriority.Low, "P4 · Low")]
    [InlineData(TaskPriority.Trivial, "P5 · Trivial")]
    public void TaskPriorityPresentationHelper_ReturnsCompactLabels(int priority, string expected)
    {
        Assert.Equal(expected, TaskPriorityPresentationHelper.GetCompactLabel(priority));
    }

    [Fact]
    public void TaskPriorityPresentationHelper_FormatsCollapsedBadgeAndTruncatesTitle()
    {
        Assert.Equal("Queued #12", TaskPriorityPresentationHelper.FormatCollapsedProposalBadgeLabel(isApprovedState: true, 12));
        Assert.Equal("Saved #7", TaskPriorityPresentationHelper.FormatCollapsedProposalBadgeLabel(isApprovedState: false, 7));
        Assert.Equal("Saved", TaskPriorityPresentationHelper.FormatCollapsedProposalBadgeLabel(isApprovedState: false, null));

        Assert.Equal("Untitled Proposal", TaskPriorityPresentationHelper.FormatCollapsedProposalTitle("  "));
        var longTitle = new string('A', 120);
        var formatted = TaskPriorityPresentationHelper.FormatCollapsedProposalTitle(longTitle);
        Assert.EndsWith("…", formatted);
        Assert.True(formatted.Length <= TaskPriorityPresentationHelper.DefaultCollapsedTitleMaxLength);
    }

    // -------------------------------------------------------------------------
    // IdeationActivityGroupHelper Unit Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void IdeationActivityGroupHelper_GroupsConsecutiveExplorationParts_AndExcludesBacklogMutations()
    {
        var filterState = new ConversationStreamFilterState();
        var parts = new List<ChatContentPart>
        {
            new ThinkingContentPart("Inspecting files"),
            new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "read_file", Arguments = "{}", Result = "ok", DurationMs = 400, IsCompleted = true }),
            new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "bash", Arguments = "{}", Result = "ok", DurationMs = 1000, IsCompleted = true }),
            new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "edit_task", Arguments = "{\"task_id\":1}", Result = "updated", DurationMs = 50, IsCompleted = true }),
            new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "read_file", Arguments = "{}", Result = "ok", DurationMs = 120, IsCompleted = true }),
            new TextContentPart("Final summary")
        };

        var segments = IdeationActivityGroupHelper.GroupParts(parts, filterState, isLiveStreaming: false);
        Assert.Equal(4, segments.Count);

        // First 3 exploration items folded together
        Assert.True(segments[0].IsActivityGroup);
        Assert.Equal(3, segments[0].Entries.Count);
        Assert.Equal(2, segments[0].ToolCallCount);
        Assert.Equal(1, segments[0].ReasoningTraceCount);
        Assert.Equal(1400, segments[0].TotalDurationMs);
        Assert.Equal("Explored codebase — 2 tool calls, 1 reasoning trace (1.4s)", segments[0].SummaryText);

        // Backlog mutation stays directly visible (not folded)
        Assert.False(segments[1].IsActivityGroup);
        Assert.IsType<ToolCallContentPart>(segments[1].Entries[0].Part);

        // Single trailing tool call stays ungrouped so memory badges remain directly clickable
        Assert.False(segments[2].IsActivityGroup);
        Assert.IsType<ToolCallContentPart>(segments[2].Entries[0].Part);

        // Final text stays directly visible
        Assert.False(segments[3].IsActivityGroup);
        Assert.IsType<TextContentPart>(segments[3].Entries[0].Part);
    }

    [Fact]
    public void IdeationActivityGroupHelper_NeverFoldsLiveStreaming_AndBypassesFoldingWhenErrorsOnly()
    {
        var parts = new List<ChatContentPart>
        {
            new ThinkingContentPart("Step 1"),
            new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "read_file", Arguments = "{}", Result = "ok", DurationMs = 100, IsCompleted = true }),
            new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "bash", Arguments = "{}", Result = "boom", IsError = true, DurationMs = 200, IsCompleted = true })
        };

        var liveSegments = IdeationActivityGroupHelper.GroupParts(parts, new ConversationStreamFilterState(), isLiveStreaming: true);
        Assert.Equal(3, liveSegments.Count);
        Assert.All(liveSegments, s => Assert.False(s.IsActivityGroup));

        var errorFilter = new ConversationStreamFilterState();
        errorFilter.ToggleErrorsOnly();
        var errorSegments = IdeationActivityGroupHelper.GroupParts(parts, errorFilter, isLiveStreaming: false);
        var singleError = Assert.Single(errorSegments);
        Assert.False(singleError.IsActivityGroup);
        Assert.Equal(1, singleError.ErrorCount);
    }

    [Fact]
    public void IdeationActivityGroupHelper_FormatsDurationAndErrorSummary()
    {
        Assert.Equal("850ms", IdeationActivityGroupHelper.FormatDuration(850));
        Assert.Equal("1.4s", IdeationActivityGroupHelper.FormatDuration(1400));
        Assert.Equal("1m 12s", IdeationActivityGroupHelper.FormatDuration(72_000));
        Assert.Equal(
            "Explored codebase — 1 tool call (500ms) · 1 failed",
            IdeationActivityGroupHelper.FormatSummary(1, 0, 500, 1));
    }

    // -------------------------------------------------------------------------
    // IdeationSplitPaneState Unit Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void IdeationSplitPaneState_ClampsWidth_SerializesAndHandlesMalformedJson()
    {
        var state = new IdeationSplitPaneState();
        Assert.Equal(65.0, state.ChatWidthPercent);
        Assert.Equal("65%", state.FormatCssSplitValue());

        state.SetChatWidthPercent(15);
        Assert.Equal(IdeationSplitPaneState.MinChatWidthPercent, state.ChatWidthPercent);

        state.SetChatWidthPercent(95);
        Assert.Equal(IdeationSplitPaneState.MaxChatWidthPercent, state.ChatWidthPercent);

        state.SetChatWidthPercent(double.NaN);
        Assert.Equal(IdeationSplitPaneState.DefaultChatWidthPercent, state.ChatWidthPercent);

        state.SetChatWidthPercent(58.4);
        state.SetCollapsed(false);
        var json = state.ToStorageJson();

        var restored = new IdeationSplitPaneState();
        restored.LoadFromStorageJson(json, pendingProposalCount: 0);
        Assert.Equal(58.4, restored.ChatWidthPercent);
        Assert.False(restored.IsCollapsed);

        restored.LoadFromStorageJson("{not-json", pendingProposalCount: 0);
        Assert.Equal(IdeationSplitPaneState.DefaultChatWidthPercent, restored.ChatWidthPercent);
        Assert.True(restored.IsCollapsed);

        restored.LoadFromStorageJson(null, pendingProposalCount: 2);
        Assert.False(restored.IsCollapsed);
    }

    [Fact]
    public void IdeationSplitPaneState_AutoOpensOnlyOnNewProposalClientId_AndRespectsManualCollapse()
    {
        var state = new IdeationSplitPaneState();
        var existing = new IdeationProposalViewModel { Title = "Existing" };

        state.InitializeForProposals([]);
        Assert.True(state.IsCollapsed);

        // New proposal arrives -> auto-opens
        Assert.True(state.ObserveProposals([existing]));
        Assert.False(state.IsCollapsed);

        // User manually collapses -> subsequent renders with SAME ClientId must NOT re-open
        state.SetCollapsed(true);
        Assert.False(state.ObserveProposals([existing]));
        Assert.True(state.IsCollapsed);

        // A second NEW proposal arrives -> auto-opens immediately
        var second = new IdeationProposalViewModel { Title = "Second" };
        Assert.True(state.ObserveProposals([existing, second]));
        Assert.False(state.IsCollapsed);
    }

    // -------------------------------------------------------------------------
    // Ideation.razor bUnit Integration Tests
    // -------------------------------------------------------------------------

    private (WorkspaceStateService WsState, IdeationSessionState Session) SetupIdeationPage(Workspace ws)
    {
        var wsState = new WorkspaceStateService();
        wsState.SetActiveWorkspace(ws);
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        workspaceRepo.SeedGlobalProfiles(AgentProfile.CreateStandardGlobalProfiles("test-model"));
        var coordinator = new MockIdeationConversationCoordinator(taskRepo);
        var session = TestServices.CreateIdeationSessionState(
            coordinator: coordinator,
            taskRepository: taskRepo,
            workflowRepository: workflowRepo);
        session.BoundWorkspaceId = ws.Id;

        Services.AddSingleton(wsState);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<IWorkflowRepository>(workflowRepo);
        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<IIdeationConversationCoordinator>(coordinator);
        Services.AddSingleton(session);
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);

        return (wsState, session);
    }

    [Fact]
    public async Task IdeationPage_SidePaneStartsCollapsed_AutoOpensOnNewProposal_AndRespectsManualCollapse()
    {
        var ws = new Workspace { Id = 6901, Name = "SplitPane WS", DefaultBaseBranch = "main" };
        var (_, session) = SetupIdeationPage(ws);

        var cut = Render<Ideation>();
        Assert.Contains("side-pane-collapsed", cut.Find("#ideation-workspace-grid").ClassList);
        Assert.Equal("false", cut.Find("#ideation-side-pane-toggle-btn").GetAttribute("aria-expanded"));

        // Emitting a new proposal auto-opens the pane
        var p1 = new IdeationProposalViewModel { Title = "Auto Reveal Proposal" };
        await cut.InvokeAsync(() => session.AddProposal(p1));

        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("side-pane-collapsed", cut.Find("#ideation-workspace-grid").ClassList);
            Assert.Equal("true", cut.Find("#ideation-side-pane-toggle-btn").GetAttribute("aria-expanded"));
        });

        // Manually collapsing stays collapsed even after subsequent session notifications without a new proposal
        await cut.InvokeAsync(() => cut.Find("#ideation-side-pane-toggle-btn").Click());
        Assert.Contains("side-pane-collapsed", cut.Find("#ideation-workspace-grid").ClassList);

        await cut.InvokeAsync(() => session.AddMessage(new ChatMessage("assistant", "Still here")));
        cut.Render();
        Assert.Contains("side-pane-collapsed", cut.Find("#ideation-workspace-grid").ClassList);
    }

    [Fact]
    public async Task IdeationPage_ConfigModal_OpensAndClosesWithEscape_AndCharCounterAppearsAfter500Chars()
    {
        var ws = new Workspace { Id = 6902, Name = "ConfigModal WS", DefaultBaseBranch = "main" };
        SetupIdeationPage(ws);

        var cut = Render<Ideation>();

        // Char counter hidden when <= 500 chars
        Assert.Empty(cut.FindAll(".prompt-length-counter"));
        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input(new string('x', 500)));
        Assert.Empty(cut.FindAll(".prompt-length-counter"));

        // Shown once > 500 chars
        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input(new string('x', 501)));
        Assert.Contains("501 chars", cut.Find(".prompt-length-counter").TextContent);

        // Host file input hidden until revealed from Attach menu
        Assert.Empty(cut.FindAll("#ideation-host-file-input"));
        await cut.InvokeAsync(() => cut.Find("#ideation-attach-menu-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-attach-host-file-menu-item").Click());
        Assert.NotNull(cut.Find("#ideation-host-file-input"));

        // Config modal opens via pill and closes on Escape
        await cut.InvokeAsync(() => cut.Find("button.prompt-config-toggle-btn").Click());
        Assert.NotNull(cut.Find(".ideation-config-modal-overlay"));
        await cut.InvokeAsync(() => cut.Find(".ideation-config-modal-overlay").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.Empty(cut.FindAll(".ideation-config-modal-overlay"));
    }

    [Fact]
    public async Task IdeationPage_CompletedTurnActivityGroup_FoldsAndSyncsWithExpandToggle()
    {
        var ws = new Workspace { Id = 6903, Name = "ActivityGroup WS", DefaultBaseBranch = "main" };
        var (_, session) = SetupIdeationPage(ws);
        session.Messages.Add(new ChatMessage(
            "assistant",
            "Done analyzing.",
            Parts:
            [
                new ThinkingContentPart("Checking repository structure"),
                new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "read_file", Arguments = "{\"path\":\"Program.cs\"}", Result = "ok", DurationMs = 300, IsCompleted = true }),
                new ToolCallContentPart(new IdeationToolCallViewModel { ToolName = "bash", Arguments = "{\"command\":\"ls\"}", Result = "ok", DurationMs = 700, IsCompleted = true }),
                new TextContentPart("Done analyzing.")
            ]));

        var cut = Render<Ideation>();

        var group = cut.Find("[data-testid='ideation-activity-group']");
        Assert.False(group.HasAttribute("open"));
        Assert.Contains("Explored codebase — 2 tool calls, 1 reasoning trace (1.0s)", group.QuerySelector("summary")!.TextContent);

        // Global Expand toggle opens both activity group and inner reasoning/tool cards
        await cut.InvokeAsync(() => cut.Find("[data-testid='stream-expand-all']").Click());
        group = cut.Find("[data-testid='ideation-activity-group']");
        Assert.True(group.HasAttribute("open"));
        Assert.All(cut.FindAll("details.think-trace"), d => Assert.True(d.HasAttribute("open")));
        Assert.All(cut.FindAll("details.tool-trace"), d => Assert.True(d.HasAttribute("open")));

        // Global Collapse toggle closes everything again
        await cut.InvokeAsync(() => cut.Find("[data-testid='stream-collapse-all']").Click());
        Assert.False(cut.Find("[data-testid='ideation-activity-group']").HasAttribute("open"));
    }

    [Fact]
    public async Task IdeationPage_DropZoneAndAutoGrowJs_InitializeSyncOnSendAndHydrate_AndDisposeCleanly()
    {
        var ws = new Workspace { Id = 6904, Name = "JsInterop WS", DefaultBaseBranch = "main" };
        var (_, session) = SetupIdeationPage(ws);

        JSInterop.Setup<string?>(
            IdeationSessionManagementHelper.LoadDraftJsFunction,
            _ => true).SetResult("Restored draft line\nSecond line");

        var cut = Render<Ideation>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.initComposerDropZone");
            Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.initComposerAutoGrow");
            Assert.Equal("Restored draft line\nSecond line", cut.Find("textarea.chat-textarea").GetAttribute("value"));
            Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.syncComposerAutoGrow");
        });

        var syncCallsBeforeSend = JSInterop.Invocations.Count(i => i.Identifier == "NightCodeForge.syncComposerAutoGrow");
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.True(JSInterop.Invocations.Count(i => i.Identifier == "NightCodeForge.syncComposerAutoGrow") > syncCallsBeforeSend);
        });

        await DisposeComponentsAsync();
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeComposerDropZone");
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeComposerAutoGrow");
    }

    [Fact]
    public async Task IdeationPage_SplitPane_RestoresPersistedState_SupportsKeyboardResize_AndDoesNotAutoOpenOnSessionSwitchOrDelete()
    {
        var ws = new Workspace { Id = 6905, Name = "PersistSplit WS", DefaultBaseBranch = "main" };
        var wsState = new WorkspaceStateService();
        wsState.SetActiveWorkspace(ws);
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository();
        var workspaceRepo = new InMemoryWorkspaceRepository();
        workspaceRepo.SeedGlobalProfiles(AgentProfile.CreateStandardGlobalProfiles("test-model"));
        var coordinator = new MockIdeationConversationCoordinator(taskRepo);

        var sessionA = await taskRepo.StartIdeationConversationAsync(ws.Id, "Session A");
        var proposalJson = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new IdeationProposal("Existing A Proposal", "Already exists in session A", 2)
        });
        await taskRepo.AddConversationTurnAsync(sessionA.Id, StageTurnRole.User, content: "Plan A");
        await taskRepo.AddConversationTurnAsync(sessionA.Id, StageTurnRole.Assistant, content: "Done A", metadataJson: proposalJson);
        await taskRepo.CompleteConversationAsync(sessionA.Id, StageExecutionStatus.Completed);

        var sessionB = await taskRepo.StartIdeationConversationAsync(ws.Id, "Session B");
        await taskRepo.AddConversationTurnAsync(sessionB.Id, StageTurnRole.User, content: "Plan B");

        var session = TestServices.CreateIdeationSessionState(
            coordinator: coordinator,
            taskRepository: taskRepo,
            workflowRepository: workflowRepo);
        Services.AddSingleton(wsState);
        Services.AddSingleton<ITaskRepository>(taskRepo);
        Services.AddSingleton<IWorkflowRepository>(workflowRepo);
        Services.AddSingleton<IWorkspaceRepository>(workspaceRepo);
        Services.AddSingleton<IIdeationConversationCoordinator>(coordinator);
        Services.AddSingleton(session);
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);

        JSInterop.Setup<string?>(
            IdeationSplitPaneState.LoadJsFunction,
            inv => inv.Arguments.Count == 1 && Equals(inv.Arguments[0], IdeationSplitPaneState.StorageKey))
            .SetResult("""{"ChatWidthPercent":56,"IsCollapsed":true}""");

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(sessionB.Id, session.ActiveConversationId);
            var grid = cut.Find("#ideation-workspace-grid");
            Assert.Contains("side-pane-collapsed", grid.ClassList);
            Assert.Contains("--ideation-split: 56%", grid.GetAttribute("style"));
        });

        // Keyboard ArrowLeft / ArrowRight on splitter adjusts width and persists
        var splitter = cut.Find("#ideation-pane-splitter");
        Assert.Equal("0", splitter.GetAttribute("tabindex"));
        Assert.Equal("56", splitter.GetAttribute("aria-valuenow"));
        await cut.InvokeAsync(() => splitter.KeyDown(new KeyboardEventArgs { Key = "ArrowRight" }));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("58", cut.Find("#ideation-pane-splitter").GetAttribute("aria-valuenow"));
            Assert.Contains("--ideation-split: 58%", cut.Find("#ideation-workspace-grid").GetAttribute("style"));
            Assert.Contains(JSInterop.Invocations, i => i.Identifier == IdeationSplitPaneState.SaveJsFunction);
        });

        // Switching to Session A (which already has a proposal) must NOT spuriously auto-open the collapsed pane
        await cut.InvokeAsync(() => cut.Find("select.session-select").Change(sessionA.Id.ToString()));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(sessionA.Id, session.ActiveConversationId);
            Assert.Single(session.Proposals);
            Assert.Contains("side-pane-collapsed", cut.Find("#ideation-workspace-grid").ClassList);
        });

        // Switch back to Session B, then delete Session B -> falling back to Session A must also stay collapsed
        await cut.InvokeAsync(() => cut.Find("select.session-select").Change(sessionB.Id.ToString()));
        cut.WaitForAssertion(() => Assert.Equal(sessionB.Id, session.ActiveConversationId));
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-confirm-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(sessionA.Id, session.ActiveConversationId);
            Assert.Contains("side-pane-collapsed", cut.Find("#ideation-workspace-grid").ClassList);
        });
    }

    [Fact]
    public async Task IdeationPage_MenusCloseOnEscape_AndConfigModalTriggersFocus()
    {
        var ws = new Workspace { Id = 6906, Name = "A11y WS", DefaultBaseBranch = "main" };
        SetupIdeationPage(ws);

        var cut = Render<Ideation>();

        // Session actions menu closes on Escape
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        Assert.NotNull(cut.Find(".session-actions-menu"));
        await cut.InvokeAsync(() => cut.Find(".session-menu-wrap").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.Empty(cut.FindAll(".session-actions-menu"));

        // Attach menu closes on Escape
        await cut.InvokeAsync(() => cut.Find("#ideation-attach-menu-btn").Click());
        Assert.NotNull(cut.Find(".composer-attach-menu"));
        await cut.InvokeAsync(() => cut.Find(".composer-attach-menu-wrap").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.Empty(cut.FindAll(".composer-attach-menu"));

        // Config modal renders focusable overlay and closes immediately on Escape
        await cut.InvokeAsync(() => cut.Find("button.prompt-config-toggle-btn").Click());
        var overlay = cut.Find(".ideation-config-modal-overlay");
        Assert.Equal("-1", overlay.GetAttribute("tabindex"));
        await cut.InvokeAsync(() => overlay.KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.Empty(cut.FindAll(".ideation-config-modal-overlay"));
    }

    [Fact]
    public async Task IdeationPage_DisposeAsync_ContinuesDisposingRemainingHandlesAndLogsDebug_WhenOneJsCallThrows()
    {
        var ws = new Workspace { Id = 6907, Name = "Dispose WS", DefaultBaseBranch = "main" };
        SetupIdeationPage(ws);

        var loggedDebug = new List<string>();
        Services.AddSingleton<Microsoft.Extensions.Logging.ILogger<Ideation>>(
            new CapturingLogger<Ideation>(loggedDebug));

        JSInterop.SetupVoid("NightCodeForge.disposeAutoScroll", _ => true)
            .SetException(new Microsoft.JSInterop.JSDisconnectedException("circuit disconnected"));

        _ = Render<Ideation>();
        await DisposeComponentsAsync();

        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeAutoScroll");
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeClipboardImagePaste");
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeComposerAutoGrow");
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeComposerDropZone");
        Assert.Contains(JSInterop.Invocations, i => i.Identifier == "NightCodeForge.disposeIdeationSplitter");
        Assert.Contains(loggedDebug, msg => msg.Contains("NightCodeForge.disposeAutoScroll", StringComparison.Ordinal));
    }

    private sealed class CapturingLogger<T>(List<string> debugMessages) : Microsoft.Extensions.Logging.ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Debug)
            {
                debugMessages.Add(formatter(state, exception));
            }
        }
    }
}
