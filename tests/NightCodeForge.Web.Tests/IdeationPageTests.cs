using System.Runtime.CompilerServices;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Components.Ideation;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class IdeationPageTests : BunitContext
{
    private readonly WorkspaceStateService _workspaceState;
    private readonly InMemoryTaskRepository _taskRepository;
    private readonly MockTaskMarkdownSyncService _markdownSync;
    private readonly MockIdeationConversationCoordinator _coordinator;
    private readonly ToastService _toastService;
    private readonly IdeationSessionState _sessionState;
    private readonly InMemoryWorkflowRepository _workflowRepository;
    private readonly InMemoryWorkspaceRepository _workspaceRepository;

    public IdeationPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _workspaceState = new WorkspaceStateService();
        _taskRepository = new InMemoryTaskRepository();
        _workflowRepository = new InMemoryWorkflowRepository();
        _workspaceRepository = new InMemoryWorkspaceRepository();
        _workspaceRepository.SeedGlobalProfiles(AgentProfile.CreateStandardGlobalProfiles("test-model"));
        _markdownSync = new MockTaskMarkdownSyncService();
        _coordinator = new MockIdeationConversationCoordinator(_taskRepository);
        _toastService = TestServices.CreateToastService();
        _sessionState = TestServices.CreateIdeationSessionState(
            coordinator: _coordinator,
            taskRepository: _taskRepository,
            workflowRepository: _workflowRepository,
            markdownSync: _markdownSync);

        Services.AddSingleton(_workspaceState);
        Services.AddSingleton<ITaskRepository>(_taskRepository);
        Services.AddSingleton<IWorkflowRepository>(_workflowRepository);
        Services.AddSingleton<IWorkspaceRepository>(_workspaceRepository);
        Services.AddSingleton<ITaskMarkdownSyncService>(_markdownSync);
        Services.AddSingleton<IIdeationConversationCoordinator>(_coordinator);
        Services.AddSingleton(_toastService);
        Services.AddSingleton(_sessionState);
        Services.AddSingleton(new IdeationRefinementService(_taskRepository));
        Services.AddSingleton<ICompanionTriageDraftStore>(new CompanionTriageDraftStore(TimeProvider.System));
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public void WhenNoActiveWorkspace_RendersWorkspaceEmptyStateHeroExclusively()
    {
        var cut = Render<Ideation>();

        Assert.NotEmpty(cut.FindAll(".ideation-empty-workspace-wrap"));
        Assert.Empty(cut.FindAll(".ideation-grid"));
        Assert.Empty(cut.FindAll(".ideation-mobile-switcher"));
        Assert.Empty(cut.FindAll("button.prompt-chip"));
        Assert.Empty(cut.FindAll(".workspace-warning-callout"));
    }

    [Fact]
    public void InitialState_RendersEmptyStateAndQuickPrompts()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", RepositoryPath = "/repos/repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = ws.Id;

        var cut = Render<Ideation>();

        var emptyState = cut.Find(".chat-empty-state");
        Assert.Contains("Ideation & Codebase Discovery Chat", emptyState.QuerySelector(".chat-empty-title")!.TextContent);
        Assert.Contains("Interactive requirement elicitation, architecture brainstorming, and automatic backlog task formulation.", emptyState.TextContent);
        Assert.Contains("No Proposals Yet", cut.Markup);
        Assert.Contains("Quick Prompts:", emptyState.TextContent);
        Assert.Empty(cut.FindAll(".quick-prompts-bar"));

        var chips = emptyState.QuerySelectorAll("button.prompt-chip");
        Assert.Equal(4, chips.Length);
    }

    [Fact]
    public void ClickQuickPrompt_PopulatesUserInputTextarea()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", RepositoryPath = "/repos/repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = ws.Id;

        var cut = Render<Ideation>();

        var archChip = cut.FindAll("button.prompt-chip")[0];
        archChip.Click();

        var textarea = cut.Find("textarea.chat-textarea");
        Assert.Contains("Explore the codebase architecture", textarea.GetAttribute("value"));
    }

    [Fact]
    public void Header_DoesNotRenderDuplicateMemoryButton()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;

        var cut = Render<Ideation>();

        Assert.Empty(cut.FindAll("#ideation-memory-btn"));
        Assert.Empty(cut.FindAll("[data-testid=memory-indicator]"));
        Assert.NotNull(cut.Find("[data-testid=ideation-top-bar]"));
    }

    [Fact]
    public void ToolCallMemoryBadge_NavigatesToMemoryPageDeepLink()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;
        _sessionState.Messages.Add(new ChatMessage(
            "assistant",
            "Updated memory.",
            Parts:
            [
                new ToolCallContentPart(new IdeationToolCallViewModel
                {
                    ToolCallId = "call_mem_1",
                    ToolName = "write",
                    Arguments = "{\"path\":\"/workspace/memory/vision.md\"}",
                    Result = "File created",
                    IsCompleted = true
                })
            ]));

        var cut = Render<Ideation>();
        cut.Find("[data-testid=memory-badge]").Click();

        var nav = Services.GetRequiredService<NavigationManager>();
        Assert.EndsWith("/w/1/memory?scope=local&path=vision.md", nav.Uri);
    }

    [Fact]
    public async Task MemoryActionQueryParam_StartsFreshConversation_PreFillsComposer_AndDeduplicates()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        var existingConv = await _taskRepository.StartIdeationConversationAsync(1, "Existing Session");
        await _taskRepository.AddConversationTurnAsync(existingConv.Id, StageTurnRole.User, content: "Previous turn");

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"http://localhost/w/1/ideation?memoryAction={IdeationMemoryPromptHelper.SummarizePinnedActionValue}");

        var cut = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(_sessionState.ActiveConversationId);
            Assert.NotEqual(existingConv.Id, _sessionState.ActiveConversationId);
            Assert.Empty(_sessionState.Messages);
            var textareaVal = cut.Find("textarea.chat-textarea").GetAttribute("value");
            Assert.Contains("/workspace/memory/MEMORY.md", textareaVal);
            Assert.Contains("propose_tasks", textareaVal);
        });

        var createdConvId = _sessionState.ActiveConversationId;

        // Re-rendering with the same query parameter must deduplicate and not start another session
        cut.Find("textarea.chat-textarea").Input("Edited prompt");
        cut.Render(p => p.Add(x => x.WorkspaceId, 1));

        Assert.Equal(createdConvId, _sessionState.ActiveConversationId);
        Assert.Equal("Edited prompt", cut.Find("textarea.chat-textarea").GetAttribute("value"));
    }

    [Fact]
    public void MemoryActionQueryParam_WhenSessionIsGenerating_DoesNotClobberAndShowsWarning()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;
        _sessionState.IsGenerating = true;

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"http://localhost/w/1/ideation?memoryAction={IdeationMemoryPromptHelper.DeduplicateLocalActionValue}");

        var cut = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));

        Assert.True(_sessionState.IsGenerating);
        Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "Ideation Busy");
        Assert.Equal(string.Empty, cut.Find("textarea.chat-textarea").GetAttribute("value") ?? string.Empty);
    }

    [Fact]
    public async Task MemoryActionQueryParam_AfterDisposingAndRevisiting_AppliesActionAgain()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);

        var nav = Services.GetRequiredService<NavigationManager>();
        var url = $"http://localhost/w/1/ideation?memoryAction={IdeationMemoryPromptHelper.SummarizePinnedActionValue}";
        nav.NavigateTo(url);

        var firstCut = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));
        int? firstConvId = null;
        firstCut.WaitForAssertion(() =>
        {
            Assert.NotNull(_sessionState.ActiveConversationId);
            firstConvId = _sessionState.ActiveConversationId;
        });

        await DisposeComponentsAsync();

        nav.NavigateTo(url);
        var secondCut = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));
        secondCut.WaitForAssertion(() =>
        {
            Assert.NotNull(_sessionState.ActiveConversationId);
            Assert.NotEqual(firstConvId, _sessionState.ActiveConversationId);
            Assert.Contains("/workspace/memory/MEMORY.md", secondCut.Find("textarea.chat-textarea").GetAttribute("value"));
        });
    }

    [Fact]
    public async Task MemoryActionQueryParam_WhenActiveConversationStillGenerating_ReattachesLiveStreamAndDoesNotClobber()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator.StreamUpdatesToYield =
        [
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Resumed stream response"),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Resumed stream response", Array.Empty<IdeationProposal>()))
        ];
        _coordinator.OnBeforeYieldUpdateAsync = async upd =>
        {
            if (upd.Kind == IdeationStreamUpdateKind.MessageDelta)
            {
                await gate.Task;
            }
        };

        var cut1 = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));
        cut1.Find("textarea.chat-textarea").Input("Initial prompt");
        await cut1.InvokeAsync(() => cut1.Find("button.send-btn").Click());

        cut1.WaitForAssertion(() => Assert.True(_sessionState.IsGenerating));
        var activeConvId = _sessionState.ActiveConversationId;
        await DisposeComponentsAsync();

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"http://localhost/w/1/ideation?memoryAction={IdeationMemoryPromptHelper.DeduplicateLocalActionValue}");

        var cut2 = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));
        cut2.WaitForAssertion(() =>
        {
            Assert.Equal(activeConvId, _sessionState.ActiveConversationId);
            Assert.True(_sessionState.IsGenerating);
            Assert.Contains(_toastService.Toasts, t => t.Level == ToastLevel.Warning && t.Title == "Ideation Busy");
            Assert.Equal(string.Empty, cut2.Find("textarea.chat-textarea").GetAttribute("value") ?? string.Empty);
        });

        gate.SetResult();

        cut2.WaitForAssertion(() =>
        {
            Assert.False(_sessionState.IsGenerating);
            Assert.Contains(_sessionState.Messages, m => m.Role == "assistant" && m.Content.Contains("Resumed stream response"));
        });
    }

    [Fact]
    public async Task MemoryActionQueryParam_WhenDetachedTurnFinishedWhileAway_ClearsStaleIsGeneratingAndStartsMemoryPrompt()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _coordinator.StreamUpdatesToYield =
        [
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Finished while away"),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Finished while away", Array.Empty<IdeationProposal>()))
        ];
        _coordinator.OnBeforeYieldUpdateAsync = async upd =>
        {
            if (upd.Kind == IdeationStreamUpdateKind.MessageDelta)
            {
                await gate.Task;
            }
        };

        var cut1 = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));
        cut1.Find("textarea.chat-textarea").Input("Background prompt");
        await cut1.InvokeAsync(() => cut1.Find("button.send-btn").Click());
        cut1.WaitForAssertion(() => Assert.True(_sessionState.IsGenerating));
        var oldConvId = _sessionState.ActiveConversationId!.Value;
        await DisposeComponentsAsync();

        gate.SetResult();
        for (var i = 0; i < 50 && _coordinator.IsConversationGenerating(oldConvId); i++)
        {
            await Task.Delay(25);
        }
        Assert.False(_coordinator.IsConversationGenerating(oldConvId));

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"http://localhost/w/1/ideation?memoryAction={IdeationMemoryPromptHelper.SummarizePinnedActionValue}");

        var cut2 = Render<Ideation>(p => p.Add(x => x.WorkspaceId, 1));

        cut2.WaitForAssertion(() =>
        {
            Assert.NotNull(_sessionState.ActiveConversationId);
            Assert.NotEqual(oldConvId, _sessionState.ActiveConversationId);
            Assert.DoesNotContain(_toastService.Toasts, t => t.Title == "Ideation Busy");
            Assert.Contains("/workspace/memory/MEMORY.md", cut2.Find("textarea.chat-textarea").GetAttribute("value"));
        });
    }

    [Fact]
    public async Task MemoryActionQueryParam_SwitchingWorkspaceWhileOldWorkspaceGenerating_DoesNotBlockNewWorkspace()
    {
        var ws1 = await _workspaceRepository.CreateAsync(new Workspace { Name = "Repo 1", DefaultBaseBranch = "main" });
        var ws2 = await _workspaceRepository.CreateAsync(new Workspace { Name = "Repo 2", DefaultBaseBranch = "main" });
        _workspaceState.SetActiveWorkspace(ws1);
        _sessionState.BoundWorkspaceId = ws1.Id;
        _sessionState.IsGenerating = true;

        _workspaceState.SetActiveWorkspace(ws2);
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo($"http://localhost/w/{ws2.Id}/ideation?memoryAction={IdeationMemoryPromptHelper.SummarizePinnedActionValue}");

        var cut = Render<Ideation>(p => p.Add(x => x.WorkspaceId, ws2.Id));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(ws2.Id, _sessionState.BoundWorkspaceId);
            Assert.NotNull(_sessionState.ActiveConversationId);
            Assert.DoesNotContain(_toastService.Toasts, t => t.Title == "Ideation Busy");
            Assert.Contains("/workspace/memory/MEMORY.md", cut.Find("textarea.chat-textarea").GetAttribute("value"));
        });
    }

    [Fact]
    public async Task SendMessage_StreamsThinkingAndMessageDeltas()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ThinkingDelta, TextDelta: "Analyzing dependencies..."),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "I found 2 architectural areas for improvement."),
            new(IdeationStreamUpdateKind.ProposalDiscovered, Proposal: new IdeationProposal("Extract caching layer", "Decouple redis cache from core", 2)),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Finished", Array.Empty<IdeationProposal>()))
        };

        var cut = Render<Ideation>();

        // Type prompt in textarea
        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("What can we improve?");

        // Click Send button
        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        // Wait for async stream execution to complete
        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        // Verify history has user turn and assistant turn
        Assert.Equal("What can we improve?", _sessionState.Messages[0].Content);
        Assert.Contains("I found 2 architectural areas", _sessionState.Messages[1].Content);
        Assert.Equal("Analyzing dependencies...", _sessionState.Messages[1].ThinkingTrace);

        // Verify proposal was added to Session.Proposals
        Assert.Single(_sessionState.Proposals);
        Assert.Equal("Extract caching layer", _sessionState.Proposals[0].Title);

        // Verify proposals pane shows the card
        Assert.Contains("Extract caching layer", cut.Markup);
    }

    [Fact]
    public async Task AddProposalToBacklog_CreatesTaskInDbAndSyncsToDisk()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "NightCodeForge_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var ws = new Workspace { Id = 10, Name = "TestRepo", DefaultBaseBranch = "master", RepositoryPath = tempDir };
            _workspaceState.SetActiveWorkspace(ws);
            _sessionState.BoundWorkspaceId = 10;

            var proposal = new IdeationProposalViewModel
            {
                Title = "Implement Distributed Tracing",
                Description = "Add OpenTelemetry activity exporter",
                Priority = 3
            };
            _sessionState.Proposals.Add(proposal);

            var cut = Render<Ideation>();

            var addBtn = cut.Find("button.add-backlog-btn");
            await cut.InvokeAsync(() => addBtn.Click());

            // Verify task was saved in TaskRepository with Suggested status
            var tasks = await _taskRepository.GetByWorkspaceIdAsync(10);
            Assert.Single(tasks);
            var created = tasks[0];
            Assert.Equal("Implement Distributed Tracing", created.Title);
            Assert.Equal("Add OpenTelemetry activity exporter", created.Description);
            Assert.Equal(TaskOverallStatus.Suggested, created.Status);
            Assert.Equal(3, created.Priority);
            Assert.Equal("master", created.BaseBranch);
            Assert.Equal($"feature/task-{created.Id}", created.FeatureBranch);

            // Verify Proposal VM is marked as Added
            Assert.True(proposal.IsAdded);
            Assert.Equal(created.Id, proposal.CreatedTaskId);

            // Verify markdown sync was invoked
            Assert.Single(_markdownSync.SyncedTasks);
            Assert.Equal(created.Id, _markdownSync.SyncedTasks[0].Id);

            // Verify auto-collapsed saved summary row in UI, then expand to confirm full banner
            Assert.Contains($"Saved #{created.Id}", cut.Find("[data-testid='proposal-collapsed-summary']").TextContent);
            await cut.InvokeAsync(() => cut.Find("button.proposal-collapsed-expand-btn").Click());
            Assert.Contains($"Saved as Suggestion: ForgeTask #{created.Id} (Suggested)", cut.Markup);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void SwitchWorkspace_ResetsSessionAndIsolatesState()
    {
        var ws1 = new Workspace { Id = 1, Name = "Workspace 1" };
        var ws2 = new Workspace { Id = 2, Name = "Workspace 2" };

        _workspaceState.SetActiveWorkspace(ws1);
        _sessionState.BoundWorkspaceId = 1;
        _sessionState.Messages.Add(new ChatMessage("user", "Hello from ws1"));
        _sessionState.Proposals.Add(new IdeationProposalViewModel { Title = "Task in WS1" });

        var cut = Render<Ideation>();
        Assert.Single(_sessionState.Messages);

        // Switch to Workspace 2
        _workspaceState.SetActiveWorkspace(ws2);

        // Session should be reset for new workspace
        Assert.Empty(_sessionState.Messages);
        Assert.Empty(_sessionState.Proposals);
        Assert.Equal(2, _sessionState.BoundWorkspaceId);
    }

    [Fact]
    public async Task SendMessage_StreamsToolCalls_RendersToolTraceAndBadges()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;

        var toolStarted = new IdeationToolCallInfo("call_test_1", "read_file", "{\"path\": \"src/Program.cs\"}");
        var toolCompleted = toolStarted with
        {
            Result = "using System;\nConsole.WriteLine(\"Hello\");",
            IsError = false,
            DurationMs = 85
        };

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ToolCallStarted, ToolCall: toolStarted),
            new(IdeationStreamUpdateKind.ToolCallCompleted, ToolCall: toolCompleted),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "I examined Program.cs."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("I examined Program.cs.", Array.Empty<IdeationProposal>(), new[] { toolCompleted }))
        };

        var cut = Render<Ideation>();

        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("Read Program.cs");

        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        var assistantMsg = _sessionState.Messages[1];
        Assert.NotNull(assistantMsg.ToolCalls);
        Assert.Single(assistantMsg.ToolCalls);
        Assert.Equal("read_file", assistantMsg.ToolCalls[0].ToolName);
        Assert.Equal(85, assistantMsg.ToolCalls[0].DurationMs);
        Assert.False(assistantMsg.ToolCalls[0].IsError);

        Assert.Contains("read_file", cut.Markup);
        Assert.Contains("src/Program.cs", cut.Markup);
        Assert.Contains("85ms", cut.Markup);
        Assert.Contains("tool-trace completed", cut.Markup);

        var summary = cut.Find(".tool-trace summary");
        Assert.NotNull(summary);
        Assert.Contains("Console.WriteLine", cut.Find(".tool-code-surface").TextContent);
    }

    [Fact]
    public async Task SendMessage_StreamsToolFailure_RendersErrorBadge()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;

        var failedTool = new IdeationToolCallInfo("call_fail", "run_command", "{\"command\": \"cat missing.txt\"}", "File not found: missing.txt", IsError: true, DurationMs: 120);

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ToolCallStarted, ToolCall: failedTool with { Result = null, DurationMs = 0 }),
            new(IdeationStreamUpdateKind.ToolCallCompleted, ToolCall: failedTool),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Command failed as expected."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Command failed as expected.", Array.Empty<IdeationProposal>(), new[] { failedTool }))
        };

        var cut = Render<Ideation>();

        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("Run missing");

        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        Assert.Contains("tool-trace error", cut.Markup);
        Assert.Contains("Failed", cut.Markup);
        Assert.Contains("run_command", cut.Markup);
    }

    [Fact]
    public async Task ReasoningTraceAccordion_RendersThinkingContentAndStatus()
    {
        var ws = new Workspace { Id = 1, Name = "Repo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ThinkingDelta, TextDelta: "Deep chain-of-thought analysis in progress..."),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Here is the architectural answer."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Finished", Array.Empty<IdeationProposal>()))
        };

        var cut = Render<Ideation>();

        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("How does thinking work?");

        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        Assert.Contains("think-trace", cut.Markup);
        Assert.Contains("🧠 Reasoning Trace", cut.Markup);
        Assert.Contains("Deep chain-of-thought analysis in progress...", cut.Markup);
    }

    [Fact]
    public async Task IdeationPage_RendersRoutingTargetBadge_AndUpdatesTargetInConfig()
    {
        var ws = new Workspace { Id = 1, Name = "TestRepo" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 1;

        var cut = Render<Ideation>();

        // Default badge shows Auto Target
        Assert.Contains("🔀 Auto Target", cut.Markup);

        // Open config accordion
        var configBtn = cut.Find("button.prompt-config-toggle-btn");
        await cut.InvokeAsync(() => configBtn.Click());

        // Verify OllamaRouter target selector is rendered
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("OllamaRouter Target Backend", cut.Markup);
            Assert.Contains("Host GPU", cut.Markup);
        });

        // Change target to Local (Host GPU)
        var select = cut.Find("select.forge-input");
        select.Change(OllamaRoutingTarget.Local.ToString());

        Assert.Equal(OllamaRoutingTarget.Local, _sessionState.SelectedRoutingTarget);
        cut.WaitForAssertion(() => Assert.Contains("🖥️ Host GPU", cut.Markup));
    }

    [Fact]
    public async Task SendMessage_PersistsConversationAndTurnsWithProposalsAndThinkingTrace()
    {
        var ws = new Workspace { Id = 42, Name = "PersistenceWorkspace", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 42;

        var proposal = new IdeationProposal("Add telemetry", "Enable opentelemetry exporter", 1);
        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ThinkingDelta, TextDelta: "Thinking about metrics..."),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Telemetry proposal formulated."),
            new(IdeationStreamUpdateKind.ProposalDiscovered, Proposal: proposal),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Finished", new[] { proposal }))
        };

        var cut = Render<Ideation>();

        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("How should we measure performance?");

        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        // Verify conversation record in repository
        var conversations = await _taskRepository.GetIdeationConversationsAsync(42);
        Assert.Single(conversations);
        var conv = conversations[0];
        Assert.Null(conv.TaskId);
        Assert.Equal(42, conv.WorkspaceId);
        Assert.Equal(ConversationType.Ideation, conv.ConversationType);
        Assert.Equal(StageExecutionStatus.Running, conv.Status);

        // Verify conversation with turns
        var convWithTurns = await _taskRepository.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(convWithTurns);
        Assert.Equal(2, convWithTurns.Turns.Count);

        var userTurn = convWithTurns.Turns.First(t => t.Role == StageTurnRole.User);
        Assert.Equal("How should we measure performance?", userTurn.Content);
        Assert.Equal(0, userTurn.TurnIndex);

        var assistantTurn = convWithTurns.Turns.First(t => t.Role == StageTurnRole.Assistant);
        Assert.Equal("Telemetry proposal formulated.", assistantTurn.Content);
        Assert.Equal("Thinking about metrics...", assistantTurn.ThinkingTrace);
        Assert.NotNull(assistantTurn.MetadataJson);
        Assert.Contains("Add telemetry", assistantTurn.MetadataJson);
    }

    [Fact]
    public async Task ClearChat_CompletesCurrentConversation_AndStartsFreshConversation()
    {
        var ws = new Workspace { Id = 43, Name = "ClearWorkspace", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 43;

        var cut = Render<Ideation>();

        // Send a first message
        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Initial reply."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Initial reply.", Array.Empty<IdeationProposal>()))
        };
        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("Hello");
        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        var initialConvId = _sessionState.ActiveConversationId;
        Assert.NotNull(initialConvId);

        // Open session actions menu and click Clear Chat button
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        var clearBtn = cut.Find("button.reset-session-btn");
        await cut.InvokeAsync(() => clearBtn.Click());

        // Messages should be cleared in current session
        Assert.Empty(_sessionState.Messages);

        // New active conversation ID should be different
        Assert.NotNull(_sessionState.ActiveConversationId);
        Assert.NotEqual(initialConvId, _sessionState.ActiveConversationId);

        // Previous conversation should be marked Completed in DB
        var prevConv = await _taskRepository.GetConversationWithTurnsAsync(initialConvId.Value);
        Assert.NotNull(prevConv);
        Assert.Equal(StageExecutionStatus.Completed, prevConv.Status);

        // New conversation should be Running
        var newConv = await _taskRepository.GetConversationWithTurnsAsync(_sessionState.ActiveConversationId.Value);
        Assert.NotNull(newConv);
        Assert.Equal(StageExecutionStatus.Running, newConv.Status);
    }

    [Fact]
    public async Task SessionDropdown_AllowsSwitchingBetweenSessions_RestoresTurnsAndProposals()
    {
        var ws = new Workspace { Id = 44, Name = "SwitchSessionWorkspace", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);

        // Create an archived previous conversation with turns and proposal in metadata
        var prevConv = await _taskRepository.StartIdeationConversationAsync(44, "Architecture Discovery - Auth");
        await _taskRepository.AddConversationTurnAsync(prevConv.Id, StageTurnRole.User, content: "How do we handle JWT?");
        var proposalJson = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new IdeationProposal("Implement JWT Auth", "Use symmetric key for tokens", 2)
        });
        await _taskRepository.AddConversationTurnAsync(
            prevConv.Id,
            StageTurnRole.Assistant,
            content: "JWT is recommended.",
            thinkingTrace: "Evaluating OAuth vs JWT...",
            metadataJson: proposalJson);
        await _taskRepository.CompleteConversationAsync(prevConv.Id, StageExecutionStatus.Completed);

        // Active conversation
        var activeConv = await _taskRepository.StartIdeationConversationAsync(44, "Current Discovery Session");

        var cut = Render<Ideation>();

        // Verify session select dropdown is rendered
        cut.WaitForAssertion(() =>
        {
            var select = cut.Find("select.session-select");
            Assert.NotNull(select);
        });

        // Switch to the previous conversation
        var sessionSelect = cut.Find("select.session-select");
        await cut.InvokeAsync(() => sessionSelect.Change(prevConv.Id.ToString()));

        // Assert turns were restored
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, _sessionState.Messages.Count);
            Assert.Equal("How do we handle JWT?", _sessionState.Messages[0].Content);
            Assert.Equal("JWT is recommended.", _sessionState.Messages[1].Content);
            Assert.Equal("Evaluating OAuth vs JWT...", _sessionState.Messages[1].ThinkingTrace);
            Assert.Single(_sessionState.Proposals);
            Assert.Equal("Implement JWT Auth", _sessionState.Proposals[0].Title);
        });
    }

    [Fact]
    public async Task AddProposalToBacklog_LinksStandardWorkflowDefinition()
    {
        var ws = new Workspace { Id = 45, Name = "WorkflowLinkingWorkspace", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 45;

        // Create a default workflow in workflow repository
        var defaultWf = await _workflowRepository.CreateWorkflowAsync(new WorkflowDefinition
        {
            Name = "Standard Agentic Pipeline",
            Code = "std-agentic",
            IsDefault = true
        });

        var proposal = new IdeationProposalViewModel
        {
            Title = "Implement Healthchecks",
            Description = "Add ASP.NET Core healthchecks endpoint",
            Priority = 1
        };
        _sessionState.Proposals.Add(proposal);

        var cut = Render<Ideation>();

        var addBtn = cut.Find("button.add-backlog-btn");
        await cut.InvokeAsync(() => addBtn.Click());

        var tasks = await _taskRepository.GetByWorkspaceIdAsync(45);
        Assert.Single(tasks);
        Assert.Equal(defaultWf.Id, tasks[0].WorkflowId);
    }

    [Fact]
    public async Task SendMessage_AfterClearChat_SendsMessageCitingClassSuccessfully()
    {
        var ws = new Workspace { Id = 46, Name = "ResetAndSendWorkspace", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 46;

        var cut = Render<Ideation>();

        // 1. Send initial message so _cts is created
        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "First reply."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("First reply.", Array.Empty<IdeationProposal>()))
        };
        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("Initial prompt");
        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());
        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        // 2. Open session actions menu and click Clear Chat (which cancels _cts)
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        var clearBtn = cut.Find("button.reset-session-btn");
        await cut.InvokeAsync(() => clearBtn.Click());
        Assert.Empty(_sessionState.Messages);

        // 3. Send a new message citing a class in the fresh session
        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "CrucibleAgentHarness orchestrates the agent loop."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("CrucibleAgentHarness orchestrates the agent loop.", Array.Empty<IdeationProposal>()))
        };
        textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("Explain CrucibleAgentHarness");
        sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));
        Assert.Equal("Explain CrucibleAgentHarness", _sessionState.Messages[0].Content);
        Assert.Contains("CrucibleAgentHarness orchestrates", _sessionState.Messages[1].Content);
    }

    [Fact]
    public async Task SendMessage_AfterCancelledGeneration_SendsSubsequentMessageSuccessfully()
    {
        var ws = new Workspace { Id = 47, Name = "CancelAndResendWorkspace", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 47;

        var cut = Render<Ideation>();

        // 1. Start a generation that waits on a question so we can cancel it mid-flight
        var pendingQuestion = new IdeationQuestion("Which class?", null, new[] { "ClassA", "ClassB" });
        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Checking..."),
            new(IdeationStreamUpdateKind.QuestionAsked, Question: pendingQuestion)
        };

        var textarea = cut.Find("textarea.chat-textarea");
        textarea.Input("First message");
        var sendBtn = cut.Find("button.send-btn");
        await cut.InvokeAsync(() => sendBtn.Click());

        cut.WaitForAssertion(() => Assert.True(_sessionState.IsGenerating));

        // 2. Cancel the running generation
        await cut.InvokeAsync(() => cut.Find("button.cancel-btn").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.False(_sessionState.IsGenerating);
            Assert.NotNull(cut.Find("button.send-btn"));
        });

        // 3. Send a follow-up message citing a class
        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Inspected RoslynSymbolIndexProvider."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Inspected RoslynSymbolIndexProvider.", Array.Empty<IdeationProposal>()))
        };

        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Inspect RoslynSymbolIndexProvider"));
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(_sessionState.Messages, m => m.Role == "user" && m.Content == "Inspect RoslynSymbolIndexProvider");
            Assert.Contains(_sessionState.Messages, m => m.Role == "assistant" && m.Content.Contains("Inspected RoslynSymbolIndexProvider."));
        });
    }

    [Fact]
    public async Task AddProposalToBacklog_WhenProposalHasDraftTaskId_PromotesDraftTaskInPlace()
    {
        var ws = new Workspace { Id = 12, Name = "DraftPromoRepo", DefaultBaseBranch = "develop", DefaultWorkflowId = 7 };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 12;

        var prereq = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 12,
                Title = "Prereq Task",
                Status = TaskOverallStatus.Open,
                BaseBranch = "develop"
            },
            null,
            AuditActors.User,
            "Created");

        var draft = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 12,
                Title = "Initial Draft Title",
                Description = "Initial Draft Description",
                Status = TaskOverallStatus.Draft,
                Priority = 3,
                BaseBranch = "main"
            },
            null,
            AuditActors.IdeationAgent,
            "Draft proposed");

        var proposal = new IdeationProposalViewModel
        {
            CreatedTaskId = draft.Id,
            Title = "Promoted Title",
            Description = "Promoted Description",
            Priority = 1,
            SelectedDependencyIds = [prereq.Id]
        };
        _sessionState.Proposals.Add(proposal);

        var cut = Render<Ideation>();
        Assert.Contains($"Draft #{draft.Id}", cut.Markup);

        var addBtn = cut.Find("button.add-backlog-btn");
        await cut.InvokeAsync(() => addBtn.Click());

        var tasks = await _taskRepository.GetByWorkspaceIdAsync(12);
        Assert.Equal(2, tasks.Count);

        var promoted = await _taskRepository.GetByIdAsync(draft.Id);
        Assert.NotNull(promoted);
        Assert.Equal(TaskOverallStatus.Suggested, promoted.Status);
        Assert.Equal("Promoted Title", promoted.Title);
        Assert.Equal("Promoted Description", promoted.Description);
        Assert.Equal(1, promoted.Priority);
        Assert.Equal(7, promoted.WorkflowId);
        Assert.Equal("develop", promoted.BaseBranch);
        Assert.Equal([prereq.Id], await _taskRepository.GetDependenciesAsync(draft.Id));
        Assert.True(proposal.IsAdded);
    }

    [Fact]
    public async Task DismissProposal_WhenProposalHasDraftTask_DeletesDraftFromDbAndUnlinksRemainingProposals()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "NightCodeForge_DismissTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var ws = new Workspace { Id = 15, Name = "DismissRepo", DefaultBaseBranch = "main", RepositoryPath = tempDir };
            _workspaceState.SetActiveWorkspace(ws);
            _sessionState.BoundWorkspaceId = 15;

            var draft1 = await _taskRepository.CreateWithBaselineAsync(
                new ForgeTask
                {
                    WorkspaceId = 15,
                    Title = "Draft 1",
                    Description = "Step 1",
                    Status = TaskOverallStatus.Draft,
                    Priority = 2
                },
                null,
                AuditActors.IdeationAgent,
                "Draft proposed");

            var draft2 = await _taskRepository.CreateWithBaselineAsync(
                new ForgeTask
                {
                    WorkspaceId = 15,
                    Title = "Draft 2",
                    Description = "Step 2",
                    Status = TaskOverallStatus.Draft,
                    Priority = 3
                },
                [draft1.Id],
                AuditActors.IdeationAgent,
                "Draft proposed");

            var vm1 = IdeationProposalViewModel.FromProposal(new IdeationProposal("Draft 1", "Step 1", 2, TaskId: draft1.Id));
            var vm2 = IdeationProposalViewModel.FromProposal(new IdeationProposal("Draft 2", "Step 2", 3, DependsOnTitles: ["Draft 1"], TaskId: draft2.Id, DependsOnIds: [draft1.Id]));
            _sessionState.Proposals.Add(vm1);
            _sessionState.Proposals.Add(vm2);

            var cut = Render<Ideation>();
            var dismissButtons = cut.FindAll("button.dismiss-btn");
            Assert.Equal(2, dismissButtons.Count);

            await cut.InvokeAsync(() => dismissButtons[0].Click());

            Assert.Null(await _taskRepository.GetByIdAsync(draft1.Id));
            Assert.Empty(await _taskRepository.GetDependenciesAsync(draft2.Id));
            Assert.Single(_sessionState.Proposals);
            Assert.Same(vm2, _sessionState.Proposals[0]);
            Assert.Empty(vm2.SelectedDependencyIds);
            Assert.Equal((draft1.Id, tempDir, false), Assert.Single(_markdownSync.ArchivedOrCleanedTasks));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task ResetSession_And_SessionSwitch_And_WorkspaceChange_ReleasePreviousSessionAffinity()
    {
        var ws1 = new Workspace { Id = 10, Name = "Workspace One", DefaultBaseBranch = "main" };
        var ws2 = new Workspace { Id = 20, Name = "Workspace Two", DefaultBaseBranch = "main" };

        var conv1 = await _taskRepository.StartIdeationConversationAsync(ws1.Id, title: "Session A");
        var conv2 = await _taskRepository.StartIdeationConversationAsync(ws1.Id, title: "Session B");
        await _taskRepository.CompleteConversationAsync(conv1.Id, StageExecutionStatus.Completed, "Archived A");

        _workspaceState.SetActiveWorkspace(ws1);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.Equal(conv2.Id, _sessionState.ActiveConversationId));
        Assert.Equal(ws1.Id, _sessionState.BoundWorkspaceId);

        // 1. Switch from conv2 to conv1 via dropdown -> releases (ws1.Id, conv2.Id)
        var select = cut.Find("select.session-select");
        await cut.InvokeAsync(() => select.Change(conv1.Id.ToString()));

        Assert.Single(_coordinator.ReleasedSessions);
        Assert.Equal((ws1.Id, conv2.Id), _coordinator.ReleasedSessions[0]);
        Assert.Equal(conv1.Id, _sessionState.ActiveConversationId);

        // 2. Open session actions menu and click Clear Chat (ResetSession) -> releases (ws1.Id, conv1.Id) and starts a new conversation
        _coordinator.ReleasedSessions.Clear();
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        var clearBtn = cut.Find("button.reset-session-btn");
        await cut.InvokeAsync(() => clearBtn.Click());

        Assert.Single(_coordinator.ReleasedSessions);
        Assert.Equal((ws1.Id, conv1.Id), _coordinator.ReleasedSessions[0]);
        var conv3Id = _sessionState.ActiveConversationId;
        Assert.NotNull(conv3Id);
        Assert.NotEqual(conv1.Id, conv3Id.Value);

        // 3. Switch active workspace from ws1 to ws2 -> must release (ws1.Id, conv3Id), NOT (ws2.Id, conv3Id)!
        _coordinator.ReleasedSessions.Clear();
        _workspaceState.SetActiveWorkspace(ws2);

        cut.WaitForAssertion(() =>
        {
            Assert.Contains((ws1.Id, conv3Id.Value), _coordinator.ReleasedSessions);
        });
        Assert.DoesNotContain(_coordinator.ReleasedSessions, s => s.WorkspaceId == ws2.Id && s.ConversationId == conv3Id.Value);

        // 4. Same-workspace metadata update (NotifyWorkspaceUpdated) -> must NOT release the active session on ws2!
        var ws2ConvId = _sessionState.ActiveConversationId;
        Assert.NotNull(ws2ConvId);
        _coordinator.ReleasedSessions.Clear();
        _workspaceState.NotifyWorkspaceUpdated(new Workspace { Id = 20, Name = "Workspace Two Renamed", DefaultBaseBranch = "main", Emoji = "🚀" });

        cut.WaitForAssertion(() => Assert.Equal(ws2.Id, _sessionState.BoundWorkspaceId));
        Assert.Empty(_coordinator.ReleasedSessions);
    }

    [Fact]
    public async Task AgentEditTaskAndReworkPriorities_UpdatesProposalCardsImmediately_AndClearsStaleDependenciesAndAttachments()
    {
        var ws = new Workspace { Id = 60, Name = "LiveSyncRepo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 60;

        var attachmentRepo = Services.GetRequiredService<ITaskAttachmentRepository>();
        var keptAtt = await attachmentRepo.CreateAsync(new TaskAttachment
        {
            WorkspaceId = 60,
            Title = "kept-spec.md",
            SourceRef = "kept-spec.md",
            Sha256 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            ContentKind = TaskAttachmentContentKind.PlainText
        });
        var removedAtt = await attachmentRepo.CreateAsync(new TaskAttachment
        {
            WorkspaceId = 60,
            Title = "removed-spec.md",
            SourceRef = "removed-spec.md",
            Sha256 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            ContentKind = TaskAttachmentContentKind.PlainText
        });

        var draftA = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 60,
                Title = "Task A - Core",
                Description = "Core implementation",
                Status = TaskOverallStatus.Draft,
                Priority = 3
            },
            null,
            AuditActors.IdeationAgent,
            "Draft A");

        var draftB = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 60,
                Title = "Task B - Adapter",
                Description = $"Adapter per @attachment:{keptAtt.Id} and @attachment:{removedAtt.Id}",
                Status = TaskOverallStatus.Draft,
                Priority = 3
            },
            [draftA.Id],
            AuditActors.IdeationAgent,
            "Draft B");
        await attachmentRepo.SetTaskAttachmentLinksAsync(draftB.Id, [keptAtt.Id, removedAtt.Id]);

        var vmA = IdeationProposalViewModel.FromProposal(new IdeationProposal("Task A - Core", "Core implementation", 3, TaskId: draftA.Id));
        var vmB = IdeationProposalViewModel.FromProposal(
            new IdeationProposal(
                "Task B - Adapter",
                draftB.Description,
                3,
                DependsOnTitles: ["Task A - Core"],
                TaskId: draftB.Id,
                DependsOnIds: [draftA.Id],
                AttachmentIds: [keptAtt.Id, removedAtt.Id]));
        _sessionState.Proposals.AddRange([vmA, vmB]);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindComponents<IdeationProposalCard>().Count));

        // Open dependencies accordion on Task B card before agent update to verify live hint disappearance too
        var cardBBefore = cut.FindComponents<IdeationProposalCard>()[1];
        cardBBefore.Find("button.dependency-toggle-btn").Click();
        Assert.NotEmpty(cardBBefore.FindAll(".dependency-implicit-hint"));
        Assert.Contains("removed-spec.md", cardBBefore.Markup);

        var editStarted = new IdeationToolCallInfo("call_edit_1", CanonicalToolNames.EditTask, $"{{\"task_id\":{draftB.Id}}}");
        var editCompleted = editStarted with { Result = $"Task #{draftB.Id} updated.", DurationMs = 20 };
        var reworkStarted = new IdeationToolCallInfo("call_rework_1", CanonicalToolNames.ReworkPriorities, "{}");
        var reworkCompleted = reworkStarted with { Result = $"Priorities updated for 2 task(s): #{draftA.Id}: P3 -> P2; #{draftB.Id}: P3 -> P1.", DurationMs = 15 };

        _coordinator.OnBeforeYieldUpdateAsync = async update =>
        {
            if (update.Kind == IdeationStreamUpdateKind.ToolCallCompleted && update.ToolCall?.ToolCallId == "call_edit_1")
            {
                // Agent reverses dependency direction (A now depends on B; B has none) and removes removedAtt
                draftA.Description = "Core depends on adapter now";
                await _taskRepository.UpdateWithHistoryAsync(draftA, [draftB.Id], AuditActors.IdeationAgent, "Reverse dep");

                draftB.Title = "Task B - Adapter Refined";
                draftB.Description = $"Adapter per @attachment:{keptAtt.Id} only";
                await _taskRepository.UpdateWithHistoryAsync(draftB, Array.Empty<int>(), AuditActors.IdeationAgent, "Clear deps & update desc");
                await attachmentRepo.SetTaskAttachmentLinksAsync(draftB.Id, [keptAtt.Id]);
            }
            else if (update.Kind == IdeationStreamUpdateKind.ToolCallCompleted && update.ToolCall?.ToolCallId == "call_rework_1")
            {
                draftA.Priority = 2;
                draftB.Priority = 1;
                await _taskRepository.UpdateWithHistoryAsync(draftA, null, AuditActors.IdeationAgent, "Reprioritize A");
                await _taskRepository.UpdateWithHistoryAsync(draftB, null, AuditActors.IdeationAgent, "Reprioritize B");
            }
        };

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ToolCallStarted, ToolCall: editStarted),
            new(IdeationStreamUpdateKind.ToolCallCompleted, ToolCall: editCompleted),
            new(IdeationStreamUpdateKind.ToolCallStarted, ToolCall: reworkStarted),
            new(IdeationStreamUpdateKind.ToolCallCompleted, ToolCall: reworkCompleted),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Reversed dependency and reprioritized drafts."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Done", Array.Empty<IdeationProposal>()))
        };

        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Make Task A depend on Task B and clean attachments"));
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        // Verify in-memory proposal view models synchronized authoritatively
        Assert.Equal([draftB.Id], vmA.SelectedDependencyIds);
        Assert.Equal(2, vmA.Priority);
        Assert.Empty(vmA.DependsOnTitles);

        Assert.Equal("Task B - Adapter Refined", vmB.Title);
        Assert.Equal(1, vmB.Priority);
        Assert.Empty(vmB.SelectedDependencyIds);
        Assert.Empty(vmB.DependsOnTitles);
        Assert.Equal([keptAtt.Id], vmB.SelectedAttachmentIds);

        // Verify rendered cards reflect updated state without stale Sequential Dependencies or removed attachment chip
        var cards = cut.FindComponents<IdeationProposalCard>();
        Assert.Equal(2, cards.Count);
        Assert.Equal("Task B - Adapter Refined", cards[1].Find("input.proposal-title-input").GetAttribute("value"));
        Assert.Equal("1", cards[1].Find("select.proposal-priority-select").GetAttribute("value"));
        Assert.Empty(cards[1].FindAll(".dependency-implicit-hint"));
        Assert.Contains("Dependencies (0 selected)", cards[1].Find("button.dependency-toggle-btn").TextContent);
        Assert.Contains("kept-spec.md", cards[1].Markup);
        Assert.DoesNotContain("removed-spec.md", cards[1].Markup);

        // Clicking Add to Backlog on Task B must not restore the removed dependency on Task A
        await cut.InvokeAsync(() => cut.FindComponents<IdeationProposalCard>()[1].Find("button.add-backlog-btn").Click());
        Assert.Empty(await _taskRepository.GetDependenciesAsync(draftB.Id));
        Assert.Equal([draftB.Id], await _taskRepository.GetDependenciesAsync(draftA.Id));
    }

    [Fact]
    public async Task SameTurn_ProposeThenRemoveTask_DoesNotResurrectCancelledProposalOnCompleted()
    {
        var ws = new Workspace { Id = 61, Name = "RemoveSameTurnRepo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 61;

        var keptDraft = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 61,
                Title = "Kept Draft",
                Description = "Stay active",
                Status = TaskOverallStatus.Draft,
                Priority = 2
            },
            null,
            AuditActors.IdeationAgent,
            "Proposed");

        var cancelledDraft = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 61,
                Title = "Obsolete Draft",
                Description = "Will be removed in same turn",
                Status = TaskOverallStatus.Draft,
                Priority = 3
            },
            null,
            AuditActors.IdeationAgent,
            "Proposed");

        var keptProposal = new IdeationProposal("Kept Draft", "Stay active", 2, TaskId: keptDraft.Id);
        var obsoleteProposal = new IdeationProposal("Obsolete Draft", "Will be removed in same turn", 3, TaskId: cancelledDraft.Id);

        var removeStarted = new IdeationToolCallInfo("call_remove_1", CanonicalToolNames.RemoveTask, $"{{\"task_id\":{cancelledDraft.Id}}}");
        var removeCompleted = removeStarted with { Result = $"Task #{cancelledDraft.Id} removed (status Cancelled).", DurationMs = 12 };

        _coordinator.OnBeforeYieldUpdateAsync = async update =>
        {
            if (update.Kind == IdeationStreamUpdateKind.ToolCallCompleted && update.ToolCall?.ToolCallId == "call_remove_1")
            {
                cancelledDraft.Status = TaskOverallStatus.Cancelled;
                await _taskRepository.UpdateWithHistoryAsync(cancelledDraft, Array.Empty<int>(), AuditActors.IdeationAgent, "Cancelled");
            }
        };

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ProposalDiscovered, Proposal: keptProposal),
            new(IdeationStreamUpdateKind.ProposalDiscovered, Proposal: obsoleteProposal),
            new(IdeationStreamUpdateKind.ToolCallStarted, ToolCall: removeStarted),
            new(IdeationStreamUpdateKind.ToolCallCompleted, ToolCall: removeCompleted),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Removed the obsolete draft."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Done", new[] { keptProposal, obsoleteProposal }))
        };

        var cut = Render<Ideation>();

        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Propose and prune"));
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));

        var remaining = Assert.Single(_sessionState.Proposals);
        Assert.Equal(keptDraft.Id, remaining.CreatedTaskId);
        Assert.Equal("Kept Draft", remaining.Title);
        var card = Assert.Single(cut.FindComponents<IdeationProposalCard>());
        Assert.Equal("Kept Draft", card.Find("input.proposal-title-input").GetAttribute("value"));
        Assert.DoesNotContain("Obsolete Draft", cut.Find(".proposals-pane").InnerHtml);
    }

    [Fact]
    public async Task LoadConversationIntoSession_ReconcilesStaleTurnMetadataWithPersistedTask()
    {
        var ws = new Workspace { Id = 62, Name = "RehydrateSyncRepo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);

        var attachmentRepo = Services.GetRequiredService<ITaskAttachmentRepository>();
        var keptAtt = await attachmentRepo.CreateAsync(new TaskAttachment
        {
            WorkspaceId = 62,
            Title = "rehydrate-kept.md",
            SourceRef = "rehydrate-kept.md",
            Sha256 = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
            ContentKind = TaskAttachmentContentKind.PlainText
        });
        var deletedAtt = await attachmentRepo.CreateAsync(new TaskAttachment
        {
            WorkspaceId = 62,
            Title = "rehydrate-deleted.md",
            SourceRef = "rehydrate-deleted.md",
            Sha256 = "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd",
            ContentKind = TaskAttachmentContentKind.PlainText
        });

        var oldDep = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = 62, Title = "Old Prereq", Status = TaskOverallStatus.Draft },
            null,
            AuditActors.IdeationAgent,
            "Prereq");
        var newDep = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = 62, Title = "New Prereq", Status = TaskOverallStatus.Draft },
            null,
            AuditActors.IdeationAgent,
            "New Prereq");

        var editedDraft = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 62,
                Title = "Persisted Refined Title",
                Description = $"Persisted scope with @attachment:{keptAtt.Id}",
                Status = TaskOverallStatus.Draft,
                Priority = 1
            },
            [newDep.Id],
            AuditActors.IdeationAgent,
            "Updated in DB");
        await attachmentRepo.SetTaskAttachmentLinksAsync(editedDraft.Id, [keptAtt.Id]);

        var conv = await _taskRepository.StartIdeationConversationAsync(62, "Rehydrate Sync Session");
        await _taskRepository.AddConversationTurnAsync(conv.Id, StageTurnRole.User, content: "Propose and refine");

        // Turn metadata still holds initial stale AttachmentIds, DependsOnTitles, and DependsOnIds
        var staleMetadata = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new IdeationProposal(
                Title: "Initial Stale Title",
                Description: $"Old scope with @attachment:{keptAtt.Id} and @attachment:{deletedAtt.Id}",
                Priority: 4,
                DependsOnTitles: ["Old Prereq"],
                TaskId: editedDraft.Id,
                DependsOnIds: [oldDep.Id],
                AttachmentIds: [keptAtt.Id, deletedAtt.Id])
        });
        await _taskRepository.AddConversationTurnAsync(
            conv.Id,
            StageTurnRole.Assistant,
            content: "Refined draft task.",
            metadataJson: staleMetadata);

        var cut = Render<Ideation>();

        cut.WaitForAssertion(() =>
        {
            var vm = Assert.Single(_sessionState.Proposals);
            Assert.Equal(editedDraft.Id, vm.CreatedTaskId);
            Assert.Equal("Persisted Refined Title", vm.Title);
            Assert.Equal(1, vm.Priority);
            Assert.Equal([newDep.Id], vm.SelectedDependencyIds);
            Assert.Empty(vm.DependsOnTitles);
            Assert.Equal([keptAtt.Id], vm.SelectedAttachmentIds);
        });

        var card = cut.FindComponent<IdeationProposalCard>();
        card.Find("button.dependency-toggle-btn").Click();
        Assert.Empty(card.FindAll(".dependency-implicit-hint"));
        Assert.Contains("Dependencies (1 selected)", card.Find("button.dependency-toggle-btn").TextContent);
        Assert.Contains("rehydrate-kept.md", card.Markup);
        Assert.DoesNotContain("rehydrate-deleted.md", card.Markup);
    }

    [Fact]
    public async Task AgentRemoveTask_RemovesPromotedProposalCardFromSidebarImmediately()
    {
        var ws = new Workspace { Id = 63, Name = "RemovePromotedRepo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 63;

        var suggestedTask = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 63,
                Title = "Promoted Task To Remove",
                Description = "Added earlier",
                Status = TaskOverallStatus.Suggested,
                Priority = 2
            },
            null,
            AuditActors.User,
            "Promoted");

        var vm = IdeationProposalViewModel.FromProposal(
            new IdeationProposal("Promoted Task To Remove", "Added earlier", 2, TaskId: suggestedTask.Id),
            [suggestedTask]);
        Assert.True(vm.IsAdded);
        _sessionState.Proposals.Add(vm);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<IdeationProposalCard>()));

        var removeStarted = new IdeationToolCallInfo("call_rm_promoted", CanonicalToolNames.RemoveTask, $"{{\"task_id\":{suggestedTask.Id}}}");
        var removeCompleted = removeStarted with { Result = $"Task #{suggestedTask.Id} removed (status Cancelled).", DurationMs = 10 };

        _coordinator.OnBeforeYieldUpdateAsync = async update =>
        {
            if (update.Kind == IdeationStreamUpdateKind.ToolCallCompleted && update.ToolCall?.ToolCallId == "call_rm_promoted")
            {
                suggestedTask.Status = TaskOverallStatus.Cancelled;
                await _taskRepository.UpdateWithHistoryAsync(suggestedTask, Array.Empty<int>(), AuditActors.IdeationAgent, "Cancelled promoted task");
            }
        };

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ToolCallStarted, ToolCall: removeStarted),
            new(IdeationStreamUpdateKind.ToolCallCompleted, ToolCall: removeCompleted),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Cancelled the promoted task."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Done", Array.Empty<IdeationProposal>()))
        };

        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Remove the promoted task"));
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));
        Assert.Empty(_sessionState.Proposals);
        Assert.Empty(cut.FindComponents<IdeationProposalCard>());
        Assert.DoesNotContain("Promoted Task To Remove", cut.Find(".proposals-pane").InnerHtml);
    }

    [Fact]
    public async Task SameTurn_DismissAndDeleteDraft_DoesNotResurrectDeletedProposalOnCompleted()
    {
        var ws = new Workspace { Id = 64, Name = "DismissSameTurnRepo", DefaultBaseBranch = "main" };
        _workspaceState.SetActiveWorkspace(ws);
        _sessionState.BoundWorkspaceId = 64;

        var draftTask = await _taskRepository.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 64,
                Title = "Draft To Dismiss MidTurn",
                Description = "Will be dismissed by user during streaming",
                Status = TaskOverallStatus.Draft,
                Priority = 3
            },
            null,
            AuditActors.IdeationAgent,
            "Proposed");

        var proposal = new IdeationProposal("Draft To Dismiss MidTurn", "Will be dismissed by user during streaming", 3, TaskId: draftTask.Id);
        var readyToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _coordinator.OnBeforeYieldUpdateAsync = async update =>
        {
            if (update.Kind == IdeationStreamUpdateKind.Completed)
            {
                await readyToComplete.Task;
            }
        };

        _coordinator.StreamUpdatesToYield = new List<IdeationStreamUpdate>
        {
            new(IdeationStreamUpdateKind.ProposalDiscovered, Proposal: proposal),
            new(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Proposed a draft task."),
            new(IdeationStreamUpdateKind.Completed, FinalResult: new IdeationResult("Done", new[] { proposal }))
        };

        var cut = Render<Ideation>();

        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Propose a draft"));
        var sendTask = cut.InvokeAsync(() => cut.Find("button.send-btn").Click());

        // Wait until the proposal card is rendered, then dismiss it (purges draft from DB and removes card)
        cut.WaitForAssertion(() => Assert.Single(cut.FindComponents<IdeationProposalCard>()));
        await cut.InvokeAsync(() => cut.Find("button.dismiss-btn").Click());
        cut.WaitForAssertion(() => Assert.Empty(_sessionState.Proposals));
        Assert.Null(await _taskRepository.GetByIdAsync(draftTask.Id));

        // Let the stream emit Completed containing the stale proposal list and verify it stays gone
        readyToComplete.SetResult();
        await sendTask;

        cut.WaitForAssertion(() => Assert.Equal(2, _sessionState.Messages.Count));
        Assert.Empty(_sessionState.Proposals);
        Assert.Empty(cut.FindComponents<IdeationProposalCard>());
        Assert.DoesNotContain("Draft To Dismiss MidTurn", cut.Find(".proposals-pane").InnerHtml);
    }
}

