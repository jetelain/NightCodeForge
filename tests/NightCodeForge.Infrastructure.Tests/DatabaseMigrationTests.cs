using System.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests;

public class DatabaseMigrationTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly SqliteConnection _inMemoryConnection;

    public DatabaseMigrationTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"NCF_MigrationTest_{Guid.NewGuid():N}.db");
        _inMemoryConnection = new SqliteConnection("DataSource=:memory:");
        _inMemoryConnection.Open();
    }

    public void Dispose()
    {
        _inMemoryConnection.Dispose();
        SqliteConnection.ClearAllPools();

        try
        {
            if (File.Exists(_tempDbPath))
            {
                File.Delete(_tempDbPath);
            }

            var shm = $"{_tempDbPath}-shm";
            if (File.Exists(shm))
            {
                File.Delete(shm);
            }

            var wal = $"{_tempDbPath}-wal";
            if (File.Exists(wal))
            {
                File.Delete(wal);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_AppliesInitialCreateMigration_AndPopulatesHistoryTable()
    {
        // Arrange
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_inMemoryConnection)
            .Options;

        using var context = new AppDbContext(options);

        // Act
        await context.EnsureDatabaseCreatedAndWalAsync();

        // Assert - EF Core migration API checks
        var appliedMigrations = (await context.Database.GetAppliedMigrationsAsync()).ToList();
        var pendingMigrations = (await context.Database.GetPendingMigrationsAsync()).ToList();

        Assert.NotEmpty(appliedMigrations);
        Assert.Contains("20261019025958_InitialCreate", appliedMigrations);
        Assert.Contains("20261021065652_AddPortalScopingAndExecutionFlags", appliedMigrations);
        Assert.Empty(pendingMigrations);

        // Assert - Query physical __EFMigrationsHistory table directly
        using var command = _inMemoryConnection.CreateCommand();
        command.CommandText = "SELECT MigrationId, ProductVersion FROM __EFMigrationsHistory;";
        using var reader = await command.ExecuteReaderAsync();

        var historyRows = new List<(string MigrationId, string ProductVersion)>();
        while (await reader.ReadAsync())
        {
            historyRows.Add((reader.GetString(0), reader.GetString(1)));
        }

        Assert.Equal(23, historyRows.Count);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.InitialCreateMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddPortalScopingAndExecutionFlagsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddAgentProfileContextWindowTokensMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddStageQueueTierMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddIsDeferredByPauseToForgeTaskMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddWorkspaceGlobalSkillsSettingsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddWorkspaceEmojiAndColorCodeMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddAgentProfileMaxOutputTokensMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddSessionCostAndTokenMetricsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddWorkspaceGitHubSettingsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddForgeTaskGitHubPullRequestFieldsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddTaskHistoryGitHubFieldsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddTaskDifficultyAndProfileDifficultyOverridesMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddTaskAttachmentsAndLinksMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.DropAgentProfileMaxOutputTokensMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddWorkspaceUidMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddOpenAiSessionUsageCheckpointsMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.DropWorkspaceUseWslForContainersMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.RemapThinkingEffortAndDropThinkingTokenBudgetMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddSandboxCustomizationMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddWorkflowCapabilitiesAndExecutionModeMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddTaskKindAndParentHierarchyMigrationId);
        Assert.Contains(historyRows, h => h.MigrationId == AppDbContext.AddWorkspaceVerificationFieldsMigrationId);

        using var colCmd = _inMemoryConnection.CreateCommand();
        colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
        Assert.Equal(0L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));

        colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'ThinkingTokenBudget';";
        Assert.Equal(0L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));

        colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'UseWslForContainers';";
        Assert.Equal(0L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_EnablesWalAndOptimalPragmas_OnDiskDatabase()
    {
        // Arrange
        var connectionString = $"Data Source={_tempDbPath};";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;

        using var context = new AppDbContext(options);

        // Act
        await context.EnsureDatabaseCreatedAndWalAsync();

        // Assert pragmas
        using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode;";
            var journalMode = (string?)await cmd.ExecuteScalarAsync();
            Assert.Equal("wal", journalMode?.ToLowerInvariant());
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA synchronous;";
            var synchronous = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            // In SQLite: 0 = OFF, 1 = NORMAL, 2 = FULL, 3 = EXTRA
            Assert.Equal(1, synchronous);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA foreign_keys;";
            var foreignKeys = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.Equal(1, foreignKeys);
        }
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_CreatesAllSchemaTables_QueryableAndFunctional()
    {
        // Arrange
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_inMemoryConnection)
            .Options;

        using var context = new AppDbContext(options);
        await context.EnsureDatabaseCreatedAndWalAsync();

        // Act & Assert - verify all 16 DbSets are queryable and empty initially
        Assert.Equal(0, await context.Workspaces.CountAsync());
        Assert.Equal(0, await context.AgentProfiles.CountAsync());
        Assert.Equal(0, await context.Tasks.CountAsync());
        Assert.Equal(0, await context.TaskDependencies.CountAsync());
        Assert.Equal(0, await context.Questions.CountAsync());
        Assert.Equal(0, await context.StageCheckpoints.CountAsync());
        Assert.Equal(0, await context.StageExecutionRecords.CountAsync());
        Assert.Equal(0, await context.ExecutionLogs.CountAsync());
        Assert.Equal(0, await context.Conversations.CountAsync());
        Assert.Equal(0, await context.ConversationTurns.CountAsync());
        Assert.Equal(0, await context.SystemSettings.CountAsync());
        Assert.Equal(0, await context.WorkflowDefinitions.CountAsync());
        Assert.Equal(0, await context.StageDefinitions.CountAsync());
        Assert.Equal(0, await context.TaskHistories.CountAsync());
        Assert.Equal(0, await context.TaskAttachments.CountAsync());
        Assert.Equal(0, await context.TaskAttachmentLinks.CountAsync());

        // Insert and verify entities across key tables
        var ws = new Workspace
        {
            Name = "Migration Test Workspace",
            RepositoryPath = "/test/repo",
            DefaultBaseBranch = "main"
        };
        context.Workspaces.Add(ws);
        await context.SaveChangesAsync();

        var wf = new WorkflowDefinition
        {
            Name = "Migration Test Workflow",
            Code = "mig-test-wf",
            WorkspaceId = ws.Id
        };
        context.WorkflowDefinitions.Add(wf);

        var stage = new StageDefinition
        {
            Workflow = wf,
            StageId = "stage-test",
            DisplayName = "Test Stage",
            SequenceOrder = 1,
            Kind = WorkflowStageKind.Agentic,
            CsharpImplementationType = "test",
            ConfigurationJson = "{}"
        };
        context.StageDefinitions.Add(stage);

        var task = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Workflow = wf,
            Title = "Migrated Task",
            BaseBranch = "main"
        };
        context.Tasks.Add(task);
        await context.SaveChangesAsync();

        var history = new ForgeTaskHistory
        {
            TaskId = task.Id,
            Version = 1,
            Title = task.Title,
            Description = "Initial",
            Status = task.Status,
            Priority = 1,
            MergeMode = task.MergeMode,
            BaseBranch = task.BaseBranch,
            SerializedDependencies = "[]",
            ChangedAt = DateTime.UtcNow,
            ChangedBy = "system"
        };
        context.TaskHistories.Add(history);

        var setting = new SystemSetting
        {
            Key = "TestSettingKey",
            Value = "Enabled",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        context.SystemSettings.Add(setting);
        await context.SaveChangesAsync();

        Assert.True(ws.Id > 0);
        Assert.True(wf.Id > 0);
        Assert.True(stage.Id > 0);
        Assert.True(task.Id > 0);
        Assert.True(history.Id > 0);
        Assert.Equal("Enabled", (await context.SystemSettings.FindAsync("TestSettingKey"))?.Value);
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_IsIdempotent_WhenCalledMultipleTimes()
    {
        // Arrange
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_inMemoryConnection)
            .Options;

        using var context = new AppDbContext(options);

        // Act - call twice
        await context.EnsureDatabaseCreatedAndWalAsync();
        var ex = await Record.ExceptionAsync(() => context.EnsureDatabaseCreatedAndWalAsync());

        // Assert
        Assert.Null(ex);

        var appliedMigrations = (await context.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.Equal(23, appliedMigrations.Count);
        Assert.Contains(AppDbContext.InitialCreateMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddPortalScopingAndExecutionFlagsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddAgentProfileContextWindowTokensMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddStageQueueTierMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddIsDeferredByPauseToForgeTaskMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddWorkspaceGlobalSkillsSettingsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddWorkspaceEmojiAndColorCodeMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddAgentProfileMaxOutputTokensMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddSessionCostAndTokenMetricsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddWorkspaceGitHubSettingsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddForgeTaskGitHubPullRequestFieldsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddTaskHistoryGitHubFieldsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddTaskDifficultyAndProfileDifficultyOverridesMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddTaskAttachmentsAndLinksMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.DropAgentProfileMaxOutputTokensMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddWorkspaceUidMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddOpenAiSessionUsageCheckpointsMigrationId, appliedMigrations);
        Assert.Contains(AppDbContext.AddWorkspaceVerificationFieldsMigrationId, appliedMigrations);
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_DropsMaxOutputTokensColumn_WhenUpgradingPre1170Database()
    {
        using var legacyConn = new SqliteConnection("DataSource=:memory:");
        await legacyConn.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(legacyConn)
            .Options;

        using (var initialContext = new AppDbContext(options))
        {
            await initialContext.Database.MigrateAsync(AppDbContext.AddTaskAttachmentsAndLinksMigrationId);
        }

        using (var checkBefore = legacyConn.CreateCommand())
        {
            checkBefore.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
            Assert.Equal(1L, Convert.ToInt64(await checkBefore.ExecuteScalarAsync()));
        }

        using (var upgradedContext = new AppDbContext(options))
        {
            await upgradedContext.EnsureDatabaseCreatedAndWalAsync();
            var applied = (await upgradedContext.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Contains(AppDbContext.DropAgentProfileMaxOutputTokensMigrationId, applied);
        }

        using (var checkAfter = legacyConn.CreateCommand())
        {
            checkAfter.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
            Assert.Equal(0L, Convert.ToInt64(await checkAfter.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_BaselinesExistingPreMigrationDatabase_WithoutError()
    {
        // Arrange - Simulate a database previously initialized with EnsureCreatedAsync
        using var preMigrationConnection = new SqliteConnection("DataSource=:memory:");
        await preMigrationConnection.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(preMigrationConnection)
            .Options;

        // Create tables using EnsureCreatedAsync (bypassing migrations, like early dev)
        using (var initialContext = new AppDbContext(options))
        {
            await initialContext.Database.EnsureCreatedAsync();

            initialContext.Workspaces.Add(new Workspace
            {
                Name = "PreMigrationWorkspace",
                RepositoryPath = "/pre/migration",
                DefaultBaseBranch = "main"
            });
            await initialContext.SaveChangesAsync();
        }

        // Verify __EFMigrationsHistory does not exist yet
        using (var checkCmd = preMigrationConnection.CreateCommand())
        {
            checkCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory';";
            var count = Convert.ToInt64(await checkCmd.ExecuteScalarAsync());
            Assert.Equal(0, count);
        }

        // Act - Call EnsureDatabaseCreatedAndWalAsync()
        using (var migratedContext = new AppDbContext(options))
        {
            var ex = await Record.ExceptionAsync(() => migratedContext.EnsureDatabaseCreatedAndWalAsync());
            Assert.Null(ex);

            // Assert - migration recorded and existing data preserved
            var applied = (await migratedContext.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Contains(AppDbContext.InitialCreateMigrationId, applied);
            Assert.Contains(AppDbContext.DropAgentProfileMaxOutputTokensMigrationId, applied);

            using (var colCmd = preMigrationConnection.CreateCommand())
            {
                colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
                Assert.Equal(0L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));
            }

            var loadedWs = await migratedContext.Workspaces.FirstOrDefaultAsync(w => w.Name == "PreMigrationWorkspace");
            Assert.NotNull(loadedWs);
        }
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_BaselinesLegacyPreMigrationDatabaseWithMaxOutputTokens_AndDropsColumn()
    {
        using var legacyPreMigrationConn = new SqliteConnection("DataSource=:memory:");
        await legacyPreMigrationConn.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(legacyPreMigrationConn)
            .Options;

        using (var initialContext = new AppDbContext(options))
        {
            await initialContext.Database.EnsureCreatedAsync();
        }

        using (var alterCmd = legacyPreMigrationConn.CreateCommand())
        {
            alterCmd.CommandText = "ALTER TABLE AgentProfiles ADD COLUMN MaxOutputTokens INTEGER NULL; ALTER TABLE AgentProfiles ADD COLUMN ThinkingTokenBudget INTEGER NULL;";
            await alterCmd.ExecuteNonQueryAsync();
        }

        using (var checkBefore = legacyPreMigrationConn.CreateCommand())
        {
            checkBefore.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
            Assert.Equal(1L, Convert.ToInt64(await checkBefore.ExecuteScalarAsync()));
        }

        using (var migratedContext = new AppDbContext(options))
        {
            var ex = await Record.ExceptionAsync(() => migratedContext.EnsureDatabaseCreatedAndWalAsync());
            Assert.Null(ex);

            var applied = (await migratedContext.Database.GetAppliedMigrationsAsync()).ToList();
            Assert.Contains(AppDbContext.AddAgentProfileMaxOutputTokensMigrationId, applied);
            Assert.Contains(AppDbContext.DropAgentProfileMaxOutputTokensMigrationId, applied);
        }

        using (var checkAfter = legacyPreMigrationConn.CreateCommand())
        {
            checkAfter.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
            Assert.Equal(0L, Convert.ToInt64(await checkAfter.ExecuteScalarAsync()));
        }
    }

    [Fact]
    public async Task EnsureDatabaseCreatedAndWalAsync_PreExistingStages_BackfillsCorrectQueueTiers()
    {
        // Arrange - Database with tables created and pre-existing stages with default/unassigned QueueTier
        using var testConn = new SqliteConnection("DataSource=:memory:");
        await testConn.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(testConn)
            .Options;

        // Initialize schema using migrations
        using (var initialContext = new AppDbContext(options))
        {
            await initialContext.EnsureDatabaseCreatedAndWalAsync();

            var workflow = new WorkflowDefinition
            {
                Name = "Test Workflow",
                Code = "test-custom-workflow",
                Stages = new List<StageDefinition>
                {
                    new() { StageId = StandardStageIds.TaskReview, DisplayName = "Task Review", QueueTier = StageQueueTier.Implementation },
                    new() { StageId = StandardStageIds.CodeReviewAndFix, DisplayName = "Code Review", QueueTier = StageQueueTier.Implementation },
                    new() { StageId = StandardStageIds.PostReviewVerification, DisplayName = "Post Review", QueueTier = StageQueueTier.Implementation },
                    new() { StageId = StandardStageIds.Triage, DisplayName = "Triage", QueueTier = StageQueueTier.Implementation },
                    new() { StageId = StandardStageIds.Implementation, DisplayName = "Implementation", QueueTier = StageQueueTier.Implementation }
                }
            };
            initialContext.WorkflowDefinitions.Add(workflow);
            await initialContext.SaveChangesAsync();
        }

        // Force QueueTier = 2 across all stages in DB to simulate pre-existing stages prior to data migration
        using (var updateCmd = testConn.CreateCommand())
        {
            updateCmd.CommandText = "UPDATE StageDefinitions SET QueueTier = 2;";
            await updateCmd.ExecuteNonQueryAsync();
        }

        // Act - Call EnsureDatabaseCreatedAndWalAsync() which triggers BackfillStageQueueTiersAsync
        using (var migratedContext = new AppDbContext(options))
        {
            await migratedContext.EnsureDatabaseCreatedAndWalAsync();

            // Assert - Pre-existing stages have been backfilled with their canonical tiers
            var stages = await migratedContext.StageDefinitions
                .Where(s => s.Workflow != null && s.Workflow.Code == "test-custom-workflow")
                .ToListAsync();

            var taskReview = stages.First(s => s.StageId == StandardStageIds.TaskReview);
            var codeReview = stages.First(s => s.StageId == StandardStageIds.CodeReviewAndFix);
            var postReview = stages.First(s => s.StageId == StandardStageIds.PostReviewVerification);
            var triage = stages.First(s => s.StageId == StandardStageIds.Triage);
            var impl = stages.First(s => s.StageId == StandardStageIds.Implementation);

            Assert.Equal(StageQueueTier.TaskReview, taskReview.QueueTier);
            Assert.Equal(StageQueueTier.CodeReview, codeReview.QueueTier);
            Assert.Equal(StageQueueTier.CodeReview, postReview.QueueTier);
            Assert.Equal(StageQueueTier.TaskReview, triage.QueueTier);
            Assert.Equal(StageQueueTier.Implementation, impl.QueueTier);
        }
    }

    [Fact]
    public async Task RemapThinkingEffortAndDropThinkingTokenBudget_RemapsOrdinalsAndDifficultyOverridesJson_AndDropsColumn()
    {
        using var testConn = new SqliteConnection("DataSource=:memory:");
        await testConn.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(testConn)
            .Options;

        await using (var context = new AppDbContext(options))
        {
            var migrator = context.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync(AppDbContext.DropWorkspaceUseWslForContainersMigrationId);

            // Insert profiles with legacy ThinkingEffort values (0, 1, 2, 3=High, 4=CustomBudget) and DifficultyOverrides JSON
            using var insertCmd = testConn.CreateCommand();
            insertCmd.CommandText = @"
INSERT INTO AgentProfiles (Id, Name, HarnessId, ModelName, ThinkingEffort, ThinkingTokenBudget, Mode, SecurityTier, AllowNoTests, RoutingTarget, DifficultyOverrides)
VALUES
  ('p-none', 'None', 'crucible', 'm1', 0, NULL, 1, 0, 0, 0, NULL),
  ('p-low', 'Low', 'crucible', 'm1', 1, NULL, 1, 0, 0, 0, '{""Difficult"":{""HarnessId"":""crucible"",""ModelName"":""m2"",""ThinkingEffort"":2,""ThinkingTokenBudget"":null,""RoutingTarget"":0,""ContextWindowTokens"":null,""HarnessConfigurationJson"":null}}'),
  ('p-med', 'Med', 'crucible', 'm1', 2, NULL, 1, 0, 0, 0, '{}'),
  ('p-high', 'High', 'crucible', 'm1', 3, 4096, 1, 0, 0, 0, '{""Difficult"":{""HarnessId"":""crucible"",""ModelName"":""m2"",""ThinkingEffort"":3,""ThinkingTokenBudget"":8192,""RoutingTarget"":1,""ContextWindowTokens"":65536,""HarnessConfigurationJson"":null},""Expert"":{""HarnessId"":""acp"",""ModelName"":""gemini"",""ThinkingEffort"":4,""ThinkingTokenBudget"":16384,""RoutingTarget"":0,""ContextWindowTokens"":null,""HarnessConfigurationJson"":null}}'),
  ('p-custom', 'Custom', 'crucible', 'm1', 4, 12000, 1, 0, 0, 0, NULL);";
            await insertCmd.ExecuteNonQueryAsync();

            await context.EnsureDatabaseCreatedAndWalAsync();

            // Verify ThinkingTokenBudget column dropped
            using var colCmd = testConn.CreateCommand();
            colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'ThinkingTokenBudget';";
            Assert.Equal(0L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));

            // Verify profiles read back cleanly through EF Core value converters
            var profiles = await context.AgentProfiles.ToDictionaryAsync(p => p.Id);
            Assert.Equal(ThinkingEffort.None, profiles["p-none"].ThinkingEffort);
            Assert.Equal(ThinkingEffort.Low, profiles["p-low"].ThinkingEffort);
            Assert.Equal(ThinkingEffort.Medium, profiles["p-med"].ThinkingEffort);
            Assert.Equal(ThinkingEffort.ExtraHigh, profiles["p-high"].ThinkingEffort);
            Assert.Equal(ThinkingEffort.ExtraHigh, profiles["p-custom"].ThinkingEffort);

            Assert.Equal(ThinkingEffort.Medium, profiles["p-low"].DifficultyOverrides![TaskDifficulty.Difficult].ThinkingEffort);
            Assert.Empty(profiles["p-med"].DifficultyOverrides!);

            var highDiff = profiles["p-high"].DifficultyOverrides![TaskDifficulty.Difficult];
            Assert.Equal(ThinkingEffort.ExtraHigh, highDiff.ThinkingEffort);
            Assert.Equal(OllamaRoutingTarget.Local, highDiff.RoutingTarget);
            Assert.Equal(65536, highDiff.ContextWindowTokens);

            var highExp = profiles["p-high"].DifficultyOverrides![TaskDifficulty.Expert];
            Assert.Equal(ThinkingEffort.ExtraHigh, highExp.ThinkingEffort);
            Assert.Equal("acp", highExp.HarnessId);

            // Verify raw JSON no longer contains ThinkingTokenBudget and nested entries remain JSON objects (not double-encoded strings)
            using var rawCmd = testConn.CreateCommand();
            rawCmd.CommandText = "SELECT DifficultyOverrides, json_type(DifficultyOverrides, '$.Difficult') FROM AgentProfiles WHERE Id = 'p-high';";
            using var reader = await rawCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var rawJson = reader.GetString(0);
            Assert.DoesNotContain("ThinkingTokenBudget", rawJson);
            Assert.Equal("object", reader.GetString(1));
        }
    }

    [Fact]
    public async Task RemapThinkingEffortAndDropThinkingTokenBudget_HandlesEdgeCaseJsonAndCleanDownRollback()
    {
        using var testConn = new SqliteConnection("DataSource=:memory:");
        await testConn.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(testConn)
            .Options;

        await using var context = new AppDbContext(options);
        var migrator = context.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync(AppDbContext.DropWorkspaceUseWslForContainersMigrationId);

        using (var insertCmd = testConn.CreateCommand())
        {
            insertCmd.CommandText = @"
INSERT INTO AgentProfiles (Id, Name, HarnessId, ModelName, ThinkingEffort, ThinkingTokenBudget, Mode, SecurityTier, AllowNoTests, RoutingTarget, DifficultyOverrides)
VALUES
  ('p-edge-ok', 'EdgeOk', 'crucible', 'm1', 3, NULL, 1, 0, 0, 0, '{""Standard"":{""HarnessId"":""crucible"",""ModelName"":""m2"",""ThinkingEffort"":3},""Difficult"":{""HarnessId"":""crucible"",""ModelName"":""m3"",""ThinkingEffort"":null,""ThinkingTokenBudget"":4096},""Expert"":null}'),
  ('p-edge-malformed', 'Malformed', 'crucible', 'm1', 2, NULL, 1, 0, 0, 0, '{not valid json'),
  ('p-edge-array', 'Array', 'crucible', 'm1', 1, NULL, 1, 0, 0, 0, '[]');";
            await insertCmd.ExecuteNonQueryAsync();
        }

        // Apply Up()
        await migrator.MigrateAsync(AppDbContext.RemapThinkingEffortAndDropThinkingTokenBudgetMigrationId);

        using (var checkCmd = testConn.CreateCommand())
        {
            checkCmd.CommandText = @"
SELECT Id, ThinkingEffort, DifficultyOverrides
FROM AgentProfiles
WHERE Id IN ('p-edge-ok', 'p-edge-malformed', 'p-edge-array')
ORDER BY Id;";
            using var reader = await checkCmd.ExecuteReaderAsync();
            var rows = new Dictionary<string, (int Effort, string Overrides)>();
            while (await reader.ReadAsync())
            {
                rows[reader.GetString(0)] = (reader.GetInt32(1), reader.GetString(2));
            }

            Assert.Equal(4, rows["p-edge-ok"].Effort);
            using var okDoc = System.Text.Json.JsonDocument.Parse(rows["p-edge-ok"].Overrides);
            Assert.Equal(4, okDoc.RootElement.GetProperty("Standard").GetProperty("ThinkingEffort").GetInt32());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, okDoc.RootElement.GetProperty("Difficult").GetProperty("ThinkingEffort").ValueKind);
            Assert.False(okDoc.RootElement.GetProperty("Difficult").TryGetProperty("ThinkingTokenBudget", out _));
            Assert.Equal(System.Text.Json.JsonValueKind.Null, okDoc.RootElement.GetProperty("Expert").ValueKind);

            Assert.Equal(2, rows["p-edge-malformed"].Effort);
            Assert.Equal("{not valid json", rows["p-edge-malformed"].Overrides);
            Assert.Equal(1, rows["p-edge-array"].Effort);
            Assert.Equal("[]", rows["p-edge-array"].Overrides);
        }

        // Apply Down() and ensure nested objects are NOT double-encoded as JSON strings
        await migrator.MigrateAsync(AppDbContext.DropWorkspaceUseWslForContainersMigrationId);

        using (var colCmd = testConn.CreateCommand())
        {
            colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'ThinkingTokenBudget';";
            Assert.Equal(1L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));
        }

        using (var downCmd = testConn.CreateCommand())
        {
            downCmd.CommandText = "SELECT ThinkingEffort, DifficultyOverrides FROM AgentProfiles WHERE Id = 'p-edge-ok';";
            using var reader = await downCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(3, reader.GetInt32(0));
            using var downDoc = System.Text.Json.JsonDocument.Parse(reader.GetString(1));
            Assert.Equal(System.Text.Json.JsonValueKind.Object, downDoc.RootElement.GetProperty("Standard").ValueKind);
            Assert.Equal(3, downDoc.RootElement.GetProperty("Standard").GetProperty("ThinkingEffort").GetInt32());
            Assert.Equal(System.Text.Json.JsonValueKind.Object, downDoc.RootElement.GetProperty("Difficult").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, downDoc.RootElement.GetProperty("Difficult").GetProperty("ThinkingEffort").ValueKind);
            Assert.Equal(System.Text.Json.JsonValueKind.Null, downDoc.RootElement.GetProperty("Expert").ValueKind);
        }
    }

    [Fact]
    public async Task AddTaskKindAndParentHierarchy_AddsDefaults_AndRestrictsParentDelete()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_inMemoryConnection)
            .Options;

        await using var context = new AppDbContext(options);
        await context.EnsureDatabaseCreatedAndWalAsync();

        var ws = new Workspace
        {
            Name = "HierarchyTestWs",
            RepositoryPath = "/tmp/hierarchy-ws",
            DefaultBaseBranch = "main"
        };
        context.Workspaces.Add(ws);
        await context.SaveChangesAsync();

        var epic = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Parent Epic",
            Description = "Epic objective",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        };
        var defaultTask = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Default Task",
            Description = "Standard task",
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        };
        context.Tasks.AddRange(epic, defaultTask);
        await context.SaveChangesAsync();

        var child = new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Child Task",
            Description = "Child deliverable",
            ParentTaskId = epic.Id,
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        };
        context.Tasks.Add(child);
        await context.SaveChangesAsync();

        using (var cmd = _inMemoryConnection.CreateCommand())
        {
            cmd.CommandText = "SELECT Kind, ParentTaskId FROM Tasks WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", defaultTask.Id);
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(0, reader.GetInt32(0));
            Assert.True(reader.IsDBNull(1));
        }

        // Delete on a fresh DbContext so SQLite's ON DELETE RESTRICT foreign key constraint fires directly
        await using var deleteContext = new AppDbContext(options);
        var epicToDelete = await deleteContext.Tasks.SingleAsync(t => t.Id == epic.Id);
        deleteContext.Tasks.Remove(epicToDelete);
        await Assert.ThrowsAsync<DbUpdateException>(() => deleteContext.SaveChangesAsync());
    }
}
