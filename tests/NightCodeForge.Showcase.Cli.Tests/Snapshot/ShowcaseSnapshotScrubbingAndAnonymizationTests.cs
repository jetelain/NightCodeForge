using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Models;
using NightCodeForge.Showcase.Cli.Snapshot;

namespace NightCodeForge.Showcase.Cli.Tests.Snapshot;

public class ShowcaseSnapshotScrubbingAndAnonymizationTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseSnapshotScrubbingAndAnonymizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-sc-scrub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Snapshot_ScrubsSecretsResetsPauseAnonymizesAndMaterializesSymlinkAttachments()
    {
        var sourceDbPath = Path.Combine(_tempDir, "source.db");
        var bundleDir = Path.Combine(_tempDir, "bundle");
        var recipePath = Path.Combine(_tempDir, "showcase-recipe.json");
        var hostTargetFile = Path.Combine(_tempDir, "host-secret-docs", "architecture-diagram.png");
        Directory.CreateDirectory(Path.GetDirectoryName(hostTargetFile)!);
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(hostTargetFile, pngBytes);

        var attachmentsRoot = Path.Combine(_tempDir, "attachments");
        var wsSourceAttDir = Path.Combine(attachmentsRoot, ShowcaseOptions.WorkspaceAttachmentsSegment, "1");
        Directory.CreateDirectory(wsSourceAttDir);
        await File.WriteAllTextAsync(Path.Combine(wsSourceAttDir, "001-spec.md"), "# Attachment Spec");

        const string secretOpenAi = "sk-proj-supersecretkey1234567890abcdef";
        const string secretGitHub = "ghp_1234567890abcdef1234567890abcdef";
        const string secretBearer = "Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.payload.sig";
        const string secretCredUrl = "https://alice:hunter2secret@github.com/PrivateCorp/SecretRepo/pull/42";

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        int wsId;
        int taskId;
        int attId;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();

            db.SystemSettings.AddRange(
                new SystemSetting { Key = ShowcaseScrubber.OperationsPausedSettingKey, Value = "true" },
                new SystemSetting { Key = ApiKeySecretConstants.LegacyOpenAiApiKeyConfigPath, Value = secretOpenAi },
                new SystemSetting { Key = "Custom.Config", Value = "{\"apiKey\":\"sk-live-secret12345678901234\"}" });

            var ws = new Workspace
            {
                Name = "PrivateCorp Internal",
                RepositoryPath = @"C:\Users\alice\repos\PrivateCorp",
                Ext4MirrorPath = @"\\wsl.localhost\Ubuntu\home\alice\PrivateCorp",
                WslDistribution = "Ubuntu",
                GitHubSettings = new GitHubIntegrationSettings
                {
                    Enabled = true,
                    RepositoryOwner = "PrivateCorp",
                    RepositoryName = "SecretRepo",
                    ClientId = "IvSecretClient"
                }
            };
            var unselectedWs = new Workspace
            {
                Name = "Unselected Workspace",
                RepositoryPath = @"C:\Users\alice\repos\Ignored"
            };
            db.Workspaces.AddRange(ws, unselectedWs);
            await db.SaveChangesAsync();
            wsId = ws.Id;

            var task = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Fix PrivateCorp auth header leak",
                Description = $"Ensure {secretBearer} and {secretGitHub} are redacted in PrivateCorp.",
                Status = TaskOverallStatus.Ready,
                HasExecutionRun = true,
                IsDeferredByPause = true,
                PullRequestUrl = secretCredUrl,
                PipelineDataJson = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["StageSummary_impl"] = $"Pushed to {secretCredUrl} using {secretOpenAi} in C:\\Users\\alice\\work"
                })
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();
            taskId = task.Id;

            var conv = new Conversation
            {
                WorkspaceId = ws.Id,
                TaskId = task.Id,
                ConversationType = ConversationType.StageRun,
                StageId = StandardStageIds.Implementation,
                Status = StageExecutionStatus.Completed,
                Title = "PrivateCorp Implementation"
            };
            db.Conversations.Add(conv);
            await db.SaveChangesAsync();

            db.ConversationTurns.Add(new ConversationTurn
            {
                ConversationId = conv.Id,
                TurnIndex = 1,
                Role = StageTurnRole.Assistant,
                Content = $"Checked PrivateCorp config with {secretBearer} and {secretGitHub}"
            });

            db.ExecutionLogs.Add(new ExecutionLog
            {
                TaskId = task.Id,
                StageId = StandardStageIds.Implementation,
                Level = LogLevel.Information,
                Source = "PrivateCorpTool",
                Message = $"Token {secretOpenAi} used on C:\\Users\\alice\\PrivateCorp"
            });

            var attachment = new TaskAttachment
            {
                WorkspaceId = ws.Id,
                Title = "PrivateCorp Architecture Diagram",
                Slug = "arch-diagram",
                RelativePath = "001-arch.png",
                MarkdownPath = "001-spec.md",
                ContentKind = TaskAttachmentContentKind.Image,
                MediaType = "image/png",
                SourceKind = TaskAttachmentSourceKind.HostPath,
                SourceRef = hostTargetFile,
                IsSymlink = true,
                Sha256 = new string('c', 64),
                SizeBytes = pngBytes.Length
            };
            db.TaskAttachments.Add(attachment);
            await db.SaveChangesAsync();
            attId = attachment.Id;

            db.TaskAttachmentLinks.Add(new TaskAttachmentLink
            {
                TaskId = task.Id,
                TaskAttachmentId = attachment.Id
            });
            await db.SaveChangesAsync();
        }

        var recipe = new ShowcaseRecipe
        {
            WorkspaceSelection = new ShowcaseWorkspaceSelection
            {
                WorkspaceIds = [wsId],
                PrimaryWorkspaceId = wsId
            },
            Anonymization = new ShowcaseAnonymizationOptions
            {
                NormalizeHostPaths = true,
                WorkspaceRewrites =
                [
                    new WorkspaceRewriteRule
                    {
                        WorkspaceId = wsId,
                        Name = "Acme Cloud Platform",
                        Emoji = "🚀",
                        ColorCode = "#6366f1",
                        RepositoryPath = "/workspace/acme-platform",
                        GitHubOwner = "acme-oss",
                        GitHubRepo = "acme-platform"
                    }
                ],
                StringReplacements =
                [
                    new StringReplacementRule { Pattern = "PrivateCorp", Replacement = "AcmeCorp", IgnoreCase = false }
                ]
            }
        };
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(recipe, ShowcaseRecipeLoader.SerializerOptions));

        var result = await ShowcaseSnapshotPipeline.ExecuteAsync(
            new SnapshotCommandOptions(sourceDbPath, bundleDir, recipePath, attachmentsRoot, null, new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc)),
            TimeProvider.System,
            _ => { },
            _ => { });

        // Verify raw SQLite bytes / tables contain zero secrets, zero private identifiers, and reset pause flags
        var verifyOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={result.MainDbPath};Pooling=False;")
            .Options;

        await using (var verifyDb = new AppDbContext(verifyOptions))
        {
            var workspaces = await verifyDb.Workspaces.ToListAsync();
            Assert.Single(workspaces);
            Assert.Equal("Acme Cloud Platform", workspaces[0].Name);
            Assert.Equal("/workspace/acme-platform", workspaces[0].RepositoryPath);
            Assert.Null(workspaces[0].Ext4MirrorPath);
            Assert.Equal("acme-oss", workspaces[0].GitHubSettings.RepositoryOwner);
            Assert.Equal("acme-platform", workspaces[0].GitHubSettings.RepositoryName);

            var pausedSetting = await verifyDb.SystemSettings.FirstOrDefaultAsync(s => s.Key == ShowcaseScrubber.OperationsPausedSettingKey);
            Assert.NotNull(pausedSetting);
            Assert.Equal("false", pausedSetting.Value);
            Assert.DoesNotContain(verifyDb.SystemSettings, s => s.Key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));

            var curatedTasks = await verifyDb.Tasks.ToListAsync();
            Assert.All(curatedTasks, t => Assert.False(t.IsDeferredByPause));

            var targetTask = curatedTasks.Single(t => t.Id == taskId);
            Assert.DoesNotContain("PrivateCorp", targetTask.Title);
            Assert.Contains("AcmeCorp", targetTask.Title);
            Assert.DoesNotContain("hunter2secret", targetTask.PullRequestUrl ?? string.Empty);
            Assert.DoesNotContain(secretOpenAi, targetTask.PipelineDataJson ?? string.Empty);
            Assert.DoesNotContain(secretGitHub, targetTask.Description);
            Assert.DoesNotContain("eyJhbGciOi", targetTask.Description);
            Assert.DoesNotContain(@"C:\Users\alice", targetTask.PipelineDataJson ?? string.Empty);

            // Verify PipelineDataJson remains valid JSON after scrubbing
            using var parsedJson = JsonDocument.Parse(targetTask.PipelineDataJson!);
            Assert.Equal(JsonValueKind.Object, parsedJson.RootElement.ValueKind);

            var allLogs = await verifyDb.ExecutionLogs.ToListAsync();
            Assert.All(allLogs, l =>
            {
                Assert.DoesNotContain("PrivateCorp", l.Message);
                Assert.DoesNotContain(secretOpenAi, l.Message);
                Assert.DoesNotContain(@"C:\Users\alice", l.Message);
            });

            var allTurns = await verifyDb.ConversationTurns.ToListAsync();
            Assert.All(allTurns, t =>
            {
                Assert.DoesNotContain("PrivateCorp", t.Content ?? string.Empty);
                Assert.DoesNotContain(secretGitHub, t.Content ?? string.Empty);
                Assert.DoesNotContain("eyJhbGciOi", t.Content ?? string.Empty);
            });

            var att = await verifyDb.TaskAttachments.SingleAsync(a => a.Id == attId);
            Assert.False(att.IsSymlink);
            Assert.DoesNotContain("host-secret-docs", att.SourceRef);
            Assert.DoesNotContain("alice", att.SourceRef);
            Assert.Equal("001-arch.png", att.SourceRef);
        }

        // Materialized attachment files exist in bundle
        var bundledPrimary = Path.Combine(bundleDir, "attachments", "wks", wsId.ToString(), "001-arch.png");
        var bundledMd = Path.Combine(bundleDir, "attachments", "wks", wsId.ToString(), "001-spec.md");
        Assert.True(File.Exists(bundledPrimary));
        Assert.True(File.Exists(bundledMd));
        Assert.Equal(pngBytes, await File.ReadAllBytesAsync(bundledPrimary));

        // Overlay must also contain zero leaked secrets or private strings
        var overlayText = await File.ReadAllTextAsync(result.OverlayPath);
        Assert.DoesNotContain(secretOpenAi, overlayText);
        Assert.DoesNotContain(secretGitHub, overlayText);
        Assert.DoesNotContain("eyJhbGciOi", overlayText);
        Assert.DoesNotContain("PrivateCorp", overlayText);
        Assert.DoesNotContain("hunter2secret", overlayText);
    }

    [Fact]
    public void ScrubSecretsOnly_RedactsJsonPropertiesQuotedEnvVarsAndTokenUrls_WithoutCorruptingJson()
    {
        var jsonInput = """{"apiKey":"plain-secret-123","password":"pw-val","clientSecret":"cs-val","maxTokens":"4096"}""";
        var scrubbedJson = ShowcaseScrubber.ScrubSecretsOnly(jsonInput);

        using var doc = JsonDocument.Parse(scrubbedJson);
        Assert.Equal(ShowcaseScrubber.RedactedMarker, doc.RootElement.GetProperty("apiKey").GetString());
        Assert.Equal(ShowcaseScrubber.RedactedMarker, doc.RootElement.GetProperty("password").GetString());
        Assert.Equal(ShowcaseScrubber.RedactedMarker, doc.RootElement.GetProperty("clientSecret").GetString());
        Assert.Equal("4096", doc.RootElement.GetProperty("maxTokens").GetString());

        var envInput = "OPENAI_API_KEY=\"my-quoted-secret\" GITHUB_TOKEN='my-single-secret' https://tokenonly123@github.com/org/repo Authorization: Basic dXNlcjpwYXNz";
        var scrubbedEnv = ShowcaseScrubber.ScrubSecretsOnly(envInput);
        Assert.DoesNotContain("my-quoted-secret", scrubbedEnv);
        Assert.DoesNotContain("my-single-secret", scrubbedEnv);
        Assert.DoesNotContain("tokenonly123", scrubbedEnv);
        Assert.DoesNotContain("dXNlcjpwYXNz", scrubbedEnv);
        Assert.Contains("OPENAI_API_KEY=\"[REDACTED]\"", scrubbedEnv);
        Assert.Contains("GITHUB_TOKEN='[REDACTED]'", scrubbedEnv);
    }

    [Fact]
    public async Task Snapshot_PrunesUnselectedWorkspaceProfilesAndWorkflows_ScrubsProfilesStagesAndAttachments_AndHandlesSemicolonPath()
    {
        var sourceDbPath = Path.Combine(_tempDir, "source-full.db");
        var bundleDir = Path.Combine(_tempDir, "bundle;semi");
        var recipePath = Path.Combine(_tempDir, "recipe-full.json");
        var attachmentsRoot = Path.Combine(_tempDir, "att-root");
        var wsAttDir = Path.Combine(attachmentsRoot, ShowcaseOptions.WorkspaceAttachmentsSegment, "1");
        Directory.CreateDirectory(wsAttDir);
        await File.WriteAllTextAsync(Path.Combine(wsAttDir, "001-notes.md"), "PrivateCorp note with OPENAI_API_KEY=\"secret-in-md\" at \\\\wsl.localhost\\Ubuntu\\home\\alice\\repo");

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        int retainedWsId;
        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var keptWs = new Workspace
            {
                Name = "PrivateCorp Main",
                RepositoryPath = "C:/Users/alice/PrivateCorp",
                ContainerImage = "registry.privatecorp.local/ncf:1.0",
                ContainerName = "privatecorp-runner"
            };
            var droppedWs = new Workspace
            {
                Name = "Dropped Secret Ws",
                RepositoryPath = "C:/Users/alice/Dropped"
            };
            db.Workspaces.AddRange(keptWs, droppedWs);
            await db.SaveChangesAsync();
            retainedWsId = keptWs.Id;

            var droppedWf = new WorkflowDefinition
            {
                WorkspaceId = droppedWs.Id,
                Name = "Dropped Secret Workflow",
                Code = "dropped-secret-wf",
                Description = "Secret workflow on dropped workspace"
            };
            var keptWf = new WorkflowDefinition
            {
                WorkspaceId = keptWs.Id,
                Name = "PrivateCorp Custom Flow",
                Code = "privatecorp-flow",
                Description = "Runs on PrivateCorp"
            };
            db.WorkflowDefinitions.AddRange(droppedWf, keptWf);
            await db.SaveChangesAsync();

            db.StageDefinitions.Add(new StageDefinition
            {
                WorkflowId = keptWf.Id,
                StageId = "custom-gate",
                DisplayName = "PrivateCorp Gate",
                SequenceOrder = 1,
                QueueTier = StageQueueTier.Implementation,
                ConfigurationJson = """{"command":"dotnet test C:/Users/alice/PrivateCorp","apiKey":"plain-stage-key"}"""
            });

            db.AgentProfiles.AddRange(
                new AgentProfile
                {
                    Id = $"ws-{droppedWs.Id}:impl",
                    WorkspaceId = droppedWs.Id,
                    Name = "Dropped Private Profile",
                    ModelName = "internal-secret-model",
                    SystemPrompt = "Secret prompt"
                },
                new AgentProfile
                {
                    Id = $"ws-{keptWs.Id}:impl",
                    WorkspaceId = keptWs.Id,
                    Name = "PrivateCorp Coder",
                    ModelName = "qwen3-coder:32b",
                    HarnessConfigurationJson = """{"endpoint":"https://user:pass@privatecorp.local","token":"plain-profile-tok"}""",
                    SystemPrompt = "Working in C:/Users/alice/PrivateCorp",
                    StageDirectives = new Dictionary<string, string> { ["impl"] = "Follow PrivateCorp rules" }
                });

            var task = new ForgeTask
            {
                WorkspaceId = keptWs.Id,
                Title = "PrivateCorp Task",
                Status = TaskOverallStatus.Ready,
                HasExecutionRun = true,
                ExternalReferenceId = "PrivateCorp#99"
            };
            db.Tasks.Add(task);
            await db.SaveChangesAsync();

            db.TaskHistories.Add(new ForgeTaskHistory
            {
                TaskId = task.Id,
                Title = "PrivateCorp History",
                Description = "PrivateCorp Desc",
                Status = TaskOverallStatus.Open,
                ChangedBy = "alice@PrivateCorp",
                ExternalReferenceId = "PrivateCorp#99"
            });

            var att = new TaskAttachment
            {
                WorkspaceId = keptWs.Id,
                Title = "PrivateCorp Secret Diagram",
                Slug = "secret-diag",
                RelativePath = "001-notes.md",
                ContentKind = TaskAttachmentContentKind.PlainText,
                MediaType = "text/markdown",
                SourceKind = TaskAttachmentSourceKind.FileDrop,
                SourceRef = "001-notes.md",
                Sha256 = new string('a', 64),
                SizeBytes = 10
            };
            db.TaskAttachments.Add(att);
            await db.SaveChangesAsync();
            db.TaskAttachmentLinks.Add(new TaskAttachmentLink { TaskId = task.Id, TaskAttachmentId = att.Id });
            await db.SaveChangesAsync();
        }

        // Seed a stale file in bundle/attachments to verify cleanup on snapshot re-run
        var staleFile = Path.Combine(bundleDir, "attachments", "wks", "999", "stale.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(staleFile)!);
        await File.WriteAllTextAsync(staleFile, "stale");

        var recipe = new ShowcaseRecipe
        {
            WorkspaceSelection = new ShowcaseWorkspaceSelection { WorkspaceIds = [retainedWsId], PrimaryWorkspaceId = retainedWsId },
            Anonymization = new ShowcaseAnonymizationOptions
            {
                NormalizeHostPaths = true,
                StringReplacements = [new StringReplacementRule { Pattern = "PrivateCorp", Replacement = "AcmeCorp" }]
            }
        };
        await File.WriteAllTextAsync(recipePath, JsonSerializer.Serialize(recipe, ShowcaseRecipeLoader.SerializerOptions));

        var referenceNow = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc);
        var result = await ShowcaseSnapshotPipeline.ExecuteAsync(
            new SnapshotCommandOptions(sourceDbPath, bundleDir, recipePath, attachmentsRoot, null, referenceNow),
            TimeProvider.System,
            _ => { },
            _ => { });

        Assert.False(File.Exists(staleFile));

        var bundledMdText = await File.ReadAllTextAsync(Path.Combine(bundleDir, "attachments", "wks", retainedWsId.ToString(), "001-notes.md"));
        Assert.DoesNotContain("PrivateCorp", bundledMdText);
        Assert.DoesNotContain("secret-in-md", bundledMdText);
        Assert.DoesNotContain("alice", bundledMdText);

        var manifestJson = await File.ReadAllTextAsync(Path.Combine(bundleDir, "attachments", "wks", retainedWsId.ToString(), AttachmentConstants.ManifestFileName));
        Assert.DoesNotContain("PrivateCorp", manifestJson);
        Assert.Contains("AcmeCorp", manifestJson);

        var verifyOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = result.MainDbPath, Pooling = false }.ToString())
            .Options;

        await using var verifyDb = new AppDbContext(verifyOptions);
        Assert.DoesNotContain(await verifyDb.AgentProfiles.ToListAsync(), p => p.Name.Contains("Dropped") || p.Name.Contains("PrivateCorp"));
        Assert.DoesNotContain(await verifyDb.WorkflowDefinitions.ToListAsync(), w => w.Code == "dropped-secret-wf" || w.Name.Contains("PrivateCorp"));

        var keptProfile = await verifyDb.AgentProfiles.SingleAsync(p => p.Id == $"ws-{retainedWsId}:impl");
        Assert.Equal("AcmeCorp Coder", keptProfile.Name);
        Assert.DoesNotContain("plain-profile-tok", keptProfile.HarnessConfigurationJson ?? string.Empty);
        Assert.DoesNotContain("alice", keptProfile.SystemPrompt ?? string.Empty);
        Assert.Contains("AcmeCorp", keptProfile.StageDirectives!["impl"]);

        var keptStage = await verifyDb.StageDefinitions.SingleAsync(s => s.StageId == "custom-gate");
        Assert.Equal("AcmeCorp Gate", keptStage.DisplayName);
        Assert.DoesNotContain("plain-stage-key", keptStage.ConfigurationJson);
        Assert.DoesNotContain("alice", keptStage.ConfigurationJson);

        var keptWsAfter = await verifyDb.Workspaces.SingleAsync();
        Assert.DoesNotContain("PrivateCorp", keptWsAfter.ContainerImage ?? string.Empty);

        var keptHistory = await verifyDb.TaskHistories.FirstAsync();
        Assert.DoesNotContain("PrivateCorp", keptHistory.ChangedBy);
    }

    [Fact]
    public async Task DatabasePruner_AndAttachmentBundler_FailFastOnUnmatchedWorkspaceAndTraversal()
    {
        var dbPath = Path.Combine(_tempDir, "failfast.db");
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False;")
            .Options;

        await using var db = new AppDbContext(dbOptions);
        await db.EnsureDatabaseCreatedAndWalAsync();
        db.Workspaces.Add(new Workspace { Name = "Existing Ws", RepositoryPath = "/repo" });
        await db.SaveChangesAsync();

        var badRecipe = new ShowcaseRecipe
        {
            WorkspaceSelection = new ShowcaseWorkspaceSelection { WorkspaceNames = ["DoesNotExist"] }
        };
        await Assert.ThrowsAsync<ShowcaseCliException>(() => ShowcaseDatabasePruner.PruneAsync(db, badRecipe));

        Assert.Throws<ShowcaseCliException>(() =>
            ShowcaseAttachmentBundler.ResolveContainedPath(_tempDir, "../outside.txt", "RelativePath"));
        Assert.Throws<ShowcaseCliException>(() =>
            ShowcaseAttachmentBundler.ResolveContainedPath(_tempDir, Path.Combine(_tempDir, "rooted.txt"), "RelativePath"));
    }
}