public class MockTaskMarkdownSyncService : ITaskMarkdownSyncService
{
    public List<ForgeTask> SyncedTasks { get; } = new();
    public List<(ForgeTask Task, string WorkspacePath, IReadOnlyList<int>? Dependencies)> SyncTaskCalls { get; } = new();
    public List<(int TaskId, string WorkspacePath, bool Archive)> ArchivedOrCleanedTasks { get; } = new();

    public Task<string> SyncTaskToDiskAsync(ForgeTask task, string workspacePath, IReadOnlyList<int>? dependencies = null, string? agentProfileId = null, CancellationToken cancellationToken = default)
    {
        SyncedTasks.Add(task);
        SyncTaskCalls.Add((task, workspacePath, dependencies));
        return Task.FromResult(Path.Combine(workspacePath, $"task-{task.Id}.md"));
    }

    public string GenerateMarkdown(ForgeTask task, IReadOnlyList<int>? dependencies = null, string? agentProfileId = null) => string.Empty;
    public (TaskFrontmatter Frontmatter, string Body) ParseMarkdown(string markdownContent) => (new TaskFrontmatter(), string.Empty);
    public string ComputeContentHash(string content) => string.Empty;
    public void SuppressContentHash(string content) { }
    public Task ProcessFileContentAsync(string filePath, string content, int workspaceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ProcessFileChangedAsync(string filePath, int workspaceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ArchiveOrCleanupTaskFileAsync(ForgeTask task, string workspacePath, bool archive = true, CancellationToken cancellationToken = default)
    {
        ArchivedOrCleanedTasks.Add((task.Id, workspacePath, archive));
        return Task.CompletedTask;
    }
    public void StartWatching(int workspaceId, string workspacePath) { }
    public void StopWatching(int workspaceId) { }
    public void Dispose() { }
}
