using System.IO.Compression;
using System.Text;
using System.Text.Json;
using KeySharp;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Data.Repositories;
using NightCodeForge.Infrastructure.Execution;
using NightCodeForge.Infrastructure.Git;
using NightCodeForge.Infrastructure.Handoff;
using NightCodeForge.Infrastructure.Hubs;
using NightCodeForge.Infrastructure.Security;
using NightCodeForge.Infrastructure.Telemetry;
using NightCodeForge.Infrastructure.Tests.Git;

namespace NightCodeForge.Infrastructure.Tests.Security;

public sealed class Step1185InfrastructureSecretRedactionTests : IDisposable
{
    private sealed class TestPathResolver(string wksRoot) : IWorkspacePathResolver
    {
        public string GetAgentWorkspaceRootPath(int workspaceId) => Path.Combine(wksRoot, workspaceId.ToString());
        public string GetAgentWorkingClonePath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "clone");
        public string GetAgentWorktreePath(int workspaceId, int taskId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), $"task-{taskId}");
        public string GetAttachmentsPath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "attachments");
        public string GetWorkspaceMemoryPath(int workspaceId) => Path.Combine(GetAgentWorkspaceRootPath(workspaceId), "memory");
        public string GetHostRemoteUrl(string repositoryPath) => repositoryPath;
        public string ResolveCruciblePath(int workspaceId, string relativeOrContainerPath) => relativeOrContainerPath;
        public string GetWslDistributionName() => "Ubuntu";
        public string GetWslUserName() => "dev";
        public string ToHostPath(string path) => path;
        public string ToHostPath(string path, string? wslDistribution) => path;
    }

    private readonly string _tempDir;

    public Step1185InfrastructureSecretRedactionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-step1185-infra-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            TestGitRepository.DeleteDirectorySafe(_tempDir);
        }
    }

    [Fact]
    public async Task EfCoreTaskRepository_RedactsConversationTurnsSummaryLogsCheckpointsAndRecords()
    {
        var dbPath = Path.Combine(_tempDir, "repo-redaction.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        var factory = new AppDbContextFactory(options);

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }

        var repo = new EfCoreTaskRepository(factory, SecretRedactor.CreatePatternOnly());

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Workspaces.Add(new Workspace { Id = 1, Name = "WS", RepositoryPath = _tempDir, DefaultBaseBranch = "main" });
            await db.SaveChangesAsync();
        }

        var task = await repo.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 1,
                Title = "Redaction Check",
                Description = "Desc",
                PipelineDataJson = "{\"token\":\"sk-proj-pipelineDataSecret123456\"}"
            },
            dependsOn: null,
            createdBy: "test",
            reason: "init");

        var conv = await repo.StartConversationAsync(task.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1);

        var turn = await repo.AddConversationTurnAsync(
            conv.Id,
            StageTurnRole.ToolResult,
            content: "Authorization: Bearer turnContentSecret123456",
            thinkingTrace: "Thinking with ghp_turnThinkingPat1234567890",
            toolName: "bash",
            toolArguments: "{\"cmd\":\"export API_KEY=turnArgSecret999\"}",
            toolResult: "POSTGRES_PASSWORD=turnResultPass123",
            metadataJson: "{\"note\":\"sk-or-v1-turnMetaSecret12345678\"}");

        await repo.CompleteConversationAsync(conv.Id, StageExecutionStatus.Completed, summary: "Summary saw AKIAIOSFODNN7EXAMPLE");
        await repo.AddExecutionLogAsync(new ExecutionLog
        {
            TaskId = task.Id,
            StageId = StandardStageIds.Implementation,
            Message = "Log saw github_pat_11ABCDEF0123456789_xyz",
            PayloadJson = "{\"pwd\":\"Server=x;Password=logPayloadSecret;\"}"
        });
        await repo.AddCheckpointAsync(new StageCheckpoint
        {
            TaskId = task.Id,
            StageId = StandardStageIds.Implementation,
            GitCommitHash = "abc",
            SerializedMemory = "Bearer checkpointSecret987654321"
        });
        await repo.AddExecutionRecordAsync(new StageExecutionRecord
        {
            TaskId = task.Id,
            StageId = StandardStageIds.Implementation,
            OutputDataJson = "{\"secret\":\"sk-ant-api03-execRecordSecret123456\"}"
        });

        Assert.DoesNotContain("turnContentSecret123456", turn.Content ?? string.Empty, StringComparison.Ordinal);

        await using var verifyDb = await factory.CreateDbContextAsync();
        var persistedTask = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        var persistedConv = await verifyDb.Conversations.AsNoTracking().Include(c => c.Turns).SingleAsync(c => c.Id == conv.Id);
        var persistedTurn = Assert.Single(persistedConv.Turns);
        var persistedLog = await verifyDb.ExecutionLogs.AsNoTracking().SingleAsync(l => l.TaskId == task.Id);
        var persistedCheckpoint = await verifyDb.StageCheckpoints.AsNoTracking().SingleAsync(c => c.TaskId == task.Id);
        var persistedRecord = await verifyDb.StageExecutionRecords.AsNoTracking().SingleAsync(r => r.TaskId == task.Id);

        Assert.DoesNotContain("sk-proj-pipelineDataSecret123456", persistedTask.PipelineDataJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", persistedConv.Summary ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("turnContentSecret123456", persistedTurn.Content ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_turnThinkingPat1234567890", persistedTurn.ThinkingTrace ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("turnArgSecret999", persistedTurn.ToolArguments ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("turnResultPass123", persistedTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-or-v1-turnMetaSecret12345678", persistedTurn.MetadataJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("github_pat_11ABCDEF0123456789_xyz", persistedLog.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("logPayloadSecret", persistedLog.PayloadJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("checkpointSecret987654321", persistedCheckpoint.SerializedMemory, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-ant-api03-execRecordSecret123456", persistedRecord.OutputDataJson ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignalRActivityBridgeService_RedactsCompletePayloadsAndSplitDeltaChunks()
    {
        var deltas = new List<(int TaskId, string Delta, bool IsThinking)>();
        var tools = new List<(int TaskId, string ToolName, string Details, string Status)>();
        var logs = new List<(int TaskId, string StageId, string Level, string Message)>();
        var gates = new List<(int TaskId, string GateName, bool Passed, string Summary)>();

        var clientMock = new Mock<IOrchestratorHubClient>();
        clientMock.Setup(c => c.ReceiveTokenDelta(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<int, string, bool>((id, d, t) => deltas.Add((id, d, t)))
            .Returns(Task.CompletedTask);
        clientMock.Setup(c => c.ReceiveToolExecution(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()))
            .Callback<int, string, string, string, int?>((id, name, det, st, _) => tools.Add((id, name, det, st)))
            .Returns(Task.CompletedTask);
        clientMock.Setup(c => c.ReceiveExecutionLog(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .Callback<int, string, string, string, DateTime>((id, stage, lvl, msg, _) => logs.Add((id, stage, lvl, msg)))
            .Returns(Task.CompletedTask);
        clientMock.Setup(c => c.ReceiveDeterministicGateResult(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()))
            .Callback<int, string, bool, string>((id, gate, passed, sum) => gates.Add((id, gate, passed, sum)))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubClients<IOrchestratorHubClient>>();
        clientsMock.Setup(c => c.All).Returns(clientMock.Object);
        clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(clientMock.Object);

        var hubMock = new Mock<IHubContext<OrchestratorHub, IOrchestratorHubClient>>();
        hubMock.SetupGet(h => h.Clients).Returns(clientsMock.Object);

        var redactor = SecretRedactor.CreatePatternOnly();
        var telemetry = new OperationsTelemetryService(hubMock.Object, NullLogger<OperationsTelemetryService>.Instance);
        var opsMock = new Mock<IOperationsControlService>();
        var bridge = new SignalRActivityBridgeService(
            new InMemoryAgentActivityStreamer(redactor),
            hubMock.Object,
            telemetry,
            opsMock.Object,
            redactor,
            NullLogger<SignalRActivityBridgeService>.Instance);

        foreach (var chunk in new[] { "Key: ", "sk-proj-", "signalR", "SplitSecret", "123456", "." })
        {
            await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s1", 55, "impl", AgentActivityKind.MessageDelta, chunk, DateTime.UtcNow));
        }

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "s1",
            55,
            "impl",
            AgentActivityKind.ToolCompleted,
            "bash: OPENAI_API_KEY=signalRToolSecret999",
            DateTime.UtcNow,
            new Dictionary<string, object?> { [AgentActivityMetadataKeys.ToolName] = "bash" }));

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "s1",
            55,
            "impl",
            AgentActivityKind.Error,
            "Failed with Authorization: Bearer signalRErrorBearer123456",
            DateTime.UtcNow));

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent(
            "s1",
            55,
            "impl",
            AgentActivityKind.DeterministicGateResult,
            "gate summary",
            DateTime.UtcNow,
            new Dictionary<string, object?>
            {
                [AgentActivityMetadataKeys.GateName] = "sast",
                [AgentActivityMetadataKeys.GatePassed] = false,
                [AgentActivityMetadataKeys.MetricsSummary] = "postgres://u:gateSecretPass@host/db"
            }));

        var streamed = string.Concat(deltas.Select(d => d.Delta));
        Assert.DoesNotContain("sk-proj-signalRSplitSecret123456", streamed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", streamed, StringComparison.Ordinal);

        Assert.DoesNotContain("signalRToolSecret999", Assert.Single(tools).Details, StringComparison.Ordinal);
        Assert.DoesNotContain("signalRErrorBearer123456", Assert.Single(logs).Message, StringComparison.Ordinal);
        Assert.DoesNotContain("gateSecretPass", Assert.Single(gates).Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandoffBundleEngine_RedactsTranscriptsDirtyArtifactsAndSqliteDb_SkipsBinaries_AndKeepsSha256ManifestValid()
    {
        var appDir = Path.Combine(_tempDir, "app");
        var wksDir = Path.Combine(_tempDir, "wks");
        Directory.CreateDirectory(appDir);

        using var repo = new TestGitRepository("main");
        repo.CreateFile(".gitignore", "docs/transcripts/\ndocs/tasks/\n");
        repo.CreateFile("README.md", "clean repo");
        repo.CommitAll("init");

        // Dirty staged/unstaged patch + untracked file + transcript + memory containing secrets
        repo.CreateFile("config.txt", "clean");
        repo.CommitAll("add config");
        repo.CreateFile("config.txt", "changed with Server=db;Password=dirtyPatchPassword123;Encrypt=True");
        repo.CreateFile("untracked-notes.txt", "DOTNET_SECRET=untrackedEnvSecret999");
        repo.CreateFile("docs/transcripts/2026-12-13-task-1-impl-completed.md", "Transcript leaked sk-proj-handoffTranscriptSecret123456");

        // Binary file with NUL bytes + secret-looking ASCII bytes that must NOT be corrupted by text scanning
        var binaryFilePath = Path.Combine(repo.RepositoryPath, "fixture.bin");
        var binaryBytes = new byte[] { 0x00, 0x01, 0x02, 0x03 }.Concat(Encoding.UTF8.GetBytes("sk-proj-binaryUntouched12345678")).ToArray();
        await File.WriteAllBytesAsync(binaryFilePath, binaryBytes);

        var dbPath = Path.Combine(appDir, "nightcodeforge.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        var dbFactory = new AppDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
        }

        var ws = await new EfCoreWorkspaceRepository(dbFactory).CreateAsync(new Workspace
        {
            Name = "HandoffSecWS",
            RepositoryPath = repo.RepositoryPath,
            DefaultBaseBranch = "main"
        });

        // Simulate legacy/raw SQLite ConversationTurn row containing an unredacted secret before export
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var conv = new Conversation
            {
                WorkspaceId = ws.Id,
                StageId = StandardStageIds.Implementation,
                StageKind = WorkflowStageKind.Agentic,
                Summary = "Raw DB summary ghp_dbSummarySecret1234567890"
            };
            db.Conversations.Add(conv);
            await db.SaveChangesAsync();

            db.ConversationTurns.Add(new ConversationTurn
            {
                ConversationId = conv.Id,
                TurnIndex = 0,
                Role = StageTurnRole.ToolResult,
                ToolName = "bash",
                ToolResult = "OPENAI_API_KEY=sk-proj-dbTurnRawSecret12345678"
            });
            await db.SaveChangesAsync();
        }

        // Tier 2 local memory with a leaked secret
        var memoryDir = Path.Combine(wksDir, ws.Id.ToString(), "memory");
        Directory.CreateDirectory(memoryDir);
        await File.WriteAllTextAsync(Path.Combine(memoryDir, "MEMORY.md"), "Remember token: ghp_memoryFileSecret1234567890");

        var engine = CreateHandoffEngine(appDir, wksDir, dbFactory);
        var bundlePath = Path.Combine(_tempDir, "sanitized.ncf-handoff");

        var exportResult = await engine.ExportBundleAsync(new HandoffExportRequest(
            bundlePath,
            DefaultDirtyTreePolicy: HandoffDirtyTreePolicy.IncludeAsPatch,
            IsBackupOnly: true));

        // 1. Manifest checksum verification must succeed (redaction happened BEFORE SHA-256 hashing)
        var verifiedManifest = await engine.InspectBundleAsync(bundlePath, verifyChecksums: true);
        Assert.Equal(exportResult.BundleId, verifiedManifest.BundleId);

        // 2. Binary extension exclusion check
        Assert.True(HandoffSecurityGuards.IsExcludedFromTextSecretScan("workspaces/1/host.bundle"));
        Assert.True(HandoffSecurityGuards.IsExcludedFromTextSecretScan("db/nightcodeforge.db"));

        // 3. Extract archive and assert every text artifact + DB row is redacted while binary fixture.bin is byte-identical
        var inspectDir = Path.Combine(_tempDir, "extracted");
        ZipFile.ExtractToDirectory(bundlePath, inspectDir);

        var extractedTranscript = await File.ReadAllTextAsync(
            Directory.GetFiles(inspectDir, "*task-1-impl-completed.md", SearchOption.AllDirectories).Single());
        Assert.DoesNotContain("sk-proj-handoffTranscriptSecret123456", extractedTranscript, StringComparison.Ordinal);

        var extractedPatch = await File.ReadAllTextAsync(
            Directory.GetFiles(inspectDir, HandoffConstants.UnstagedPatchFileName, SearchOption.AllDirectories).Single());
        Assert.DoesNotContain("dirtyPatchPassword123", extractedPatch, StringComparison.Ordinal);

        var extractedUntracked = await File.ReadAllTextAsync(
            Directory.GetFiles(inspectDir, "untracked-notes.txt", SearchOption.AllDirectories).Single());
        Assert.DoesNotContain("untrackedEnvSecret999", extractedUntracked, StringComparison.Ordinal);

        var extractedMemory = await File.ReadAllTextAsync(
            Directory.GetFiles(inspectDir, "MEMORY.md", SearchOption.AllDirectories).Single());
        Assert.DoesNotContain("ghp_memoryFileSecret1234567890", extractedMemory, StringComparison.Ordinal);

        var extractedBinary = await File.ReadAllBytesAsync(
            Directory.GetFiles(inspectDir, "fixture.bin", SearchOption.AllDirectories).Single());
        Assert.Equal(binaryBytes, extractedBinary);

        var extractedDbPath = Path.Combine(inspectDir, HandoffConstants.DatabaseEntryPath.Replace('/', Path.DirectorySeparatorChar));
        var extractedConnStr = new SqliteConnectionStringBuilder { DataSource = extractedDbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString;
        await using var exportedDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(extractedConnStr).Options);
        var exportedConv = await exportedDb.Conversations.AsNoTracking().Include(c => c.Turns).SingleAsync();
        Assert.DoesNotContain("ghp_dbSummarySecret1234567890", exportedConv.Summary ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-dbTurnRawSecret12345678", Assert.Single(exportedConv.Turns).ToolResult ?? string.Empty, StringComparison.Ordinal);

        // 4. Verify VACUUM wiped pre-update raw secret bytes from SQLite unallocated page slack / freelist
        var rawDbText = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(extractedDbPath));
        Assert.DoesNotContain("ghp_dbSummarySecret1234567890", rawDbText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-dbTurnRawSecret12345678", rawDbText, StringComparison.Ordinal);
    }

    private sealed class StubKeyringBackend : IKeyringBackend
    {
        private readonly Dictionary<(string Package, string Service, string Username), string> _entries = new();

        public bool IsAvailable() => true;

        public KeyringReadResult GetPassword(string package, string service, string username) =>
            _entries.TryGetValue((package, service, username), out var v)
                ? new KeyringReadResult(ErrorType.NoError, v, null, null)
                : new KeyringReadResult(ErrorType.NotFound, null, "Not found", null);

        public KeyringWriteResult SetPassword(string package, string service, string username, string password)
        {
            _entries[(package, service, username)] = password;
            return new KeyringWriteResult(ErrorType.NoError, null, null);
        }

        public KeyringWriteResult DeletePassword(string package, string service, string username) =>
            _entries.Remove((package, service, username))
                ? new KeyringWriteResult(ErrorType.NoError, null, null)
                : new KeyringWriteResult(ErrorType.NotFound, "Not found", null);
    }

    [Fact]
    public void KeySharpApiKeySecretStore_GetKnownActiveSecrets_CachesSameReferenceWhenUnchanged_AndUpdatesOnChange()
    {
        var backend = new StubKeyringBackend();

        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [ApiKeySecretConstants.OpenAiApiKeyEnvironmentVariable] = "env-openai-secret-1"
        };

        var store = new KeySharpApiKeySecretStore(
            NullLogger<KeySharpApiKeySecretStore>.Instance,
            ApiKeySecretConstants.DefaultPackage,
            ApiKeySecretConstants.OpenAiCompatibleService,
            ApiKeySecretConstants.OllamaWebSearchService,
            ApiKeySecretConstants.OllamaWebSearchUsername,
            backend,
            name => env.TryGetValue(name, out var val) ? val : null);

        var first = store.GetKnownActiveSecrets();
        var second = store.GetKnownActiveSecrets();
        Assert.Same(first, second);
        Assert.Equal(["env-openai-secret-1"], first);

        store.SetOpenAiApiKey("https://api.example.com/v1", "keyring-secret-2");
        var afterKeyringSet = store.GetKnownActiveSecrets();
        Assert.NotSame(first, afterKeyringSet);
        Assert.Contains("env-openai-secret-1", afterKeyringSet);
        Assert.Contains("keyring-secret-2", afterKeyringSet);

        var afterKeyringSetAgain = store.GetKnownActiveSecrets();
        Assert.Same(afterKeyringSet, afterKeyringSetAgain);

        env[ApiKeySecretConstants.OllamaApiKeyEnvironmentVariable] = "env-ollama-secret-3";
        var afterEnvChange = store.GetKnownActiveSecrets();
        Assert.NotSame(afterKeyringSet, afterEnvChange);
        Assert.Contains("env-ollama-secret-3", afterEnvChange);
    }

    [Fact]
    public async Task PauseResumeState_EfCoreAndHandoffSanitization_PreservesValidJsonAndProtectedDataWhileRedactingSecrets()
    {
        var dbPath = Path.Combine(_tempDir, "pause-resume-redaction.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        var factory = new AppDbContextFactory(options);

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            db.Workspaces.Add(new Workspace { Id = 1, Name = "PauseWS", RepositoryPath = _tempDir, DefaultBaseBranch = "main" });
            await db.SaveChangesAsync();
        }

        const string jwtProtectedData = "eyJhbGciOiJSUzI1NiJ9.eyJ0b2tlbiI6InJlYXNvbmluZyJ9.cHJvdGVjdGVkX3NpZw";
        var serializedMemory = JsonSerializer.Serialize(new[]
        {
            new ConversationHistorySerializer.SerializedMessageItem(
                Role: "assistant",
                Contents:
                [
                    new ConversationHistorySerializer.SerializedContent(
                        ConversationHistorySerializer.ContentTypeReasoning,
                        Text: "Reasoning saw sk-proj-pauseReasoningSecret12345",
                        ProtectedData: jwtProtectedData),
                    new ConversationHistorySerializer.SerializedContent(
                        ConversationHistorySerializer.ContentTypeCall,
                        CallId: "call-pause-1",
                        Name: "bash",
                        Arguments: new Dictionary<string, object?>
                        {
                            ["command"] = "curl -H \"Authorization: Bearer pauseCallSecret123\" https://api.example.com"
                        }),
                    new ConversationHistorySerializer.SerializedContent(
                        ConversationHistorySerializer.ContentTypeResult,
                        CallId: "call-pause-1",
                        Result: "OpenAi:ApiKey = pauseResultSecret1\nOPENAI_API_KEY=pauseResultSecret2")
                ])
        });

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.RecoveredSerializedMemory, serializedMemory);
        bag.Set("OtherStageFlag", true);

        var repo = new EfCoreTaskRepository(factory, SecretRedactor.CreatePatternOnly());
        var task = await repo.CreateWithBaselineAsync(
            new ForgeTask
            {
                WorkspaceId = 1,
                Title = "Pause Resume Redaction",
                Description = "Verify pause/resume JSON remains valid",
                PipelineDataJson = bag.ToJson()
            },
            dependsOn: null,
            createdBy: "test",
            reason: "pause");

        await repo.AddCheckpointAsync(new StageCheckpoint
        {
            TaskId = task.Id,
            StageId = StandardStageIds.Implementation,
            GitCommitHash = "deadbeef",
            SerializedMemory = serializedMemory
        });

        await using var verifyDb = await factory.CreateDbContextAsync();
        var persistedTask = await verifyDb.Tasks.AsNoTracking().SingleAsync(t => t.Id == task.Id);
        var persistedCheckpoint = await verifyDb.StageCheckpoints.AsNoTracking().SingleAsync(c => c.TaskId == task.Id);

        Assert.DoesNotContain("pauseReasoningSecret12345", persistedTask.PipelineDataJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("pauseCallSecret123", persistedTask.PipelineDataJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("pauseResultSecret1", persistedTask.PipelineDataJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("pauseResultSecret2", persistedTask.PipelineDataJson ?? string.Empty, StringComparison.Ordinal);

        var restoredBag = PipelineDataBag.FromJson(persistedTask.PipelineDataJson);
        Assert.True(restoredBag.Get<bool>("OtherStageFlag"));
        var recoveredMemory = restoredBag.Get<string>(PipelineDataBagKeys.RecoveredSerializedMemory);
        Assert.False(string.IsNullOrWhiteSpace(recoveredMemory));

        var recoveredMessages = ConversationHistorySerializer.Deserialize(recoveredMemory!);
        var recoveredMsg = Assert.Single(recoveredMessages);
        Assert.NotNull(recoveredMsg.Contents);
        Assert.Equal(jwtProtectedData, recoveredMsg.Contents![0].ProtectedData);
        Assert.Contains("[REDACTED]", recoveredMsg.Contents[0].Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", recoveredMsg.Contents[2].Result ?? string.Empty, StringComparison.Ordinal);

        var checkpointMessages = ConversationHistorySerializer.Deserialize(persistedCheckpoint.SerializedMemory);
        Assert.Equal(jwtProtectedData, Assert.Single(checkpointMessages).Contents![0].ProtectedData);

        // Also verify HandoffSecurityGuards.SanitizeStagedDatabaseAsync on a DB containing raw unredacted Pause/Resume JSON
        var rawDbPath = Path.Combine(_tempDir, "pause-resume-handoff-raw.db");
        var rawConnStr = new SqliteConnectionStringBuilder { DataSource = rawDbPath, Pooling = false }.ConnectionString;
        var rawFactory = new AppDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(rawConnStr).Options);
        await using (var rawDb = await rawFactory.CreateDbContextAsync())
        {
            await rawDb.EnsureDatabaseCreatedAndWalAsync();
            rawDb.Workspaces.Add(new Workspace { Id = 1, Name = "RawWS", RepositoryPath = _tempDir, DefaultBaseBranch = "main" });
            await rawDb.SaveChangesAsync();

            var rawTask = new ForgeTask
            {
                WorkspaceId = 1,
                Title = "Raw Pause Task",
                Description = "Desc",
                PipelineDataJson = bag.ToJson()
            };
            rawDb.Tasks.Add(rawTask);
            await rawDb.SaveChangesAsync();

            rawDb.StageCheckpoints.Add(new StageCheckpoint
            {
                TaskId = rawTask.Id,
                StageId = StandardStageIds.Implementation,
                GitCommitHash = "cafe",
                SerializedMemory = serializedMemory
            });
            await rawDb.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        var updated = await HandoffSecurityGuards.SanitizeStagedDatabaseAsync(rawDbPath, SecretRedactor.CreatePatternOnly());
        Assert.True(updated >= 2);

        await using var sanitizedDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(rawConnStr).Options);
        var sanitizedTask = await sanitizedDb.Tasks.AsNoTracking().SingleAsync();
        var sanitizedCheckpoint = await sanitizedDb.StageCheckpoints.AsNoTracking().SingleAsync();
        var sanitizedBag = PipelineDataBag.FromJson(sanitizedTask.PipelineDataJson);
        var sanitizedRecovered = sanitizedBag.Get<string>(PipelineDataBagKeys.RecoveredSerializedMemory);
        Assert.False(string.IsNullOrWhiteSpace(sanitizedRecovered));
        Assert.Equal(jwtProtectedData, Assert.Single(ConversationHistorySerializer.Deserialize(sanitizedRecovered!)).Contents![0].ProtectedData);
        Assert.Equal(jwtProtectedData, Assert.Single(ConversationHistorySerializer.Deserialize(sanitizedCheckpoint.SerializedMemory)).Contents![0].ProtectedData);
    }

    [Fact]
    public async Task EfCoreTaskRepository_RedactsJsonMultilineToolResult_AndQuestionsViaUpdateAsync()
    {
        var dbPath = Path.Combine(_tempDir, "repo-json-questions.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connStr).Options;
        var factory = new AppDbContextFactory(options);

        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            db.Workspaces.Add(new Workspace { Id = 1, Name = "QWS", RepositoryPath = _tempDir, DefaultBaseBranch = "main" });
            await db.SaveChangesAsync();
        }

        var repo = new EfCoreTaskRepository(factory, SecretRedactor.CreatePatternOnly());
        var task = await repo.CreateWithBaselineAsync(
            new ForgeTask { WorkspaceId = 1, Title = "Questions & JSON ToolResult", Description = "Desc" },
            dependsOn: null,
            createdBy: "test",
            reason: "init");

        var conv = await repo.StartConversationAsync(task.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1);
        var jsonToolResult = JsonSerializer.Serialize(new
        {
            stdout = "OpenAi:ApiKey = jsonToolSecret1\nOPENAI_API_KEY = jsonToolSecret2",
            headers = new { Authorization = "Basic dXNlcjpwYXNzMTIz" }
        });

        await repo.AddConversationTurnAsync(
            conv.Id,
            StageTurnRole.ToolResult,
            toolName: "bash",
            toolResult: jsonToolResult);

        task.Questions.Add(new Question
        {
            StageId = StandardStageIds.Implementation,
            Prompt = "Confirm sk-proj-questionPromptSecret12345?",
            Rationale = "Found OPENAI_API_KEY=questionRationaleSecret999",
            QuestionType = QuestionType.MultipleChoice,
            OptionsJson = JsonSerializer.Serialize(new[] { "Use ghp_questionOptionPat1234567890", "Skip" }),
            Answer = "Answer with Bearer questionAnswerBearer123456"
        });
        await repo.UpdateAsync(task);

        await using var verifyDb = await factory.CreateDbContextAsync();
        var persistedTurn = await verifyDb.ConversationTurns.AsNoTracking().SingleAsync(t => t.ConversationId == conv.Id);
        Assert.DoesNotContain("jsonToolSecret1", persistedTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonToolSecret2", persistedTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNzMTIz", persistedTurn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        using (var parsed = JsonDocument.Parse(persistedTurn.ToolResult!))
        {
            Assert.Contains("OpenAi:ApiKey = [REDACTED]", parsed.RootElement.GetProperty("stdout").GetString(), StringComparison.Ordinal);
            Assert.Equal("Basic [REDACTED]", parsed.RootElement.GetProperty("headers").GetProperty("Authorization").GetString());
        }

        var persistedQuestion = await verifyDb.Questions.AsNoTracking().SingleAsync(q => q.TaskId == task.Id);
        Assert.DoesNotContain("sk-proj-questionPromptSecret12345", persistedQuestion.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("questionRationaleSecret999", persistedQuestion.Rationale, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_questionOptionPat1234567890", persistedQuestion.OptionsJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("questionAnswerBearer123456", persistedQuestion.Answer ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandoffSecurityGuards_SanitizesBomFilesJsonArtifacts_AndRawDatabaseQuestionsAndJsonToolResults()
    {
        var stagingRoot = Path.Combine(_tempDir, "bom-json-staging");
        Directory.CreateDirectory(stagingRoot);

        // 1. UTF-8 with BOM file with line-1 secret must be redacted AND preserve UTF-8 BOM
        var bomFilePath = Path.Combine(stagingRoot, "bom-env.txt");
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await File.WriteAllTextAsync(bomFilePath, "OPENAI_API_KEY=bomFirstLineSecret999\nSafe line\n", utf8Bom);

        // 2. JSON artifact with escaped newline secret + Authorization Basic header must stay valid JSON and be redacted
        var jsonArtifactPath = Path.Combine(stagingRoot, "trace.json");
        var jsonArtifact = JsonSerializer.Serialize(new
        {
            output = "OpenAi:ApiKey = stagedJsonSecret1\nOPENAI_API_KEY = stagedJsonSecret2",
            headers = new { Authorization = "Basic dXNlcjpzdGFnZWQ=" }
        });
        await File.WriteAllTextAsync(jsonArtifactPath, jsonArtifact, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var redactedFiles = await HandoffSecurityGuards.SanitizeStagedTextArtifactsAsync(
            stagingRoot,
            ["bom-env.txt", "trace.json"],
            SecretRedactor.CreatePatternOnly());

        Assert.Equal(["bom-env.txt", "trace.json"], redactedFiles);

        var bomBytes = await File.ReadAllBytesAsync(bomFilePath);
        Assert.True(bomBytes.Length >= 3 && bomBytes[0] == 0xEF && bomBytes[1] == 0xBB && bomBytes[2] == 0xBF);
        var bomText = Encoding.UTF8.GetString(bomBytes.AsSpan(3));
        Assert.DoesNotContain("bomFirstLineSecret999", bomText, StringComparison.Ordinal);
        Assert.Contains("OPENAI_API_KEY=[REDACTED]", bomText, StringComparison.Ordinal);

        var sanitizedJsonText = await File.ReadAllTextAsync(jsonArtifactPath);
        Assert.DoesNotContain("stagedJsonSecret1", sanitizedJsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("stagedJsonSecret2", sanitizedJsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpzdGFnZWQ=", sanitizedJsonText, StringComparison.Ordinal);
        using (var parsed = JsonDocument.Parse(sanitizedJsonText))
        {
            Assert.Contains("OpenAi:ApiKey = [REDACTED]", parsed.RootElement.GetProperty("output").GetString(), StringComparison.Ordinal);
            Assert.Equal("Basic [REDACTED]", parsed.RootElement.GetProperty("headers").GetProperty("Authorization").GetString());
        }

        // 3. Raw SQLite DB with unredacted Questions row + JSON-encoded multiline ToolResult
        var rawDbPath = Path.Combine(_tempDir, "raw-questions-toolresult.db");
        var rawConnStr = new SqliteConnectionStringBuilder { DataSource = rawDbPath, Pooling = false }.ConnectionString;
        var rawFactory = new AppDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(rawConnStr).Options);
        await using (var rawDb = await rawFactory.CreateDbContextAsync())
        {
            await rawDb.EnsureDatabaseCreatedAndWalAsync();
            rawDb.Workspaces.Add(new Workspace { Id = 1, Name = "RawQWS", RepositoryPath = _tempDir, DefaultBaseBranch = "main" });
            await rawDb.SaveChangesAsync();

            var rawTask = new ForgeTask { WorkspaceId = 1, Title = "Raw", Description = "Desc" };
            rawDb.Tasks.Add(rawTask);
            await rawDb.SaveChangesAsync();

            rawDb.Questions.Add(new Question
            {
                TaskId = rawTask.Id,
                StageId = StandardStageIds.Implementation,
                Prompt = "Raw sk-proj-rawDbQuestionPrompt12345",
                Rationale = "Raw OPENAI_API_KEY=rawDbQuestionRationale999",
                OptionsJson = JsonSerializer.Serialize(new[] { "Bearer rawDbOptSecret123456" }),
                Answer = "ghp_rawDbAnswerPat1234567890"
            });

            var rawConv = new Conversation { WorkspaceId = 1, TaskId = rawTask.Id, StageId = StandardStageIds.Implementation, StageKind = WorkflowStageKind.Agentic };
            rawDb.Conversations.Add(rawConv);
            await rawDb.SaveChangesAsync();

            rawDb.ConversationTurns.Add(new ConversationTurn
            {
                ConversationId = rawConv.Id,
                TurnIndex = 0,
                Role = StageTurnRole.ToolResult,
                ToolName = "bash",
                ToolResult = jsonArtifact
            });
            await rawDb.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        var updatedRows = await HandoffSecurityGuards.SanitizeStagedDatabaseAsync(rawDbPath, SecretRedactor.CreatePatternOnly());
        Assert.True(updatedRows >= 2);

        await using var sanitizedDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(rawConnStr).Options);
        var q = await sanitizedDb.Questions.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("rawDbQuestionPrompt12345", q.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("rawDbQuestionRationale999", q.Rationale, StringComparison.Ordinal);
        Assert.DoesNotContain("rawDbOptSecret123456", q.OptionsJson ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("rawDbAnswerPat1234567890", q.Answer ?? string.Empty, StringComparison.Ordinal);

        var turn = await sanitizedDb.ConversationTurns.AsNoTracking().SingleAsync();
        Assert.DoesNotContain("stagedJsonSecret1", turn.ToolResult ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpzdGFnZWQ=", turn.ToolResult ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignalRActivityBridgeService_PostToolCompletedLineStartEnvSecret_IsRedacted()
    {
        var deltas = new List<string>();
        var clientMock = new Mock<IOrchestratorHubClient>();
        clientMock.Setup(c => c.ReceiveTokenDelta(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<int, string, bool>((_, d, _) => deltas.Add(d))
            .Returns(Task.CompletedTask);
        clientMock.Setup(c => c.ReceiveToolExecution(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()))
            .Returns(Task.CompletedTask);
        clientMock.Setup(c => c.ReceiveExecutionLog(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubClients<IOrchestratorHubClient>>();
        clientsMock.Setup(c => c.All).Returns(clientMock.Object);
        clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(clientMock.Object);

        var hubMock = new Mock<IHubContext<OrchestratorHub, IOrchestratorHubClient>>();
        hubMock.SetupGet(h => h.Clients).Returns(clientsMock.Object);

        var redactor = SecretRedactor.CreatePatternOnly();
        var bridge = new SignalRActivityBridgeService(
            new InMemoryAgentActivityStreamer(redactor),
            hubMock.Object,
            new OperationsTelemetryService(hubMock.Object, NullLogger<OperationsTelemetryService>.Instance),
            Mock.Of<IOperationsControlService>(),
            redactor,
            NullLogger<SignalRActivityBridgeService>.Instance);

        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s2", 77, "impl", AgentActivityKind.MessageDelta, "Step 1", DateTime.UtcNow));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s2", 77, "impl", AgentActivityKind.ToolCompleted, "done", DateTime.UtcNow));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s2", 77, "impl", AgentActivityKind.MessageDelta, "OPENAI_API_KEY = ", DateTime.UtcNow));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s2", 77, "impl", AgentActivityKind.MessageDelta, "bridgePostToolSecret123\n", DateTime.UtcNow));
        await bridge.DispatchActivityEventAsync(new AgentActivityEvent("s2", 77, "impl", AgentActivityKind.TurnCompleted, "finished", DateTime.UtcNow));

        var streamed = string.Concat(deltas);
        Assert.DoesNotContain("bridgePostToolSecret123", streamed, StringComparison.Ordinal);
        Assert.Contains("OPENAI_API_KEY = [REDACTED]", streamed, StringComparison.Ordinal);
    }

    private static HandoffBundleEngine CreateHandoffEngine(string contentRoot, string wksRoot, AppDbContextFactory dbFactory)
    {
        var pathResolver = new TestPathResolver(wksRoot);
        var bindingsStore = new FileMachineBindingsStore(contentRoot);
        var ownershipStore = new FileInstanceOwnershipStore(contentRoot);
        var wslMeta = new Mock<IWslMetadataService>();
        wslMeta.Setup(w => w.GetDefaultDistributionName()).Returns("Ubuntu");
        wslMeta.Setup(w => w.GetDefaultUserName()).Returns("dev");
        var processRunner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var gitRunner = new GitCliRunner(processRunner, pathResolver, wslMeta.Object, NullLogger<GitCliRunner>.Instance);

        var preflightMock = new Mock<IHandoffPreflightService>();
        preflightMock.Setup(p => p.VerifyExportReadinessAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffPreflightReport(true, true, [], [], false, [], []));

        var wslVerifier = new Mock<IHandoffWslPreflightVerifier>();
        wslVerifier.Setup(v => v.VerifyWslDistributionAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return new HandoffBundleEngine(
            preflightMock.Object,
            wslVerifier.Object,
            new HandoffBindingResolver(bindingsStore, Mock.Of<ILocalRepositoryDiscoveryService>(), wslMeta.Object, gitRunner, NullLogger<HandoffBindingResolver>.Instance),
            new HandoffGitWorkspaceEngine(gitRunner, pathResolver, wslMeta.Object, NullLogger<HandoffGitWorkspaceEngine>.Instance),
            new HandoffBundleStorageDependencies(
                dbFactory,
                new EfCoreTaskAttachmentRepository(dbFactory),
                new SqliteSnapshotService(NullLogger<SqliteSnapshotService>.Instance),
                new TargetDatabaseClassifier(ownershipStore, NullLogger<TargetDatabaseClassifier>.Instance),
                new HandoffDatabaseApplier(pathResolver, ownershipStore, NullLogger<HandoffDatabaseApplier>.Instance),
                ownershipStore,
                bindingsStore),
            SecretRedactor.CreatePatternOnly(),
            TimeProvider.System,
            NullLogger<HandoffBundleEngine>.Instance);
    }
}
