using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Services;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class Step1259IdeationModelPickerAndSessionManagementTests : BunitContext
{
    private static readonly IReadOnlyList<AvailableModelInfo> OpenRouterSampleModels =
    [
        new(
            ModelId: "anthropic/claude-sonnet-4",
            DisplayName: "Claude Sonnet 4",
            ContextWindowTokens: 200_000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            SupportsVision: true,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true),
        new(
            ModelId: "openai/gpt-4o",
            DisplayName: "GPT-4o",
            ContextWindowTokens: 128_000,
            ProviderType: LlmProviderType.OpenAiCompatible,
            SupportsVision: true,
            SupportsTextInput: true,
            SupportsTextOutput: true,
            SupportsTools: true),
        new(
            ModelId: "openai/text-embedding-3-large",
            DisplayName: "Text Embedding 3 Large",
            ContextWindowTokens: 8_192,
            ProviderType: LlmProviderType.OpenAiCompatible,
            SupportsVision: false,
            SupportsTextInput: true,
            SupportsTextOutput: false,
            SupportsTools: false)
    ];

    private sealed class TestFixture
    {
        public InMemoryTaskRepository TaskRepo { get; } = new();
        public InMemoryWorkflowRepository WorkflowRepo { get; } = new();
        public InMemoryWorkspaceRepository WorkspaceRepo { get; } = new();
        public MockIdeationConversationCoordinator Coordinator { get; }
        public WorkspaceStateService WorkspaceState { get; } = new();
        public ToastService ToastService { get; } = TestServices.CreateToastService();
        public Mock<ILlmModelCatalogService> CatalogMock { get; } = new();
        public Mock<IAttachmentUiService> AttachmentUiMock { get; } = new();
        public IdeationSessionState Session { get; }

        public TestFixture(
            IReadOnlyList<AvailableModelInfo>? catalogModels = null,
            Exception? catalogException = null)
        {
            Coordinator = new MockIdeationConversationCoordinator(TaskRepo);
            if (catalogException != null)
            {
                CatalogMock.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
                    .ThrowsAsync(catalogException);
            }
            else
            {
                CatalogMock.Setup(m => m.GetAvailableModelsAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(catalogModels ?? Array.Empty<AvailableModelInfo>());
            }

            AttachmentUiMock.Setup(a => a.LoadWorkspaceAttachmentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<TaskAttachment>());
            AttachmentUiMock.Setup(a => a.EvaluateIdeationVisionAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int _, string? modelOverride, CancellationToken _) =>
                {
                    var effective = modelOverride ?? "default-text-model";
                    var supportsVision = effective.Contains("vision", StringComparison.OrdinalIgnoreCase)
                        || effective.Contains("claude", StringComparison.OrdinalIgnoreCase)
                        || effective.Contains("gpt-4o", StringComparison.OrdinalIgnoreCase);
                    return new VisionCapabilityStatus(supportsVision, effective, false, null);
                });

            Session = TestServices.CreateIdeationSessionState(
                coordinator: Coordinator,
                taskRepository: TaskRepo,
                workflowRepository: WorkflowRepo,
                attachmentUiService: AttachmentUiMock.Object,
                modelCatalogService: CatalogMock.Object);
        }

        public void Register(BunitServiceProvider services)
        {
            services.AddSingleton(WorkspaceState);
            services.AddSingleton<ITaskRepository>(TaskRepo);
            services.AddSingleton<IWorkflowRepository>(WorkflowRepo);
            services.AddSingleton<IWorkspaceRepository>(WorkspaceRepo);
            services.AddSingleton<IIdeationConversationCoordinator>(Coordinator);
            services.AddSingleton(ToastService);
            services.AddSingleton(Session);
            services.AddSingleton(CatalogMock.Object);
            services.AddSingleton(AttachmentUiMock.Object);
            TestServices.AddDefaultWebUiServices(services);
        }
    }

    // -------------------------------------------------------------------------
    // Pure Helper Unit Tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("  qwen3:32b  ", "qwen3:32b")]
    public void NormalizeModelOverride_NormalizesBlankToNullAndTrims(string? input, string? expected)
    {
        Assert.Equal(expected, IdeationSessionManagementHelper.NormalizeModelOverride(input));
    }

    [Fact]
    public void ShouldUseManualModelInput_HandlesEmptyFailureAndCustomToggle()
    {
        Assert.True(IdeationSessionManagementHelper.ShouldUseManualModelInput(Array.Empty<AvailableModelInfo>(), false, false));
        Assert.True(IdeationSessionManagementHelper.ShouldUseManualModelInput(OpenRouterSampleModels, true, false));
        Assert.True(IdeationSessionManagementHelper.ShouldUseManualModelInput(OpenRouterSampleModels, false, true));
        Assert.False(IdeationSessionManagementHelper.ShouldUseManualModelInput(OpenRouterSampleModels, false, false));
    }

    [Fact]
    public void TryValidateSessionTitle_EnforcesNonEmptyAndMaxLength()
    {
        Assert.False(IdeationSessionManagementHelper.TryValidateSessionTitle(null, out _, out var errNull));
        Assert.False(string.IsNullOrWhiteSpace(errNull));

        Assert.False(IdeationSessionManagementHelper.TryValidateSessionTitle("   ", out _, out var errBlank));
        Assert.False(string.IsNullOrWhiteSpace(errBlank));

        var tooLong = new string('x', Conversation.MaxTitleLength + 1);
        Assert.False(IdeationSessionManagementHelper.TryValidateSessionTitle(tooLong, out _, out var errLong));
        Assert.Contains(Conversation.MaxTitleLength.ToString(), errLong);

        var maxValid = new string('m', Conversation.MaxTitleLength);
        Assert.True(IdeationSessionManagementHelper.TryValidateSessionTitle($"  {maxValid}  ", out var normalizedMax, out var errMax));
        Assert.Null(errMax);
        Assert.Equal(maxValid, normalizedMax);
    }

    [Fact]
    public void FormatSessionOptionLabel_IncludesStatusIconTitleTimestampAndTurnCount()
    {
        var started = new DateTime(2026, 12, 19, 14, 20, 0, DateTimeKind.Utc);
        var conv = new Conversation
        {
            Id = 12,
            Title = "Auth refactor",
            Status = StageExecutionStatus.Running,
            StartedAt = started
        };

        var label = IdeationSessionManagementHelper.FormatSessionOptionLabel(conv, 6);
        var expectedTime = started.ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"🟢 Auth refactor · {expectedTime} (6 turns)", label);

        var singleLabel = IdeationSessionManagementHelper.FormatSessionOptionLabel(conv.WithStatus(StageExecutionStatus.Completed), 1);
        Assert.StartsWith("📁 Auth refactor", singleLabel);
        Assert.EndsWith("(1 turn)", singleLabel);

        var untitled = new Conversation { Id = 7, Title = " ", Status = StageExecutionStatus.Completed, StartedAt = started };
        Assert.Contains("Session #7", IdeationSessionManagementHelper.FormatSessionOptionLabel(untitled, 0));
        Assert.EndsWith("(0 turns)", IdeationSessionManagementHelper.FormatSessionOptionLabel(untitled, 0));

        var longTitle = new Conversation
        {
            Id = 8,
            Title = new string('A', 80),
            Status = StageExecutionStatus.Completed,
            StartedAt = started
        };
        var truncated = IdeationSessionManagementHelper.FormatSessionOptionLabel(longTitle, 2);
        Assert.Contains("…", truncated);
    }

    [Fact]
    public void BuildDraftStorageKey_SeparatesSavedAndUnsavedSessions()
    {
        Assert.Equal("ncf.ideation.draft:5:12", IdeationSessionManagementHelper.BuildDraftStorageKey(5, 12));
        Assert.Equal("ncf.ideation.draft:5:new", IdeationSessionManagementHelper.BuildDraftStorageKey(5, null));
    }

    // -------------------------------------------------------------------------
    // IdeationSessionState Unit Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SessionState_RenameAndDelete_EnforceGuardsAndMissingSessionErrors()
    {
        var fixture = new TestFixture(OpenRouterSampleModels);
        var ws = new Workspace { Id = 901, Name = "State WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);
        var conv1 = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Session One");
        var conv2 = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Session Two");
        await fixture.TaskRepo.AddConversationTurnAsync(conv1.Id, StageTurnRole.User, content: "Hello");

        var toasts = new List<(string Title, string Message, ToastLevel Level)>();
        fixture.Session.OnNotification += (t, m, l) => toasts.Add((t, m, l));

        await fixture.Session.ReloadWorkspaceContextAsync(ws, null, null);
        fixture.Session.SetDraftText(ws.Id, conv2.Id, "Unsent draft");
        Assert.Equal(conv2.Id, fixture.Session.ActiveConversationId);

        // Guard while generating
        fixture.Session.IsGenerating = true;
        Assert.False(await fixture.Session.RenameSessionAsync(ws.Id, conv2.Id, "Blocked"));
        Assert.False((await fixture.Session.DeleteSessionAsync(ws.Id, conv2.Id)).Deleted);
        fixture.Session.IsGenerating = false;

        // Invalid rename rejected
        Assert.False(await fixture.Session.RenameSessionAsync(ws.Id, conv2.Id, "   "));
        Assert.Equal("Session Two", fixture.Session.ActiveConversationTitle);

        // Valid rename persisted
        Assert.True(await fixture.Session.RenameSessionAsync(ws.Id, conv2.Id, "  Renamed Two  "));
        Assert.Equal("Renamed Two", fixture.Session.ActiveConversationTitle);
        Assert.Contains(fixture.Session.WorkspaceSessions, s => s.Id == conv2.Id && s.Title == "Renamed Two");

        // Missing session surfaces error toast (ConversationNotFoundException)
        Assert.False(await fixture.Session.RenameSessionAsync(ws.Id, 9999, "Ghost"));
        Assert.Contains(toasts, t => t.Title == "Session Not Found" && t.Level == ToastLevel.Error);
        Assert.False((await fixture.Session.DeleteSessionAsync(ws.Id, 9999)).Deleted);

        // Delete active conv2 -> clears draft and switches to conv1
        var (deleted2, nextAfter2) = await fixture.Session.DeleteSessionAsync(ws.Id, conv2.Id);
        Assert.True(deleted2);
        Assert.Equal(conv1.Id, nextAfter2);
        Assert.Equal(string.Empty, fixture.Session.GetDraftText(ws.Id, conv2.Id));
        Assert.DoesNotContain(fixture.Session.WorkspaceSessions, s => s.Id == conv2.Id);
        Assert.Equal(1, fixture.Session.GetSessionTurnCount(conv1.Id));

        // Delete last remaining conv1 -> fresh empty state
        var (deleted1, nextAfter1) = await fixture.Session.DeleteSessionAsync(ws.Id, conv1.Id);
        Assert.True(deleted1);
        Assert.Null(nextAfter1);
        Assert.Empty(fixture.Session.WorkspaceSessions);
        Assert.Null(fixture.Session.ActiveConversationId);
        Assert.Equal(ws.Id, fixture.Session.BoundWorkspaceId);
    }

    [Fact]
    public async Task SessionState_ModelOverride_NormalizesBlankAndRefreshesVisionStatus()
    {
        var fixture = new TestFixture(OpenRouterSampleModels);
        var ws = new Workspace { Id = 902, Name = "Vision WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);

        await fixture.Session.ReloadWorkspaceContextAsync(ws, null, null);
        Assert.NotNull(fixture.Session.ActiveVisionStatus);
        Assert.False(fixture.Session.ActiveVisionStatus!.SupportsVision);

        await fixture.Session.SetModelOverrideAsync("anthropic/claude-sonnet-4");
        Assert.Equal("anthropic/claude-sonnet-4", fixture.Session.SelectedModelOverride);
        Assert.True(fixture.Session.ActiveVisionStatus!.SupportsVision);

        await fixture.Session.SetModelOverrideAsync("   ");
        Assert.Null(fixture.Session.SelectedModelOverride);
        Assert.False(fixture.Session.ActiveVisionStatus!.SupportsVision);
    }

    // -------------------------------------------------------------------------
    // bUnit Component Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task IdeationPage_CatalogModelPicker_RendersOptGroupsPreservesCustomIdAndTogglesManualFallback()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var fixture = new TestFixture(OpenRouterSampleModels);
        var ws = new Workspace { Id = 903, Name = "Catalog WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);
        fixture.WorkspaceState.SetActiveWorkspace(ws);
        var conv = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Picker Chat");
        await fixture.Coordinator.UpdateSessionOptionsAsync(ws.Id, conv.Id, new IdeationSessionOptions(ModelOverride: "custom/local-model:7b"));
        fixture.Register(Services);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.NotNull(fixture.Session.ActiveConversationId));

        await cut.InvokeAsync(() => cut.Find("button.prompt-config-toggle-btn").Click());

        // Catalog select + optgroups + default option + preserved custom model ID
        var select = cut.Find("select#ideation-model-override-input");
        var options = select.QuerySelectorAll("option");
        Assert.Contains(options, o => o.GetAttribute("value") == "" && o.TextContent.Contains("Workspace profile default"));
        Assert.Contains(options, o => o.GetAttribute("value") == "custom/local-model:7b" && o.TextContent.Contains("(Configured)"));
        Assert.Contains(options, o => o.GetAttribute("value") == "anthropic/claude-sonnet-4");
        Assert.NotEmpty(select.QuerySelectorAll("optgroup"));

        // Selecting a vision-capable model refreshes the vision capability badge
        await cut.InvokeAsync(() => cut.Find("select#ideation-model-override-input").Change("anthropic/claude-sonnet-4"));
        Assert.Equal("anthropic/claude-sonnet-4", fixture.Session.SelectedModelOverride);
        Assert.True(fixture.Session.ActiveVisionStatus?.SupportsVision);
        Assert.Contains("vision-capability-badge", cut.Markup);

        // Selecting default clears override and refreshes vision status back to false
        await cut.InvokeAsync(() => cut.Find("select#ideation-model-override-input").Change(""));
        Assert.Null(fixture.Session.SelectedModelOverride);
        Assert.False(fixture.Session.ActiveVisionStatus?.SupportsVision);

        // Toggle manual custom entry input
        await cut.InvokeAsync(() => cut.Find("#ideation-model-override-mode-btn").Click());
        var manualInput = cut.Find("input#ideation-model-override-input");
        Assert.NotNull(manualInput);
        await cut.InvokeAsync(() => manualInput.Change("manual/endpoint-model"));
        Assert.Equal("manual/endpoint-model", fixture.Session.SelectedModelOverride);
    }

    [Fact]
    public async Task IdeationPage_CatalogFailure_FallsBackToManualInputWithHint()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var fixture = new TestFixture(catalogException: new HttpRequestException("Gateway offline"));
        var ws = new Workspace { Id = 904, Name = "Offline WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);
        fixture.WorkspaceState.SetActiveWorkspace(ws);
        fixture.Register(Services);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.NotNull(fixture.Session.ActiveConversationId));
        await cut.InvokeAsync(() => cut.Find("button.prompt-config-toggle-btn").Click());

        Assert.True(fixture.Session.ModelCatalogLoadFailed);
        Assert.NotNull(cut.Find("input#ideation-model-override-input"));
        Assert.NotNull(cut.Find("#ideation-model-override-fallback-hint"));
        Assert.NotNull(cut.Find("#ideation-model-override-retry-btn"));
    }

    [Fact]
    public async Task IdeationPage_RenameAndDeleteControls_RespectGeneratingGuardAndConfirmNonEmptyDelete()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var fixture = new TestFixture(OpenRouterSampleModels);
        var ws = new Workspace { Id = 905, Name = "Session Mgmt WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);
        var older = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Older Chat");
        await fixture.TaskRepo.AddConversationTurnAsync(older.Id, StageTurnRole.User, content: "First");
        var active = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Active Chat");
        await fixture.TaskRepo.AddConversationTurnAsync(active.Id, StageTurnRole.User, content: "Hello");
        await fixture.TaskRepo.AddConversationTurnAsync(active.Id, StageTurnRole.Assistant, content: "Hi there");
        fixture.WorkspaceState.SetActiveWorkspace(ws);
        fixture.Register(Services);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.Equal(active.Id, fixture.Session.ActiveConversationId));

        // Enriched session dropdown label includes turn counts
        var sessionOptions = cut.FindAll("select.session-select option");
        Assert.Contains(sessionOptions, o => o.TextContent.Contains("Active Chat") && o.TextContent.Contains("(2 turns)"));
        Assert.Contains(sessionOptions, o => o.TextContent.Contains("Older Chat") && o.TextContent.Contains("(1 turn)"));

        // Disabled while IsGenerating (inside session actions menu)
        fixture.Session.IsGenerating = true;
        cut.Render();
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        Assert.True(cut.Find("#ideation-rename-session-btn").HasAttribute("disabled"));
        Assert.True(cut.Find("#ideation-delete-session-btn").HasAttribute("disabled"));
        fixture.Session.IsGenerating = false;
        cut.Render();

        // Inline rename validation rejects blank title, then saves valid title
        await cut.InvokeAsync(() => cut.Find("#ideation-rename-session-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-rename-session-input").Input("   "));
        await cut.InvokeAsync(() => cut.Find("#ideation-rename-session-save-btn").Click());
        Assert.NotNull(cut.Find("#ideation-rename-session-error"));

        await cut.InvokeAsync(() => cut.Find("#ideation-rename-session-input").Input("Renamed Discovery"));
        await cut.InvokeAsync(() => cut.Find("#ideation-rename-session-save-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Renamed Discovery", fixture.Session.ActiveConversationTitle);
            Assert.Contains("Renamed Discovery", cut.Find("select.session-select").TextContent);
        });

        // Delete non-empty session shows confirmation modal; Escape and Cancel both keep it
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-btn").Click());
        Assert.NotNull(cut.Find(".session-delete-modal-dialog"));
        await cut.InvokeAsync(() => cut.Find(".session-delete-modal-overlay").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" }));
        Assert.Empty(cut.FindAll(".session-delete-modal-dialog"));
        Assert.Equal(active.Id, fixture.Session.ActiveConversationId);

        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-btn").Click());
        Assert.NotNull(cut.Find(".session-delete-modal-dialog"));
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-cancel-btn").Click());
        Assert.Empty(cut.FindAll(".session-delete-modal-dialog"));
        Assert.Equal(active.Id, fixture.Session.ActiveConversationId);

        // Confirm delete removes session and switches to older session
        await cut.InvokeAsync(() => cut.Find("#ideation-session-actions-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-btn").Click());
        await cut.InvokeAsync(() => cut.Find("#ideation-delete-session-confirm-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(older.Id, fixture.Session.ActiveConversationId);
            Assert.DoesNotContain("Renamed Discovery", cut.Find("select.session-select").TextContent);
        });
    }

    [Fact]
    public async Task IdeationPage_ComposerDrafts_PersistAcrossSessionSwitchesAndClearOnSuccessfulSendOnly()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var fixture = new TestFixture(OpenRouterSampleModels);
        var ws = new Workspace { Id = 906, Name = "Draft WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);
        var convA = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Session A");
        var convB = await fixture.TaskRepo.StartIdeationConversationAsync(ws.Id, "Session B");
        fixture.WorkspaceState.SetActiveWorkspace(ws);
        fixture.Register(Services);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.Equal(convB.Id, fixture.Session.ActiveConversationId));

        // Type draft in session B
        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Half-written B prompt"));
        Assert.Equal("Half-written B prompt", fixture.Session.GetDraftText(ws.Id, convB.Id));

        // Switch to session A -> empty composer, apply preset prompt -> saved under A
        await cut.InvokeAsync(() => cut.Find("select.session-select").Change(convA.Id.ToString()));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(convA.Id, fixture.Session.ActiveConversationId);
            Assert.Equal(string.Empty, cut.Find("textarea.chat-textarea").GetAttribute("value"));
        });

        await cut.InvokeAsync(() => cut.Find("button.prompt-chip").Click());
        var presetDraft = fixture.Session.GetDraftText(ws.Id, convA.Id);
        Assert.False(string.IsNullOrWhiteSpace(presetDraft));

        // Switch back to session B -> draft B restored!
        await cut.InvokeAsync(() => cut.Find("select.session-select").Change(convB.Id.ToString()));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(convB.Id, fixture.Session.ActiveConversationId);
            Assert.Equal("Half-written B prompt", cut.Find("textarea.chat-textarea").GetAttribute("value"));
        });

        // Failed send must keep draft intact!
        fixture.Coordinator.SynchronousStartException = new InvalidOperationException("Boom");
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Half-written B prompt", fixture.Session.GetDraftText(ws.Id, convB.Id));
            Assert.Equal("Half-written B prompt", cut.Find("textarea.chat-textarea").GetAttribute("value"));
        });

        // Successful send clears draft automatically!
        fixture.Coordinator.SynchronousStartException = null;
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(string.Empty, fixture.Session.GetDraftText(ws.Id, convB.Id));
            Assert.Equal(string.Empty, cut.Find("textarea.chat-textarea").GetAttribute("value"));
        });
    }

    [Fact]
    public async Task SessionState_DeleteFailure_ReattachesActiveStreamSubscription()
    {
        var failingCoordinator = new Mock<IIdeationConversationCoordinator>();
        var conv = new Conversation
        {
            Id = 55,
            WorkspaceId = 907,
            ConversationType = ConversationType.Ideation,
            Title = "Protected Session",
            Status = StageExecutionStatus.Running,
            StartedAt = DateTime.UtcNow
        };
        var subscribeCount = 0;

        failingCoordinator.Setup(c => c.GetWorkspaceConversationsAsync(907, It.IsAny<CancellationToken>()))
            .ReturnsAsync([conv]);
        failingCoordinator.Setup(c => c.GetWorkspaceConversationTurnCountsAsync(907, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, int> { [conv.Id] = 1 });
        failingCoordinator.Setup(c => c.GetOrCreateActiveConversationAsync(907, It.IsAny<IdeationSessionOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IdeationSessionHandle(conv, InFlightTurn: null));
        failingCoordinator.Setup(c => c.LoadConversationAsync(907, conv.Id, It.IsAny<IdeationSessionOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IdeationSessionHandle(conv, InFlightTurn: null));
        failingCoordinator.Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns(() =>
            {
                subscribeCount++;
                return new IdeationStreamSubscription(null, () => { });
            });
        failingCoordinator.Setup(c => c.IsConversationGenerating(conv.Id))
            .Returns(false);
        failingCoordinator.Setup(c => c.DeleteConversationAsync(907, conv.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ShowcaseReadOnlyOperationException("Read only"));

        var session = TestServices.CreateIdeationSessionState(
            coordinator: failingCoordinator.Object,
            modelCatalogService: TestServices.CreateEmptyModelCatalogService());
        var ws = new Workspace { Id = 907, Name = "Showcase WS", DefaultBaseBranch = "main" };

        await session.ReloadWorkspaceContextAsync(ws, null, null);
        Assert.Equal(conv.Id, session.ActiveConversationId);
        var subsBeforeDelete = subscribeCount;

        var (deleted, nextId) = await session.DeleteSessionAsync(ws.Id, conv.Id);

        Assert.False(deleted);
        Assert.Equal(conv.Id, nextId);
        Assert.True(subscribeCount > subsBeforeDelete, "Active stream subscription must be restored when delete fails.");
    }

    [Fact]
    public async Task IdeationPage_UnsavedSessionDraft_MovesOnPostCreateFailureAndClearsOnSend()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var fixture = new TestFixture(OpenRouterSampleModels);
        var ws = new Workspace { Id = 908, Name = "Unsaved Draft WS", DefaultBaseBranch = "main" };
        await fixture.WorkspaceRepo.CreateAsync(ws);
        fixture.WorkspaceState.SetActiveWorkspace(ws);
        fixture.Register(Services);

        var cut = Render<Ideation>();
        cut.WaitForAssertion(() => Assert.NotNull(fixture.Session.ActiveConversationId));

        // Simulate returning to an unsaved session (ActiveConversationId == null)
        fixture.Session.Reset();
        fixture.Session.BoundWorkspaceId = ws.Id;
        await cut.InvokeAsync(() => cut.Render());

        await cut.InvokeAsync(() => cut.Find("textarea.chat-textarea").Input("Brand new prompt"));
        Assert.Equal("Brand new prompt", fixture.Session.GetDraftText(ws.Id, null));

        // First send creates a real conversation, then StartTurnAsync fails -> draft moves to new conv ID and null key clears
        fixture.Coordinator.SynchronousStartException = new InvalidOperationException("Turn failed");
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(fixture.Session.ActiveConversationId);
            Assert.Equal(string.Empty, fixture.Session.GetDraftText(ws.Id, null));
            Assert.Equal("Brand new prompt", fixture.Session.GetDraftText(ws.Id, fixture.Session.ActiveConversationId));
        });

        // Second send succeeds -> clears real conversation draft
        var createdConvId = fixture.Session.ActiveConversationId!.Value;
        fixture.Coordinator.SynchronousStartException = null;
        await cut.InvokeAsync(() => cut.Find("button.send-btn").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(string.Empty, fixture.Session.GetDraftText(ws.Id, null));
            Assert.Equal(string.Empty, fixture.Session.GetDraftText(ws.Id, createdConvId));
        });
    }
}

file static class ConversationTestExtensions
{
    public static Conversation WithStatus(this Conversation source, StageExecutionStatus status) => new()
    {
        Id = source.Id,
        Title = source.Title,
        Status = status,
        StartedAt = source.StartedAt
    };
}
