using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Agents.ExternalProcess;
using NightCodeForge.Agents.Tests.Fixtures;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Agents.Tools.EditorConfig;
using NightCodeForge.Agents.Transcripts;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Filtering;

namespace NightCodeForge.Agents.Tests.Security;

public sealed class Step1185AgentsSecretRedactionTests : IDisposable
{
    private readonly string _tempDir;

    public Step1185AgentsSecretRedactionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1185-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class SplitDeltaChatClient(IReadOnlyList<string> deltas) : IChatClient
    {
        public ChatClientMetadata Metadata => new("SplitDeltaClient");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Concat(deltas))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var delta in deltas)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, delta);
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task SessionTranscriptService_RedactsSecretsAcrossMetadataEntriesAndModelCalls_WhileKeepingCodeIntact()
    {
        var transcriptDir = Path.Combine(_tempDir, "transcripts");
        var service = new SessionTranscriptService(transcriptDir, SecretRedactor.CreatePatternOnly());

        var normalCSharp = "public sealed class AuthService { public string Header => \"Authorization\"; }";
        var metadata = new TranscriptMetadata(
            TaskId: 42,
            StageId: StandardStageIds.Implementation,
            AgentProfile: "coder",
            ModelName: "test-model",
            DurationMs: 1200,
            Metrics: new AgentRunMetrics(1200, 100, 50, 150),
            Optimizations: new LocalOptimizationFlags(),
            Status: AgentRunStatus.Completed,
            SystemPrompt: "Authorization: Bearer sys_prompt_secret_123456\n" + normalCSharp,
            MafConfiguration: "Endpoint=https://user:pass987@llm.internal/v1",
            ModelCalls:
            [
                new ModelCallSnapshot(
                    Index: 1,
                    Timestamp: DateTime.UtcNow,
                    TotalMessages: 1,
                    UnchangedPrefixCount: 0,
                    HistoryRewritten: false,
                    OptionsSummary: "key=sk-proj-modelOptionSecret12345678",
                    InstructionsChanged: true,
                    Instructions: "OPENAI_API_KEY=env-instr-secret-999",
                    ToolsChanged: true,
                    ToolCount: 1,
                    Tools: [new ToolSchemaSnapshot("bash", "Executes command with ghp_toolSchemaPat1234567890", "{}")],
                    Messages: [new ModelCallMessage("user", "Server=db;Password=modelMsgPassword123;Encrypt=True")])
            ]);

        var entries = new List<TranscriptEntry>
        {
            new(DateTime.UtcNow, "USER", "Check .env: GITHUB_TOKEN=ghp_userEntryPat1234567890"),
            new(DateTime.UtcNow.AddSeconds(1), "TOOL", "Invoke bash", "bash", "{\"cmd\":\"echo sk-or-v1-argSecret1234567890\"}"),
            new(DateTime.UtcNow.AddSeconds(2), "TOOL_RESULT", "POSTGRES_PASSWORD=pgSecretResult999\n" + normalCSharp, "bash", ToolResult: "Bearer toolResultBearer987654321")
        };

        var savedPath = await service.SaveTranscriptAsync(metadata, entries);
        var markdown = await File.ReadAllTextAsync(savedPath);

        Assert.DoesNotContain("sys_prompt_secret_123456", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("pass987", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-modelOptionSecret12345678", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("env-instr-secret-999", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_toolSchemaPat1234567890", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("modelMsgPassword123", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_userEntryPat1234567890", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-or-v1-argSecret1234567890", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("pgSecretResult999", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("toolResultBearer987654321", markdown, StringComparison.Ordinal);

        Assert.Contains(normalCSharp, markdown, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HarnessActivityRecorder_AcpPath_RedactsBroadcastTurnsAndSavedTranscript()
    {
        var streamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
        var repo = new InMemoryTaskRepository();
        var transcriptDir = Path.Combine(_tempDir, "acp-transcripts");
        var transcriptService = new SessionTranscriptService(transcriptDir, SecretRedactor.CreatePatternOnly());
        var recorder = new HarnessActivityRecorder(
            streamer,
            transcriptService,
            repo,
            SecretRedactor.CreatePatternOnly(),
            NullLogger<HarnessActivityRecorder>.Instance);

        var broadcastEvents = new List<AgentActivityEvent>();
        using var subCts = new CancellationTokenSource();
        var subTask = Task.Run(async () =>
        {
            await foreach (var evt in streamer.SubscribeAsync(taskId: 9, cancellationToken: subCts.Token))
            {
                broadcastEvents.Add(evt);
                if (evt.Kind == AgentActivityKind.TurnCompleted)
                {
                    break;
                }
            }
        });

        while (streamer.ActiveSubscriptionsCount == 0)
        {
            await Task.Delay(5);
        }

        var context = new AgentSessionContext
        {
            ForgeTask = new ForgeTask { Id = 9, WorkspaceId = 1, Title = "ACP Secret Test", Description = "Desc" },
            Workspace = new Workspace { Id = 1, Name = "WS", RepositoryPath = _tempDir },
            Profile = new AgentProfile { Id = "acp", Name = "ACP", ModelName = "gemini", HarnessId = StandardHarnessIds.Acp },
            StageId = StandardStageIds.Implementation
        };

        const string sessionId = "acp-sess-1";
        await recorder.RecordUserTurnAsync(sessionId, StandardHarnessIds.Acp, context, "Prompt with sk-proj-acpPromptSecret123456", CancellationToken.None);
        await recorder.RecordToolCallTurnAsync(sessionId, "bash", "{\"command\":\"env\"}", "call-1", CancellationToken.None);
        await recorder.RecordToolResultTurnAsync(sessionId, "bash", "ANTHROPIC_API_KEY=sk-ant-api03-acpToolSecret987654", isError: false, "call-1", 12, CancellationToken.None);
        await recorder.RecordAssistantTurnAsync(sessionId, "Assistant saw ghp_acpAssistantPat1234567890", "Thinking about Bearer acpThinkToken12345678", CancellationToken.None);

        await recorder.BroadcastAsync(sessionId, 9, StandardStageIds.Implementation, AgentActivityKind.ToolCompleted, "Tool output: OPENAI_API_KEY=sk-proj-acpBroadcastKey123456", CancellationToken.None);
        await recorder.BroadcastAsync(sessionId, 9, StandardStageIds.Implementation, AgentActivityKind.TurnCompleted, "Done with AKIAIOSFODNN7EXAMPLE", CancellationToken.None);

        await recorder.SaveTranscriptAsync(
            StandardHarnessIds.Acp,
            context,
            _tempDir,
            "Prompt with sk-proj-acpPromptSecret123456",
            "Summary with ghp_acpSummaryPat1234567890",
            elapsedMs: 100,
            promptTokens: 20,
            completionTokens: 10,
            AgentRunStatus.Completed,
            CancellationToken.None,
            sessionId: sessionId,
            cachedInputTokens: null);

        await subTask.WaitAsync(TimeSpan.FromSeconds(5));

        var conversations = await repo.GetConversationsAsync(9);
        var conv = Assert.Single(conversations);
        var fullConv = await repo.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(fullConv);
        Assert.DoesNotContain("ghp_acpSummaryPat1234567890", fullConv!.Summary ?? string.Empty, StringComparison.Ordinal);

        var allTurnText = string.Join("\n", fullConv.Turns.Select(t => $"{t.Content}\n{t.ThinkingTrace}\n{t.ToolArguments}\n{t.ToolResult}"));
        Assert.DoesNotContain("sk-proj-acpPromptSecret123456", allTurnText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-api03-acpToolSecret987654", allTurnText, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_acpAssistantPat1234567890", allTurnText, StringComparison.Ordinal);
        Assert.DoesNotContain("acpThinkToken12345678", allTurnText, StringComparison.Ordinal);

        Assert.All(broadcastEvents, e =>
        {
            Assert.DoesNotContain("sk-proj-acpBroadcastKey123456", e.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", e.Content, StringComparison.Ordinal);
        });

        var transcriptFiles = Directory.GetFiles(Path.Combine(_tempDir, "docs", "transcripts"), "*.md");
        Assert.Single(transcriptFiles);
        var md = await File.ReadAllTextAsync(transcriptFiles[0]);
        Assert.DoesNotContain("sk-proj-acpPromptSecret123456", md, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-api03-acpToolSecret987654", md, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_acpSummaryPat1234567890", md, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdeationConversationCoordinator_DirectBlazorStreamAndPersistence_RedactsSplitTokenSecrets()
    {
        var repoDir = Path.Combine(_tempDir, "ideation-repo");
        Directory.CreateDirectory(repoDir);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.GetAgentWorkingClonePath(It.IsAny<int>())).Returns(repoDir);

        var streamClient = new SplitDeltaChatClient(["Leaked ", "sk-proj-", "ideation", "SplitSecret", "12345678", " end."]);
        using var builder = new TestIdeationCoordinatorBuilder
        {
            BaseChatClient = streamClient,
            PathResolver = pathResolverMock.Object,
            TranscriptService = new SessionTranscriptService(Path.Combine(repoDir, "docs", "transcripts"), SecretRedactor.CreatePatternOnly())
        };

        var workspace = await builder.SeedWorkspaceAsync(new Workspace
        {
            Id = 5,
            Name = "IdeationSecWS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            AgentProfiles =
            [
                new AgentProfile
                {
                    Id = "ideation",
                    Name = "Ideation",
                    ModelName = "test-model",
                    HarnessId = StandardHarnessIds.Crucible
                }
            ]
        });

        var coordinator = builder.Build();
        var handle = await coordinator.StartConversationAsync(workspace.Id, "Secret Redaction Test");

        var updates = new List<IdeationStreamUpdate>();
        using var sub = coordinator.Subscribe(handle.Conversation.Id, u => updates.Add(u));

        var result = await coordinator.SendMessageAsync(new IdeationSendRequest(workspace.Id, handle.Conversation.Id, "Inspect"));

        var streamedMessage = string.Concat(updates.Where(u => u.Kind == IdeationStreamUpdateKind.MessageDelta).Select(u => u.TextDelta));
        Assert.DoesNotContain("sk-proj-ideationSplitSecret12345678", streamedMessage, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", streamedMessage, StringComparison.Ordinal);

        Assert.DoesNotContain("sk-proj-ideationSplitSecret12345678", result.AssistantMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-ideationSplitSecret12345678", result.FullTranscriptMarkdown ?? string.Empty, StringComparison.Ordinal);

        var savedConv = await builder.TaskRepository.GetConversationWithTurnsAsync(handle.Conversation.Id);
        Assert.NotNull(savedConv);
        Assert.DoesNotContain(savedConv!.Turns, t => (t.Content ?? string.Empty).Contains("sk-proj-ideationSplitSecret12345678", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SandboxBashToolModule_RedactsSpillFileAndWarningLog_WhileWorkspaceFileReadRemainsIntact()
    {
        var repoDir = Path.Combine(_tempDir, "bash-read-repo");
        var tmpDir = Path.Combine(_tempDir, "tmp");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(tmpDir);

        const string secretEnvLine = "OPENAI_API_KEY=sk-proj-workspaceFileSecret12345678";
        var envPath = Path.Combine(repoDir, ".env.sample");
        await File.WriteAllTextAsync(envPath, secretEnvLine);

        var mountTable = SandboxMountTable.ForWorkspace(repoDir, isReadOnly: false, hostTmpDirectory: tmpDir);
        var scopeDesc = SandboxScopeDescriptor.ForWorkspace(
            new Workspace { Id = 11, Name = "ToolWS", RepositoryPath = repoDir },
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTable,
            hostWorkspacePath: repoDir);
        var resolver = new SandboxPathResolver(scopeDesc);
        var toolScope = new CanonicalToolScope(repoDir, WorkspaceId: 11, SandboxScope: scopeDesc, SandboxPathResolver: resolver);

        // 1. WorkspaceFileToolModule.ReadAsync must NOT redact workspace files at runtime
        var fileModule = new WorkspaceFileToolModule(
            toolScope,
            resolver,
            new EditorConfigService(Microsoft.Extensions.Logging.Abstractions.NullLogger<NightCodeForge.Agents.Tools.EditorConfig.EditorConfigService>.Instance),
            new EditorConfigFileApplier(),
            NullLogger.Instance);
        var readOutput = await fileModule.ReadAsync(".env.sample");
        Assert.Contains(secretEnvLine, readOutput, StringComparison.Ordinal);

        // 2. SandboxBashToolModule must redact persisted /tmp/bash-*.txt spill file and non-zero warning log summary
        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        execEnv
            .Setup(e => e.ExecuteAsync("env", It.IsAny<string?>(), It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(1, secretEnvLine + "\nAuthorization: Bearer bashWarnSecret987654321", string.Empty, TimeSpan.FromMilliseconds(15)));

        var logger = new CapturingLogger();

        BashExecutionAuditEntry? audit = null;
        var toolScopeWithAudit = toolScope with { OnBashExecutionAudited = entry => audit = entry };
        var bashModuleWithAudit = new SandboxBashToolModule(
            toolScopeWithAudit,
            resolver,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            logger);

        var execResult = await bashModuleWithAudit.ExecuteStructuredAsync("env");
        Assert.NotNull(audit);
        Assert.NotNull(audit!.VirtualTmpPath);

        var hostTmpPath = resolver.ResolveHostPath(audit.VirtualTmpPath!, forWrite: false);
        var spillContent = await File.ReadAllTextAsync(hostTmpPath);
        Assert.DoesNotContain("sk-proj-workspaceFileSecret12345678", spillContent, StringComparison.Ordinal);
        Assert.DoesNotContain("bashWarnSecret987654321", spillContent, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", spillContent, StringComparison.Ordinal);

        var warnEntry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain("sk-proj-workspaceFileSecret12345678", warnEntry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("bashWarnSecret987654321", warnEntry.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", warnEntry.Message, StringComparison.Ordinal);
        Assert.Equal(1, execResult.ExitCode);
    }

    [Fact]
    public async Task SandboxBashToolModule_RedactsSecretStraddlingWarningSummaryTruncationBoundary()
    {
        var repoDir = Path.Combine(_tempDir, "bash-trunc-repo");
        var tmpDir = Path.Combine(_tempDir, "bash-trunc-tmp");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(tmpDir);

        var mountTable = SandboxMountTable.ForWorkspace(repoDir, isReadOnly: false, hostTmpDirectory: tmpDir);
        var scopeDesc = SandboxScopeDescriptor.ForWorkspace(
            new Workspace { Id = 12, Name = "TruncWS", RepositoryPath = repoDir },
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTable,
            hostWorkspacePath: repoDir);
        var resolver = new SandboxPathResolver(scopeDesc);
        var toolScope = new CanonicalToolScope(repoDir, WorkspaceId: 12, SandboxScope: scopeDesc, SandboxPathResolver: resolver);

        // Position a secret so it straddles WorkflowDefaults.DefaultOutputSummaryTruncationLength (300)
        var padding = new string('x', WorkflowDefaults.DefaultOutputSummaryTruncationLength - 11);
        const string straddlingSecret = "sk-proj-BoundaryStraddleSecret1234567890";
        var rawOutput = $"{padding} {straddlingSecret} trailing-output";

        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        execEnv
            .Setup(e => e.ExecuteAsync("echo fail", It.IsAny<string?>(), It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(2, rawOutput, string.Empty, TimeSpan.FromMilliseconds(10)));

        var logger = new CapturingLogger();
        var bashModule = new SandboxBashToolModule(
            toolScope,
            resolver,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            logger);

        var result = await bashModule.ExecuteStructuredAsync("echo fail");

        Assert.Equal(2, result.ExitCode);
        var warnEntry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain("sk-proj-", warnEntry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BoundaryStraddleSecret", warnEntry.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", warnEntry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdeationConversationCoordinator_AskQuestions_RedactsPromptRationaleAndOptions()
    {
        var repoDir = Path.Combine(_tempDir, "ideation-ask-repo");
        Directory.CreateDirectory(repoDir);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.GetAgentWorkingClonePath(It.IsAny<int>())).Returns(repoDir);

        int step = 0;
        var askClient = new DelegateStreamingChatClient((_, _) =>
        {
            step++;
            if (step == 1)
            {
                var args = new Dictionary<string, object?>
                {
                    ["questions"] = new[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["prompt"] = "Use sk-proj-askPromptSecret12345678?",
                            ["rationale"] = "Found ghp_askRationalePat1234567890",
                            ["options"] = new[] { "Bearer optSecretToken123456", "Safe option" }
                        }
                    }
                };
                return [new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("ask-1", CanonicalToolNames.Ask, args)])];
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, "Answered.")];
        });

        using var builder = new TestIdeationCoordinatorBuilder
        {
            BaseChatClient = askClient,
            PathResolver = pathResolverMock.Object,
            TranscriptService = new SessionTranscriptService(Path.Combine(repoDir, "docs", "transcripts"), SecretRedactor.CreatePatternOnly())
        };

        var workspace = await builder.SeedWorkspaceAsync(new Workspace
        {
            Id = 6,
            Name = "IdeationAskWS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            AgentProfiles =
            [
                new AgentProfile
                {
                    Id = "ideation",
                    Name = "Ideation",
                    ModelName = "test-model",
                    HarnessId = StandardHarnessIds.Crucible
                }
            ]
        });

        var coordinator = builder.Build();
        var handle = await coordinator.StartConversationAsync(workspace.Id, "Ask Secret Redaction");

        var askedTcs = new TaskCompletionSource<IdeationStreamUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = coordinator.Subscribe(handle.Conversation.Id, u =>
        {
            if (u.Kind == IdeationStreamUpdateKind.QuestionAsked)
            {
                askedTcs.TrySetResult(u);
            }
        });

        var sendTask = coordinator.SendMessageAsync(new IdeationSendRequest(workspace.Id, handle.Conversation.Id, "Check"));
        var askedUpdate = await askedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var q = Assert.Single(askedUpdate.Questions!);
        Assert.DoesNotContain("sk-proj-askPromptSecret12345678", q.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_askRationalePat1234567890", q.Rationale ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("optSecretToken123456", q.Options[0], StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", q.Prompt, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", q.Rationale ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", q.Options[0], StringComparison.Ordinal);
        Assert.Equal("Safe option", q.Options[1]);

        Assert.True(await coordinator.SubmitQuestionAnswersAsync(
            handle.Conversation.Id,
            askedUpdate.QuestionGroupId!.Value,
            new Dictionary<int, string> { [0] = "Safe option" }));

        var final = await sendTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Answered.", final.AssistantMessage);
    }

    [Fact]
    public async Task IdeationConversationCoordinator_ErrorAfterTools_RedactsPartialBuffersAndPersistedTurns()
    {
        var repoDir = Path.Combine(_tempDir, "ideation-err-repo");
        Directory.CreateDirectory(repoDir);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.GetAgentWorkingClonePath(It.IsAny<int>())).Returns(repoDir);

        int step = 0;
        var errorClient = new DelegateStreamingChatClient((_, _) =>
        {
            step++;
            if (step == 1)
            {
                var propArgs = new Dictionary<string, object?>
                {
                    ["title"] = "Partial Proposal",
                    ["description"] = "Proposal description",
                    ["priority"] = TaskPriority.Normal
                };
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("Thinking with sk-proj-errThink")]),
                    new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("Secret12345678")]),
                    new ChatResponseUpdate(ChatRole.Assistant, "Partial text ghp_errPartial"),
                    new ChatResponseUpdate(ChatRole.Assistant, "Pat1234567890"),
                    new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("prop-1", CanonicalToolNames.ProposeTasks, propArgs)])
                ];
            }

            throw new HttpRequestException("Upstream failure with Bearer errHttpBearer123456");
        });

        using var builder = new TestIdeationCoordinatorBuilder
        {
            BaseChatClient = errorClient,
            PathResolver = pathResolverMock.Object,
            TranscriptService = new SessionTranscriptService(Path.Combine(repoDir, "docs", "transcripts"), SecretRedactor.CreatePatternOnly())
        };

        var workspace = await builder.SeedWorkspaceAsync(new Workspace
        {
            Id = 7,
            Name = "IdeationErrWS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            AgentProfiles =
            [
                new AgentProfile
                {
                    Id = "ideation",
                    Name = "Ideation",
                    ModelName = "test-model",
                    HarnessId = StandardHarnessIds.Crucible
                }
            ]
        });

        var coordinator = builder.Build();
        var handle = await coordinator.StartConversationAsync(workspace.Id, "Error Secret Redaction");
        var updates = new List<IdeationStreamUpdate>();
        using var sub = coordinator.Subscribe(handle.Conversation.Id, u => updates.Add(u));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            coordinator.SendMessageAsync(new IdeationSendRequest(workspace.Id, handle.Conversation.Id, "Run")));

        var errUpdate = Assert.Single(updates, u => u.Kind == IdeationStreamUpdateKind.Error);
        Assert.DoesNotContain("errHttpBearer123456", errUpdate.ErrorMessage ?? string.Empty, StringComparison.Ordinal);

        var savedConv = await builder.TaskRepository.GetConversationWithTurnsAsync(handle.Conversation.Id);
        Assert.NotNull(savedConv);
        var assistantTurn = Assert.Single(savedConv!.Turns, t => t.Role == StageTurnRole.Assistant);
        Assert.DoesNotContain("ghp_errPartialPat1234567890", assistantTurn.Content ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-errThinkSecret12345678", assistantTurn.ThinkingTrace ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SandboxBashToolModule_RedactsSecretsInThrownExecutionExceptionMessage()
    {
        var repoDir = Path.Combine(_tempDir, "bash-ex-repo");
        Directory.CreateDirectory(repoDir);

        var mountTable = SandboxMountTable.ForWorkspace(repoDir, isReadOnly: false);
        var scopeDesc = SandboxScopeDescriptor.ForWorkspace(
            new Workspace { Id = 13, Name = "ExWS", RepositoryPath = repoDir },
            SandboxSecurityTier.Standard,
            taskId: null,
            mountTable: mountTable,
            hostWorkspacePath: repoDir);
        var resolver = new SandboxPathResolver(scopeDesc);
        var toolScope = new CanonicalToolScope(repoDir, WorkspaceId: 13, SandboxScope: scopeDesc, SandboxPathResolver: resolver);

        var execEnv = new Mock<IExecutionEnvironment>(MockBehavior.Strict);
        execEnv.SetupGet(e => e.Tier).Returns(ExecutionTier.ContainerSandbox);
        execEnv
            .Setup(e => e.ExecuteAsync("echo hi", It.IsAny<string?>(), It.IsAny<int?>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Docker failed with Authorization: Bearer excSecretBearer123456 and sk-proj-excSecretKey12345678"));

        var bashModule = new SandboxBashToolModule(
            toolScope,
            resolver,
            execEnv.Object,
            CliOutputFilterRegistry.Default,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var result = await bashModule.ExecuteStructuredAsync("echo hi");

        Assert.Equal(-1, result.ExitCode);
        Assert.DoesNotContain("excSecretBearer123456", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-excSecretKey12345678", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("excSecretBearer123456", result.FormattedOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-excSecretKey12345678", result.FormattedOutput, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HarnessActivityRecorder_AndSessionTranscriptService_RedactJsonMultilineToolResults()
    {
        var streamer = new InMemoryAgentActivityStreamer(SecretRedactor.CreatePatternOnly());
        var repo = new InMemoryTaskRepository();
        var transcriptDir = Path.Combine(_tempDir, "json-tool-transcripts");
        var transcriptService = new SessionTranscriptService(transcriptDir, SecretRedactor.CreatePatternOnly());
        var recorder = new HarnessActivityRecorder(
            streamer,
            transcriptService,
            repo,
            SecretRedactor.CreatePatternOnly(),
            NullLogger<HarnessActivityRecorder>.Instance);

        var context = new AgentSessionContext
        {
            ForgeTask = new ForgeTask { Id = 14, WorkspaceId = 1, Title = "JSON ToolResult", Description = "Desc" },
            Workspace = new Workspace { Id = 1, Name = "WS", RepositoryPath = _tempDir },
            Profile = new AgentProfile { Id = "acp", Name = "ACP", ModelName = "gemini", HarnessId = StandardHarnessIds.Acp },
            StageId = StandardStageIds.Implementation
        };

        var jsonToolResult = System.Text.Json.JsonSerializer.Serialize(new
        {
            stdout = "OpenAi:ApiKey = jsonResultSecret1\nOPENAI_API_KEY = jsonResultSecret2",
            headers = new { Authorization = "Basic dXNlcjpwYXNzMTIz" }
        });

        const string sessionId = "acp-json-tool-result";
        await recorder.RecordUserTurnAsync(sessionId, StandardHarnessIds.Acp, context, "Run tool", CancellationToken.None);
        await recorder.RecordToolResultTurnAsync(sessionId, "bash", jsonToolResult, isError: false, "call-json-1", 5, CancellationToken.None);
        await recorder.SaveTranscriptAsync(
            StandardHarnessIds.Acp,
            context,
            _tempDir,
            "Run tool",
            "Done",
            elapsedMs: 50,
            promptTokens: 10,
            completionTokens: 5,
            AgentRunStatus.Completed,
            CancellationToken.None,
            sessionId: sessionId,
            cachedInputTokens: null);

        var conv = Assert.Single(await repo.GetConversationsAsync(14));
        var fullConv = await repo.GetConversationWithTurnsAsync(conv.Id);
        Assert.NotNull(fullConv);
        var toolResultTurn = Assert.Single(fullConv!.Turns, t => t.Role == StageTurnRole.ToolResult);
        Assert.DoesNotContain("jsonResultSecret1", toolResultTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonResultSecret2", toolResultTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNzMTIz", toolResultTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        using (var parsed = System.Text.Json.JsonDocument.Parse(toolResultTurn.ToolResult!))
        {
            Assert.Contains("OpenAi:ApiKey = [REDACTED]", parsed.RootElement.GetProperty("stdout").GetString(), StringComparison.Ordinal);
            Assert.Equal("Basic [REDACTED]", parsed.RootElement.GetProperty("headers").GetProperty("Authorization").GetString());
        }

        var md = await File.ReadAllTextAsync(Directory.GetFiles(Path.Combine(_tempDir, "docs", "transcripts"), "*.md").Single());
        Assert.DoesNotContain("jsonResultSecret1", md, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonResultSecret2", md, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNzMTIz", md, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdeationConversationCoordinator_RedactsActivityMetadata_AndJsonMultilineToolResults()
    {
        var repoDir = Path.Combine(_tempDir, "ideation-meta-repo");
        Directory.CreateDirectory(repoDir);

        var pathResolverMock = new Mock<IWorkspacePathResolver>();
        pathResolverMock.Setup(r => r.ToHostPath(It.IsAny<string>())).Returns<string>(p => p);
        pathResolverMock.Setup(r => r.GetAgentWorkingClonePath(It.IsAny<int>())).Returns(repoDir);

        int step = 0;
        var jsonToolResult = System.Text.Json.JsonSerializer.Serialize(new
        {
            stdout = "OpenAi:ApiKey = ideationJsonToolSecret1\nOPENAI_API_KEY = ideationJsonToolSecret2",
            headers = new { Authorization = "Basic dXNlcjpwYXNzMTIz" }
        });

        var chatClient = new DelegateStreamingChatClient((_, _) =>
        {
            step++;
            if (step == 1)
            {
                return
                [
                    new ChatResponseUpdate(ChatRole.Assistant,
                    [
                        new FunctionCallContent("call-id-1", "dummy_tool", new Dictionary<string, object?> { ["q"] = "1" }),
                        new FunctionResultContent("call-id-1", jsonToolResult)
                    ])
                ];
            }

            return [new ChatResponseUpdate(ChatRole.Assistant, "All done.")];
        });

        var capturedEvents = new List<AgentActivityEvent>();
        var mockStreamer = new Mock<IAgentActivityStreamer>();
        mockStreamer.Setup(s => s.BroadcastAsync(It.IsAny<AgentActivityEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AgentActivityEvent, CancellationToken>((e, _) => capturedEvents.Add(e))
            .Returns(Task.CompletedTask);

        using var builder = new TestIdeationCoordinatorBuilder
        {
            BaseChatClient = chatClient,
            PathResolver = pathResolverMock.Object,
            ActivityStreamer = mockStreamer.Object,
            TranscriptService = new SessionTranscriptService(Path.Combine(repoDir, "docs", "transcripts"), SecretRedactor.CreatePatternOnly())
        };

        var workspace = await builder.SeedWorkspaceAsync(new Workspace
        {
            Id = 8,
            Name = "IdeationMetaWS",
            RepositoryPath = repoDir,
            DefaultBaseBranch = "main",
            AgentProfiles =
            [
                new AgentProfile
                {
                    Id = "ideation",
                    Name = "Ideation",
                    ModelName = "model-sk-proj-traceMetadataSecret123456",
                    HarnessId = StandardHarnessIds.Crucible
                }
            ]
        });

        var coordinator = builder.Build();
        var handle = await coordinator.StartConversationAsync(workspace.Id, "Metadata & JSON ToolResult Test");

        var result = await coordinator.SendMessageAsync(new IdeationSendRequest(
            workspace.Id,
            handle.Conversation.Id,
            "Run",
            UserTurnMetadataJson: "{\"note\":\"sk-proj-userMetaSecret123456\"}"));

        Assert.NotNull(result.ToolCalls);
        var toolCall = Assert.Single(result.ToolCalls!);
        Assert.DoesNotContain("ideationJsonToolSecret1", toolCall.Result ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("ideationJsonToolSecret2", toolCall.Result ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNzMTIz", toolCall.Result ?? string.Empty, StringComparison.Ordinal);

        Assert.NotEmpty(capturedEvents);
        Assert.Contains(capturedEvents, evt => evt.Metadata?.ContainsKey(AgentActivityMetadataKeys.ModelKey) == true);
        Assert.All(capturedEvents, evt =>
        {
            if (evt.Metadata != null)
            {
                foreach (var val in evt.Metadata.Values.OfType<string>())
                {
                    Assert.DoesNotContain("sk-proj-traceMetadataSecret123456", val, StringComparison.Ordinal);
                }
            }
        });

        var savedConv = await builder.TaskRepository.GetConversationWithTurnsAsync(handle.Conversation.Id);
        Assert.NotNull(savedConv);
        Assert.DoesNotContain(savedConv!.Turns, t => (t.MetadataJson ?? string.Empty).Contains("sk-proj-userMetaSecret123456", StringComparison.Ordinal));
    }

    private sealed class DelegateStreamingChatClient(
        Func<IEnumerable<ChatMessage>, ChatOptions?, IReadOnlyList<ChatResponseUpdate>> fn) : IChatClient
    {
        public ChatClientMetadata Metadata => new("DelegateStreamingChatClient");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in fn(chatMessages, options))
            {
                yield return update;
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
