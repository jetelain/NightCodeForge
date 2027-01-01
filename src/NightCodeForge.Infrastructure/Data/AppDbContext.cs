using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Infrastructure.Data;

/// <summary>
/// Entity Framework Core database context for NightCodeForge targeting SQLite with WAL mode.
/// </summary>
public class AppDbContext : DbContext
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<AgentProfile> AgentProfiles => Set<AgentProfile>();
    public DbSet<ForgeTask> Tasks => Set<ForgeTask>();
    public DbSet<TaskDependency> TaskDependencies => Set<TaskDependency>();
    public DbSet<Question> Questions => Set<Question>();
    public DbSet<StageCheckpoint> StageCheckpoints => Set<StageCheckpoint>();
    public DbSet<StageExecutionRecord> StageExecutionRecords => Set<StageExecutionRecord>();
    public DbSet<ExecutionLog> ExecutionLogs => Set<ExecutionLog>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationTurn> ConversationTurns => Set<ConversationTurn>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();
    public DbSet<WorkflowDefinition> WorkflowDefinitions => Set<WorkflowDefinition>();
    public DbSet<StageDefinition> StageDefinitions => Set<StageDefinition>();
    public DbSet<ForgeTaskHistory> TaskHistories => Set<ForgeTaskHistory>();
    public DbSet<TaskAttachment> TaskAttachments => Set<TaskAttachment>();
    public DbSet<TaskAttachmentLink> TaskAttachmentLinks => Set<TaskAttachmentLink>();
    public DbSet<OpenAiSessionUsageCheckpoint> OpenAiSessionUsageCheckpoints => Set<OpenAiSessionUsageCheckpoint>();
    public DbSet<SandboxEnvVarDefinition> SandboxEnvVarDefinitions => Set<SandboxEnvVarDefinition>();
    public DbSet<WorkspaceSandboxEnvVarBinding> WorkspaceSandboxEnvVarBindings => Set<WorkspaceSandboxEnvVarBinding>();
    public DbSet<SandboxReferenceMount> SandboxReferenceMounts => Set<SandboxReferenceMount>();
    public DbSet<WorkspaceSandboxReferenceBinding> WorkspaceSandboxReferenceBindings => Set<WorkspaceSandboxReferenceBinding>();

    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EnsureAddedWorkspaceUids();
        SyncSandboxCustomizationNormalizations();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EnsureAddedWorkspaceUids();
        SyncSandboxCustomizationNormalizations();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void SyncSandboxCustomizationNormalizations()
    {
        foreach (var entry in ChangeTracker.Entries<SandboxEnvVarDefinition>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                if (entry.State == EntityState.Added && entry.Entity.Uid == Guid.Empty)
                {
                    entry.Entity.Uid = Guid.NewGuid();
                }

                if (string.IsNullOrWhiteSpace(entry.Entity.Name))
                {
                    throw new SandboxCustomizationValidationException("Environment variable name must not be empty or whitespace.");
                }

                if (entry.Entity.IsSecret && entry.Entity.PlainValue is not null)
                {
                    throw new SandboxCustomizationValidationException(
                        $"Secret environment variable '{entry.Entity.Name}' must have a null PlainValue. Secret material must be stored exclusively in the OS keyring.");
                }

                entry.Entity.NormalizedName = SandboxCustomizationValidator.NormalizeEnvVarName(entry.Entity.Name);
            }
        }

        foreach (var entry in ChangeTracker.Entries<SandboxReferenceMount>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                if (entry.State == EntityState.Added && entry.Entity.Uid == Guid.Empty)
                {
                    entry.Entity.Uid = Guid.NewGuid();
                }

                if (string.IsNullOrWhiteSpace(entry.Entity.Alias))
                {
                    throw new SandboxCustomizationValidationException("Reference mount alias must not be empty or whitespace.");
                }

                entry.Entity.NormalizedAlias = SandboxCustomizationValidator.NormalizeAlias(entry.Entity.Alias);
            }
        }

        foreach (var entry in ChangeTracker.Entries<WorkspaceSandboxReferenceBinding>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.NormalizedAliasOverride = !string.IsNullOrWhiteSpace(entry.Entity.AliasOverride)
                    ? SandboxCustomizationValidator.NormalizeAlias(entry.Entity.AliasOverride)
                    : null;
            }
        }
    }

    private void EnsureAddedWorkspaceUids()
    {
        foreach (var entry in ChangeTracker.Entries<Workspace>())
        {
            if (entry.State == EntityState.Added && entry.Entity.Uid == Guid.Empty)
            {
                entry.Entity.Uid = Guid.NewGuid();
            }
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // 1. Workspace
        var gitHubSettingsConverter = new ValueConverter<GitHubIntegrationSettings, string>(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => string.IsNullOrWhiteSpace(v) ? new GitHubIntegrationSettings() : JsonSerializer.Deserialize<GitHubIntegrationSettings>(v, (JsonSerializerOptions?)null) ?? new GitHubIntegrationSettings());

        var gitHubSettingsComparer = new ValueComparer<GitHubIntegrationSettings>(
            (c1, c2) => JsonSerializer.Serialize(c1, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(c2, (JsonSerializerOptions?)null),
            c => c == null ? 0 : JsonSerializer.Serialize(c, (JsonSerializerOptions?)null).GetHashCode(),
            c => c == null ? new GitHubIntegrationSettings() : JsonSerializer.Deserialize<GitHubIntegrationSettings>(JsonSerializer.Serialize(c, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null)!);

        modelBuilder.Entity<Workspace>(b =>
        {
            b.HasKey(w => w.Id);
            b.Property(w => w.Uid).IsRequired();
            b.HasIndex(w => w.Uid).IsUnique();
            b.Property(w => w.Name).IsRequired().HasMaxLength(256);
            b.Property(w => w.RepositoryPath).IsRequired().HasMaxLength(1024);
            b.Property(w => w.DefaultBaseBranch).IsRequired().HasMaxLength(128);
            b.Property(w => w.ExecutionMode).HasConversion<int>();
            b.Property(w => w.ContainerImage).HasMaxLength(512);
            b.Property(w => w.ContainerName).HasMaxLength(256);
            b.Property(w => w.Ext4MirrorPath).HasMaxLength(1024);
            b.Property(w => w.WslDistribution).HasMaxLength(128);
            b.Property(w => w.BuildTimeoutSeconds);
            b.Property(w => w.TestTimeoutSeconds);
            b.Property(w => w.DefaultWorkflowId);
            b.Property(w => w.GlobalSkillsInjectionMode)
                .HasConversion<int>()
                .HasDefaultValue(GlobalSkillsInjectionMode.Inherit);
            b.Property(w => w.Emoji).HasMaxLength(16);
            b.Property(w => w.ColorCode).HasMaxLength(32);
            b.Property(w => w.DisabledGlobalSkillsJson)
                .HasMaxLength(4096);
            b.Property(w => w.LastVerifiedAtUtc);
            b.Property(w => w.LastVerifiedCommitSha)
                .HasMaxLength(WorkspaceVerificationConstants.MaxVerifiedCommitShaLength);
            b.Property(w => w.LastVerificationStatus)
                .HasConversion<int>();
            b.Property(w => w.LastVerificationSummary)
                .HasMaxLength(WorkspaceVerificationConstants.MaxVerificationSummaryLength);
            b.Property(w => w.GitHubSettings)
                .HasConversion(gitHubSettingsConverter)
                .Metadata.SetValueComparer(gitHubSettingsComparer);

            b.HasMany(w => w.Tasks)
                .WithOne(i => i.Workspace)
                .HasForeignKey(i => i.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(w => w.AgentProfiles)
                .WithOne(p => p.Workspace)
                .HasForeignKey(p => p.WorkspaceId)
                .OnDelete(DeleteBehavior.SetNull);

            b.HasMany(w => w.Workflows)
                .WithOne(wf => wf.Workspace)
                .HasForeignKey(wf => wf.WorkspaceId)
                .OnDelete(DeleteBehavior.SetNull);

            b.HasMany(w => w.Conversations)
                .WithOne(c => c.Workspace)
                .HasForeignKey(c => c.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(w => w.Attachments)
                .WithOne(a => a.Workspace)
                .HasForeignKey(a => a.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 2. AgentProfile
        var optFlagsConverter = new ValueConverter<LocalOptimizationFlags?, string?>(
            v => v == null ? null : JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<LocalOptimizationFlags>(v, (JsonSerializerOptions?)null));

        var optFlagsComparer = new ValueComparer<LocalOptimizationFlags?>(
            (c1, c2) => JsonSerializer.Serialize(c1, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(c2, (JsonSerializerOptions?)null),
            c => c == null ? 0 : JsonSerializer.Serialize(c, (JsonSerializerOptions?)null).GetHashCode(),
            c => c == null ? null : JsonSerializer.Deserialize<LocalOptimizationFlags>(JsonSerializer.Serialize(c, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null));

        var permittedToolsConverter = new ValueConverter<IReadOnlyList<string>?, string?>(
            v => v == null ? null : JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null));

        var permittedToolsComparer = new ValueComparer<IReadOnlyList<string>?>(
            (c1, c2) => (c1 == null && c2 == null) || (c1 != null && c2 != null && c1.SequenceEqual(c2)),
            c => c == null ? 0 : c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
            c => c == null ? null : c.ToList().AsReadOnly());

        var stageDirectivesConverter = new ValueConverter<Dictionary<string, string>?, string?>(
            v => v == null ? null : JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(v, (JsonSerializerOptions?)null));

        var stageDirectivesComparer = new ValueComparer<Dictionary<string, string>?>(
            (c1, c2) => JsonSerializer.Serialize(c1, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(c2, (JsonSerializerOptions?)null),
            c => c == null ? 0 : JsonSerializer.Serialize(c, (JsonSerializerOptions?)null).GetHashCode(),
            c => c == null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(JsonSerializer.Serialize(c, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null));

        var difficultyOverridesConverter = new ValueConverter<Dictionary<TaskDifficulty, DifficultyStageOverride>?, string?>(
            v => v == null ? null : JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<Dictionary<TaskDifficulty, DifficultyStageOverride>>(v, (JsonSerializerOptions?)null));

        var difficultyOverridesComparer = new ValueComparer<Dictionary<TaskDifficulty, DifficultyStageOverride>?>(
            (c1, c2) => JsonSerializer.Serialize(c1, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(c2, (JsonSerializerOptions?)null),
            c => c == null ? 0 : JsonSerializer.Serialize(c, (JsonSerializerOptions?)null).GetHashCode(),
            c => c == null ? null : JsonSerializer.Deserialize<Dictionary<TaskDifficulty, DifficultyStageOverride>>(JsonSerializer.Serialize(c, (JsonSerializerOptions?)null), (JsonSerializerOptions?)null));

        modelBuilder.Entity<AgentProfile>(b =>
        {
            b.HasKey(p => p.Id);
            b.Property(p => p.Id).HasMaxLength(128);
            b.Property(p => p.Name).IsRequired().HasMaxLength(256);
            b.Property(p => p.HarnessId).IsRequired().HasMaxLength(64);
            b.Property(p => p.ModelName).IsRequired().HasMaxLength(256);
            b.Property(p => p.ThinkingEffort).HasConversion<int>();
            b.Property(p => p.Mode).HasConversion<int>();
            b.Property(p => p.SecurityTier).HasConversion<int>();
            b.Property(p => p.RoutingTarget).HasConversion<int>().HasDefaultValue(OllamaRoutingTarget.Auto);

            b.Property(p => p.OptimizationFlags)
                .HasConversion(optFlagsConverter)
                .Metadata.SetValueComparer(optFlagsComparer);

            b.Property(p => p.PermittedTools)
                .HasConversion(permittedToolsConverter)
                .Metadata.SetValueComparer(permittedToolsComparer);

            b.Property(p => p.StageDirectives)
                .HasConversion(stageDirectivesConverter)
                .Metadata.SetValueComparer(stageDirectivesComparer);

            b.Property(p => p.DifficultyOverrides)
                .HasConversion(difficultyOverridesConverter)
                .Metadata.SetValueComparer(difficultyOverridesComparer);
        });

        // 3. ForgeTask
        modelBuilder.Entity<ForgeTask>(b =>
        {
            b.HasKey(i => i.Id);
            b.Property(i => i.Title).IsRequired().HasMaxLength(512);
            b.Property(i => i.Status).HasConversion<int>();
            b.Property(i => i.Kind).HasConversion<int>().HasDefaultValue(TaskKind.Task);
            b.Property(i => i.ParentTaskId);
            b.Property(i => i.Origin).HasConversion<int>().HasDefaultValue(TaskOrigin.Manual);
            b.Property(i => i.HasExecutionRun).HasDefaultValue(false);
            b.Property(i => i.MaxExecutedStageOrder).HasDefaultValue(0);
            b.Property(i => i.MergeMode).HasConversion<int>();
            b.Property(i => i.Difficulty).HasConversion<int>().HasDefaultValue(TaskDifficulty.Standard);
            b.Property(i => i.IsWaitingForHuman).HasDefaultValue(false);
            b.Property(i => i.IsDeferredByPause).HasDefaultValue(false);
            b.Property(i => i.InterruptedAgentProfileId).HasMaxLength(128);
            b.Property(i => i.InterruptedStageId).HasMaxLength(128);
            b.Property(i => i.CurrentStageId).HasMaxLength(128);
            b.Property(i => i.BaseBranch).IsRequired().HasMaxLength(128);
            b.Property(i => i.FeatureBranch).HasMaxLength(256);
            b.Property(i => i.LastHangfireJobId).HasMaxLength(128);
            b.Property(i => i.SquashCommitSha).HasMaxLength(64);
            b.Property(i => i.ExternalSource).HasMaxLength(64);
            b.Property(i => i.ExternalReferenceId).HasMaxLength(128);
            b.Property(i => i.PullRequestNumber);
            b.Property(i => i.PullRequestUrl).HasMaxLength(1024);
            b.Property(i => i.WorkflowId);
            b.Property(i => i.Version).HasDefaultValue(1);

            b.HasIndex(i => i.WorkspaceId);
            b.HasIndex(i => new { i.WorkspaceId, i.ParentTaskId });
            b.HasIndex(i => new { i.WorkspaceId, i.Origin, i.Status });
            b.HasIndex(i => new { i.WorkspaceId, i.HasExecutionRun });

            b.HasOne(i => i.ParentTask)
                .WithMany(p => p.ChildTasks)
                .HasForeignKey(i => i.ParentTaskId)
                .OnDelete(DeleteBehavior.Restrict);

            b.HasOne(i => i.Workflow)
                .WithMany(w => w.Tasks)
                .HasForeignKey(i => i.WorkflowId)
                .OnDelete(DeleteBehavior.Restrict);

            b.HasMany(i => i.Dependencies)
                .WithOne(d => d.ForgeTask)
                .HasForeignKey(d => d.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.DependentTasks)
                .WithOne(d => d.DependsOnTask)
                .HasForeignKey(d => d.DependsOnTaskId)
                .OnDelete(DeleteBehavior.Restrict);

            b.HasMany(i => i.Questions)
                .WithOne(q => q.ForgeTask)
                .HasForeignKey(q => q.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.Checkpoints)
                .WithOne(c => c.ForgeTask)
                .HasForeignKey(c => c.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.ExecutionRecords)
                .WithOne(r => r.ForgeTask)
                .HasForeignKey(r => r.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.ExecutionLogs)
                .WithOne(l => l.ForgeTask)
                .HasForeignKey(l => l.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.Conversations)
                .WithOne(c => c.ForgeTask)
                .HasForeignKey(c => c.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.History)
                .WithOne(h => h.ForgeTask)
                .HasForeignKey(h => h.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(i => i.AttachmentLinks)
                .WithOne(l => l.ForgeTask)
                .HasForeignKey(l => l.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 4. TaskDependency
        modelBuilder.Entity<TaskDependency>(b =>
        {
            b.HasKey(d => d.Id);
            b.HasIndex(d => new { d.TaskId, d.DependsOnTaskId }).IsUnique();
        });

        // 5. Question
        modelBuilder.Entity<Question>(b =>
        {
            b.HasKey(q => q.Id);
            b.Property(q => q.StageId).IsRequired().HasMaxLength(128);
            b.Property(q => q.Prompt).IsRequired();
            b.Property(q => q.QuestionType).HasConversion<int>();
            b.Property(q => q.Status).HasConversion<int>();
            b.Property(q => q.AgentProfileId).HasMaxLength(128);
            b.Property(q => q.BatchId).HasMaxLength(64);
            b.HasIndex(q => q.BatchId);
        });

        // 6. StageCheckpoint
        modelBuilder.Entity<StageCheckpoint>(b =>
        {
            b.HasKey(c => c.Id);
            b.Property(c => c.StageId).IsRequired().HasMaxLength(128);
            b.Property(c => c.GitCommitHash).IsRequired().HasMaxLength(64);
        });

        // 7. StageExecutionRecord
        modelBuilder.Entity<StageExecutionRecord>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.StageId).IsRequired().HasMaxLength(128);
            b.Property(r => r.StageKind).IsRequired().HasMaxLength(64);
            b.Property(r => r.AgentProfileId).IsRequired().HasMaxLength(128);
            b.Property(r => r.HarnessId).IsRequired().HasMaxLength(64);
            b.Property(r => r.ModelName).IsRequired().HasMaxLength(256);
            b.Property(r => r.Status).HasConversion<int>();
            b.Property(r => r.Cost);
            b.Property(r => r.ActualCloudCost);
            b.Property(r => r.ElectricityCost);
            b.Property(r => r.CloudSavings);
            b.Property(r => r.Currency).HasMaxLength(16);
            b.Property(r => r.CachedInputTokens);
        });

        // 8. ExecutionLog
        modelBuilder.Entity<ExecutionLog>(b =>
        {
            b.HasKey(l => l.Id);
            b.Property(l => l.StageId).HasMaxLength(128);
            b.Property(l => l.Level).HasConversion<int>();
            b.Property(l => l.Source).IsRequired().HasMaxLength(256);
            b.Property(l => l.Message).IsRequired();
        });

        // 9. SystemSetting
        modelBuilder.Entity<SystemSetting>(b =>
        {
            b.HasKey(s => s.Key);
            b.Property(s => s.Key).HasMaxLength(128);
            b.Property(s => s.Value).IsRequired();
            b.Property(s => s.UpdatedAt).IsRequired();
        });

        // 10. Conversation
        modelBuilder.Entity<Conversation>(b =>
        {
            b.HasKey(c => c.Id);
            b.Property(c => c.ConversationType).HasConversion<int>();
            b.Property(c => c.Title).HasMaxLength(256);
            b.Property(c => c.StageId).IsRequired().HasMaxLength(128);
            b.Property(c => c.StageKind).HasConversion<int>();
            b.Property(c => c.Status).HasConversion<int>();
            b.Property(c => c.AgentProfileId).HasMaxLength(128);
            b.Property(c => c.HarnessId).HasMaxLength(64);
            b.Property(c => c.ModelName).HasMaxLength(256);
            b.Property(c => c.TranscriptFileName).HasMaxLength(256);
            b.Property(c => c.Cost);
            b.Property(c => c.ActualCloudCost);
            b.Property(c => c.ElectricityCost);
            b.Property(c => c.CloudSavings);
            b.Property(c => c.Currency).HasMaxLength(16);
            b.Property(c => c.InputTokens);
            b.Property(c => c.OutputTokens);
            b.Property(c => c.CachedInputTokens);

            b.HasIndex(c => new { c.TaskId, c.StageId, c.AttemptIndex });
            b.HasIndex(c => c.WorkspaceId);

            b.HasOne(c => c.ForgeTask)
                .WithMany(t => t.Conversations)
                .HasForeignKey(c => c.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(c => c.Workspace)
                .WithMany(w => w.Conversations)
                .HasForeignKey(c => c.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(c => c.Turns)
                .WithOne(t => t.Conversation)
                .HasForeignKey(t => t.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 11. ConversationTurn
        modelBuilder.Entity<ConversationTurn>(b =>
        {
            b.HasKey(t => t.Id);
            b.Property(t => t.Role).HasConversion<int>();
            b.Property(t => t.ToolName).HasMaxLength(128);

            b.HasIndex(t => new { t.ConversationId, t.TurnIndex });
        });

        // 12. WorkflowDefinition
        modelBuilder.Entity<WorkflowDefinition>(b =>
        {
            b.HasKey(w => w.Id);
            b.Property(w => w.Name).IsRequired().HasMaxLength(256);
            b.Property(w => w.Code).IsRequired().HasMaxLength(128);
            b.Property(w => w.Icon).HasMaxLength(32).HasDefaultValue("⚡");
            b.Property(w => w.Description).HasMaxLength(2048);
            b.Property(w => w.IsDefault).HasDefaultValue(false);
            b.Property(w => w.ExecutionMode).HasConversion<int>().HasDefaultValue(WorkflowExecutionMode.BranchAndMerge);

            b.HasIndex(w => w.Code).IsUnique();

            b.HasOne(w => w.Workspace)
                .WithMany(ws => ws.Workflows)
                .HasForeignKey(w => w.WorkspaceId)
                .OnDelete(DeleteBehavior.SetNull);

            b.HasMany(w => w.Stages)
                .WithOne(s => s.Workflow)
                .HasForeignKey(s => s.WorkflowId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(w => w.Tasks)
                .WithOne(t => t.Workflow)
                .HasForeignKey(t => t.WorkflowId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // 13. StageDefinition
        modelBuilder.Entity<StageDefinition>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.StageId).IsRequired().HasMaxLength(128);
            b.Property(s => s.DisplayName).IsRequired().HasMaxLength(256);
            b.Property(s => s.Icon).HasMaxLength(32).HasDefaultValue("⚙️");
            b.Property(s => s.SequenceOrder).IsRequired();
            b.Property(s => s.Kind).HasConversion<int>();
            b.Property(s => s.QueueTier).HasConversion<int>().IsRequired();
            b.Property(s => s.CsharpImplementationType).IsRequired().HasMaxLength(256);
            b.Property(s => s.ConfigurationJson).IsRequired();
            b.Property(s => s.IsConflictResolutionTarget).HasDefaultValue(false);
            b.Property(s => s.RequiresNonEmptyDiff).HasDefaultValue(false);

            b.HasIndex(s => new { s.WorkflowId, s.StageId }).IsUnique();
            b.HasIndex(s => new { s.WorkflowId, s.SequenceOrder });

            b.HasOne(s => s.Workflow)
                .WithMany(w => w.Stages)
                .HasForeignKey(s => s.WorkflowId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 14. ForgeTaskHistory
        modelBuilder.Entity<ForgeTaskHistory>(b =>
        {
            b.ToTable("TaskHistories");
            b.HasKey(h => h.Id);
            b.Property(h => h.Version).IsRequired();
            b.Property(h => h.Title).IsRequired().HasMaxLength(512);
            b.Property(h => h.Description).IsRequired();
            b.Property(h => h.Status).HasConversion<int>();
            b.Property(h => h.Priority).IsRequired();
            b.Property(h => h.MergeMode).HasConversion<int>();
            b.Property(h => h.Difficulty).HasConversion<int>().HasDefaultValue(TaskDifficulty.Standard);
            b.Property(h => h.BaseBranch).IsRequired().HasMaxLength(128);
            b.Property(h => h.FeatureBranch).HasMaxLength(256);
            b.Property(h => h.CurrentStageId).HasMaxLength(128);
            b.Property(h => h.ExternalSource).HasMaxLength(64);
            b.Property(h => h.ExternalReferenceId).HasMaxLength(128);
            b.Property(h => h.PullRequestNumber);
            b.Property(h => h.PullRequestUrl).HasMaxLength(1024);
            b.Property(h => h.SerializedDependencies).IsRequired();
            b.Property(h => h.ChangedAt).IsRequired();
            b.Property(h => h.ChangedBy).IsRequired().HasMaxLength(128);
            b.Property(h => h.ChangeReason).HasMaxLength(1024);

            b.HasIndex(h => new { h.TaskId, h.Version }).IsUnique();
            b.HasIndex(h => h.ChangedAt);

            b.HasOne(h => h.ForgeTask)
                .WithMany(t => t.History)
                .HasForeignKey(h => h.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 15. TaskAttachment
        modelBuilder.Entity<TaskAttachment>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.Title).IsRequired().HasMaxLength(512);
            b.Property(a => a.Slug).IsRequired().HasMaxLength(128);
            b.Property(a => a.RelativePath).IsRequired().HasMaxLength(512);
            b.Property(a => a.MarkdownPath).HasMaxLength(512);
            b.Property(a => a.ContentKind).HasConversion<int>();
            b.Property(a => a.MediaType).IsRequired().HasMaxLength(128);
            b.Property(a => a.WidthPx);
            b.Property(a => a.HeightPx);
            b.Property(a => a.SourceKind).HasConversion<int>();
            b.Property(a => a.SourceRef).IsRequired().HasMaxLength(2048);
            b.Property(a => a.IsSymlink).HasDefaultValue(false);
            b.Property(a => a.Sha256).IsRequired().HasMaxLength(64);
            b.Property(a => a.SizeBytes).IsRequired();
            b.Property(a => a.CreatedAt).IsRequired();

            b.HasIndex(a => a.WorkspaceId);
            b.HasIndex(a => new { a.WorkspaceId, a.Sha256 }).IsUnique();

            b.HasOne(a => a.Workspace)
                .WithMany(w => w.Attachments)
                .HasForeignKey(a => a.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasMany(a => a.TaskLinks)
                .WithOne(l => l.TaskAttachment)
                .HasForeignKey(l => l.TaskAttachmentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 16. TaskAttachmentLink
        modelBuilder.Entity<TaskAttachmentLink>(b =>
        {
            b.HasKey(l => l.Id);
            b.HasIndex(l => l.TaskAttachmentId);
            b.HasIndex(l => new { l.TaskId, l.TaskAttachmentId }).IsUnique();

            b.HasOne(l => l.ForgeTask)
                .WithMany(t => t.AttachmentLinks)
                .HasForeignKey(l => l.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(l => l.TaskAttachment)
                .WithMany(a => a.TaskLinks)
                .HasForeignKey(l => l.TaskAttachmentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 17. OpenAiSessionUsageCheckpoint (no foreign keys: transient session IDs & independent TTL pruning)
        modelBuilder.Entity<OpenAiSessionUsageCheckpoint>(b =>
        {
            b.HasKey(c => c.SessionId);
            b.Property(c => c.SessionId)
                .IsRequired()
                .HasMaxLength(OpenAiSessionUsageCheckpoint.MaxSessionIdLength);
            b.Property(c => c.AccumulatedRequests).IsRequired();
            b.Property(c => c.AccumulatedInputTokens).IsRequired();
            b.Property(c => c.AccumulatedCachedInputTokens).IsRequired();
            b.Property(c => c.AccumulatedOutputTokens).IsRequired();
            b.Property(c => c.AccumulatedElapsedMs).IsRequired();
            b.Property(c => c.AccumulatedTotalCostUsd);
            b.Property(c => c.FlushedRequests).IsRequired();
            b.Property(c => c.FlushedInputTokens).IsRequired();
            b.Property(c => c.FlushedCachedInputTokens).IsRequired();
            b.Property(c => c.FlushedOutputTokens).IsRequired();
            b.Property(c => c.FlushedElapsedMs).IsRequired();
            b.Property(c => c.FlushedTotalCostUsd);
            b.Property(c => c.LastSeenAtUtc).IsRequired();
            b.HasIndex(c => c.LastSeenAtUtc);
        });

        // 18. SandboxEnvVarDefinition (WorkspaceId == null is Global; Cascade delete prevents promotion to Global)
        modelBuilder.Entity<SandboxEnvVarDefinition>(b =>
        {
            b.ToTable("SandboxEnvVarDefinitions", t =>
                t.HasCheckConstraint(
                    "CK_SandboxEnvVarDefinitions_SecretPlainValueNull",
                    "\"IsSecret\" = 0 OR \"PlainValue\" IS NULL"));
            b.HasKey(e => e.Id);
            b.Property(e => e.Uid).IsRequired();
            b.HasIndex(e => e.Uid).IsUnique();
            b.Property(e => e.Name).IsRequired().HasMaxLength(SandboxCustomizationConstants.MaxNameLength);
            b.Property(e => e.NormalizedName).IsRequired().HasMaxLength(SandboxCustomizationConstants.MaxNameLength);
            b.Property(e => e.PlainValue).HasMaxLength(SandboxCustomizationConstants.MaxPlainValueLength);
            b.Property(e => e.IsSecret).IsRequired();
            b.Property(e => e.ExposurePolicy).HasConversion<int>().IsRequired();
            b.Property(e => e.AllowInReadOnlyIdeation).IsRequired();
            b.Property(e => e.Description).HasMaxLength(SandboxCustomizationConstants.MaxDescriptionLength);
            b.Property(e => e.CreatedAt).IsRequired();
            b.Property(e => e.UpdatedAt).IsRequired();

            b.HasIndex(e => e.NormalizedName)
                .IsUnique()
                .HasFilter("\"WorkspaceId\" IS NULL");

            b.HasIndex(e => new { e.WorkspaceId, e.NormalizedName })
                .IsUnique()
                .HasFilter("\"WorkspaceId\" IS NOT NULL");

            b.HasOne(e => e.Workspace)
                .WithMany(w => w.SandboxEnvVarDefinitions)
                .HasForeignKey(e => e.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 19. WorkspaceSandboxEnvVarBinding
        modelBuilder.Entity<WorkspaceSandboxEnvVarBinding>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.IsEnabled).IsRequired();
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.UpdatedAt).IsRequired();

            b.HasIndex(x => new { x.WorkspaceId, x.EnvVarDefinitionId }).IsUnique();
            b.HasIndex(x => x.EnvVarDefinitionId);

            b.HasOne(x => x.Workspace)
                .WithMany(w => w.SandboxEnvVarBindings)
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(x => x.EnvVarDefinition)
                .WithMany(e => e.WorkspaceBindings)
                .HasForeignKey(x => x.EnvVarDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 20. SandboxReferenceMount (WorkspaceId == null is Global; Cascade delete prevents promotion to Global)
        modelBuilder.Entity<SandboxReferenceMount>(b =>
        {
            b.ToTable("SandboxReferenceMounts", t =>
                t.HasCheckConstraint(
                    "CK_SandboxReferenceMounts_SourceKindExclusivity",
                    "(\"SourceKind\" = 0 AND \"TargetWorkspaceUid\" IS NOT NULL AND \"HostDirectoryPath\" IS NULL) OR (\"SourceKind\" = 1 AND \"TargetWorkspaceUid\" IS NULL AND \"HostDirectoryPath\" IS NOT NULL)"));
            b.HasKey(m => m.Id);
            b.Property(m => m.Uid).IsRequired();
            b.HasIndex(m => m.Uid).IsUnique();
            b.Property(m => m.Alias).IsRequired().HasMaxLength(SandboxCustomizationConstants.MaxAliasLength);
            b.Property(m => m.NormalizedAlias).IsRequired().HasMaxLength(SandboxCustomizationConstants.MaxAliasLength);
            b.Property(m => m.SourceKind).HasConversion<int>().IsRequired();
            b.Property(m => m.TargetWorkspaceUid);
            b.Property(m => m.HostDirectoryPath).HasMaxLength(SandboxCustomizationConstants.MaxHostDirectoryPathLength);
            b.Property(m => m.Description).HasMaxLength(SandboxCustomizationConstants.MaxDescriptionLength);
            b.Property(m => m.CreatedAt).IsRequired();
            b.Property(m => m.UpdatedAt).IsRequired();

            b.HasIndex(m => m.NormalizedAlias)
                .IsUnique()
                .HasFilter("\"WorkspaceId\" IS NULL");

            b.HasIndex(m => new { m.WorkspaceId, m.NormalizedAlias })
                .IsUnique()
                .HasFilter("\"WorkspaceId\" IS NOT NULL");

            b.HasIndex(m => m.TargetWorkspaceUid);

            b.HasOne(m => m.Workspace)
                .WithMany(w => w.SandboxReferenceMounts)
                .HasForeignKey(m => m.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 21. WorkspaceSandboxReferenceBinding
        modelBuilder.Entity<WorkspaceSandboxReferenceBinding>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.AliasOverride).HasMaxLength(SandboxCustomizationConstants.MaxAliasLength);
            b.Property(x => x.NormalizedAliasOverride).HasMaxLength(SandboxCustomizationConstants.MaxAliasLength);
            b.Property(x => x.DescriptionOverride).HasMaxLength(SandboxCustomizationConstants.MaxDescriptionLength);
            b.Property(x => x.CreatedAt).IsRequired();
            b.Property(x => x.UpdatedAt).IsRequired();

            b.HasIndex(x => new { x.WorkspaceId, x.ReferenceMountId }).IsUnique();
            b.HasIndex(x => x.ReferenceMountId);

            b.HasIndex(x => new { x.WorkspaceId, x.NormalizedAliasOverride })
                .IsUnique()
                .HasFilter("\"NormalizedAliasOverride\" IS NOT NULL");

            b.HasOne(x => x.Workspace)
                .WithMany(w => w.SandboxReferenceBindings)
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(x => x.ReferenceMount)
                .WithMany(m => m.WorkspaceBindings)
                .HasForeignKey(x => x.ReferenceMountId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    /// <summary>
    /// Environment variable used to seed the SQLite autoincrement sequence for Workspaces (e.g. in E2E tests).
    /// </summary>
    public const string WorkspaceIdSeedEnvironmentVariable = "NCF_WORKSPACE_ID_SEED";

    /// <summary>
    /// Default workspace ID seed used in end-to-end tests to avoid colliding with user/production workspaces.
    /// </summary>
    public const int DefaultE2EWorkspaceIdSeed = 1_001_000;

    /// <summary>
    /// Migration identifier for the initial schema creation.
    /// </summary>
    public const string InitialCreateMigrationId = "20261019025958_InitialCreate";

    /// <summary>
    /// Migration identifier for portal scoping and execution flags.
    /// </summary>
    public const string AddPortalScopingAndExecutionFlagsMigrationId = "20261021065652_AddPortalScopingAndExecutionFlags";

    /// <summary>
    /// Migration identifier for agent profile context window tokens.
    /// </summary>
    public const string AddAgentProfileContextWindowTokensMigrationId = "20261022031751_AddAgentProfileContextWindowTokens";

    /// <summary>
    /// Migration identifier for stage queue tier.
    /// </summary>
    public const string AddStageQueueTierMigrationId = "20261024032000_AddStageQueueTier";

    /// <summary>
    /// Migration identifier for task deferred by pause flag.
    /// </summary>
    public const string AddIsDeferredByPauseToForgeTaskMigrationId = "20261024100331_AddIsDeferredByPauseToForgeTask";

    /// <summary>
    /// Migration identifier for workspace global skills settings.
    /// </summary>
    public const string AddWorkspaceGlobalSkillsSettingsMigrationId = "20261030103014_AddWorkspaceGlobalSkillsSettings";

    /// <summary>
    /// Migration identifier for workspace emoji and color code.
    /// </summary>
    public const int SqliteBusyTimeoutSeconds = 30;

    public const string AddWorkspaceEmojiAndColorCodeMigrationId = "20261102181531_AddWorkspaceEmojiAndColorCode";

    /// <summary>
    /// Migration identifier for agent profile max output tokens.
    /// </summary>
    public const string AddAgentProfileMaxOutputTokensMigrationId = "20261110074050_AddAgentProfileMaxOutputTokens";

    /// <summary>
    /// Migration identifier for stage execution record and conversation cost and token metrics.
    /// </summary>
    public const string AddSessionCostAndTokenMetricsMigrationId = "20261110110000_AddSessionCostAndTokenMetrics";

    /// <summary>
    /// Migration identifier for workspace GitHub integration settings.
    /// </summary>
    public const string AddWorkspaceGitHubSettingsMigrationId = "20261111155548_AddWorkspaceGitHubSettings";

    /// <summary>
    /// Migration identifier for ForgeTask GitHub Pull Request and external source tracking fields.
    /// </summary>
    public const string AddForgeTaskGitHubPullRequestFieldsMigrationId = "20261114000000_AddForgeTaskGitHubPullRequestFields";

    /// <summary>
    /// Migration identifier for ForgeTaskHistory GitHub external source and Pull Request audit fields.
    /// </summary>
    public const string AddTaskHistoryGitHubFieldsMigrationId = "20261114185639_AddTaskHistoryGitHubFields";

    /// <summary>
    /// Migration identifier for task difficulty classification and agent profile difficulty overrides.
    /// </summary>
    public const string AddTaskDifficultyAndProfileDifficultyOverridesMigrationId = "20261116180000_AddTaskDifficultyAndProfileDifficultyOverrides";

    /// <summary>
    /// Migration identifier for workspace TaskAttachments and TaskAttachmentLinks tables.
    /// </summary>
    public const string AddTaskAttachmentsAndLinksMigrationId = "20261117104908_AddTaskAttachmentsAndLinks";

    /// <summary>
    /// Migration identifier dropping the unused MaxOutputTokens column from AgentProfiles.
    /// </summary>
    public const string DropAgentProfileMaxOutputTokensMigrationId = "20261129171143_DropAgentProfileMaxOutputTokens";

    /// <summary>
    /// Migration identifier adding immutable cross-machine Workspace.Uid.
    /// </summary>
    public const string AddWorkspaceUidMigrationId = "20261210132121_AddWorkspaceUid";

    /// <summary>
    /// Migration identifier adding durable OpenAI session usage and cost checkpoints.
    /// </summary>
    public const string AddOpenAiSessionUsageCheckpointsMigrationId = "20261214162848_AddOpenAiSessionUsageCheckpoints";

    /// <summary>
    /// Migration identifier dropping obsolete Workspace.UseWslForContainers column (Step 11.94).
    /// </summary>
    public const string DropWorkspaceUseWslForContainersMigrationId = "20261217111529_DropWorkspaceUseWslForContainers";

    /// <summary>
    /// Migration identifier remapping ThinkingEffort ordinals (3 -> 4), updating DifficultyOverrides JSON,
    /// and dropping obsolete AgentProfiles.ThinkingTokenBudget column (Step 12.57).
    /// </summary>
    public const string RemapThinkingEffortAndDropThinkingTokenBudgetMigrationId = "20261219231755_RemapThinkingEffortAndDropThinkingTokenBudget";

    /// <summary>
    /// Migration identifier adding two-tier sandbox customization env var/secret metadata,
    /// read-only reference mounts, and workspace bindings (Step 12.55A).
    /// </summary>
    public const string AddSandboxCustomizationMigrationId = "20261230201409_AddSandboxCustomization";

    /// <summary>
    /// Migration ID for adding WorkflowDefinition.ExecutionMode and StageDefinition conflict/diff capability flags.
    /// </summary>
    public const string AddWorkflowCapabilitiesAndExecutionModeMigrationId = "20261231064936_AddWorkflowCapabilitiesAndExecutionMode";

    /// <summary>
    /// Migration ID for adding ForgeTask.Kind and 1-level ParentTaskId hierarchy (Step 12.54B).
    /// </summary>
    public const string AddTaskKindAndParentHierarchyMigrationId = "20261231071900_AddTaskKindAndParentHierarchy";

    /// <summary>
    /// Migration ID for adding nullable sandbox verification metadata columns to Workspaces (Step 12.75).
    /// </summary>
    public const string AddWorkspaceVerificationFieldsMigrationId = "20270101110000_AddWorkspaceVerificationFields";

    /// <summary>
    /// Ensures database migrations are applied and enables SQLite Write-Ahead Logging (WAL) and optimal concurrency pragmas.
    /// Also applies the workspace ID seed if configured via environment variables.
    /// </summary>
    public async Task EnsureDatabaseCreatedAndWalAsync(CancellationToken cancellationToken = default)
    {
        if (Database.IsSqlite())
        {
            await BaselineExistingPreMigrationDatabaseAsync(cancellationToken);
        }

        await Database.MigrateAsync(cancellationToken);

        if (Database.IsSqlite())
        {
            await Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;", cancellationToken);
            await Database.ExecuteSqlRawAsync("PRAGMA synchronous = NORMAL;", cancellationToken);
            await Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;", cancellationToken);
            await Database.ExecuteSqlRawAsync($"PRAGMA busy_timeout = {SqliteBusyTimeoutSeconds * 1000};", cancellationToken);

            await BackfillStageQueueTiersAsync(cancellationToken);
            await ApplyWorkspaceIdSeedIfConfiguredAsync(cancellationToken);
        }
        else
        {
            await BackfillStageQueueTiersAsync(cancellationToken);
        }
    }

    /// <summary>
    /// For pre-existing SQLite databases created prior to EF Core Migrations (via EnsureCreated),
    /// records the InitialCreate migration into __EFMigrationsHistory if the baseline schema already exists.
    /// This prevents 'table already exists' errors and transitions smoothly to the migration pipeline.
    /// </summary>
    private async Task BaselineExistingPreMigrationDatabaseAsync(CancellationToken cancellationToken)
    {
        var connection = Database.GetDbConnection();
        var shouldClose = false;
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
            shouldClose = true;
        }

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Workspaces';";
            var hasWorkspacesTable = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

            if (hasWorkspacesTable)
            {
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS ""__EFMigrationsHistory"" (
    ""MigrationId"" TEXT NOT NULL CONSTRAINT ""PK___EFMigrationsHistory"" PRIMARY KEY,
    ""ProductVersion"" TEXT NOT NULL
);";
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                cmd.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = @migId;";
                var p = cmd.CreateParameter();
                p.ParameterName = "@migId";
                p.Value = InitialCreateMigrationId;
                cmd.Parameters.Add(p);
                var isInitialMigrationRecorded = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (!isInitialMigrationRecorded)
                {
                    cmd.Parameters.Clear();
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + InitialCreateMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                // If the Tasks table already contains the HasExecutionRun column (e.g. EnsureCreatedAsync with current model),
                // baseline the AddPortalScopingAndExecutionFlags migration to prevent duplicate column addition.
                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Tasks') WHERE name = 'HasExecutionRun';";
                var hasExecutionRunColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasExecutionRunColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddPortalScopingAndExecutionFlagsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'ContextWindowTokens';";
                var hasContextWindowTokensColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasContextWindowTokensColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddAgentProfileContextWindowTokensMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('StageDefinitions') WHERE name = 'QueueTier';";
                var hasQueueTierColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasQueueTierColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddStageQueueTierMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Tasks') WHERE name = 'IsDeferredByPause';";
                var hasIsDeferredByPauseColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasIsDeferredByPauseColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddIsDeferredByPauseToForgeTaskMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'DisabledGlobalSkillsJson';";
                var hasDisabledGlobalSkillsJsonColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasDisabledGlobalSkillsJsonColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddWorkspaceGlobalSkillsSettingsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'ColorCode';";
                var hasColorCodeColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasColorCodeColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddWorkspaceEmojiAndColorCodeMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'MaxOutputTokens';";
                var hasMaxOutputTokensColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasMaxOutputTokensColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddAgentProfileMaxOutputTokensMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('StageExecutionRecords') WHERE name = 'Cost';";
                var hasCostColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasCostColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddSessionCostAndTokenMetricsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'GitHubSettings';";
                var hasGitHubSettingsColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasGitHubSettingsColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddWorkspaceGitHubSettingsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Tasks') WHERE name = 'PullRequestNumber';";
                var hasPullRequestNumberColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasPullRequestNumberColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddForgeTaskGitHubPullRequestFieldsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('TaskHistories') WHERE name = 'PullRequestNumber';";
                var hasHistoryPullRequestNumberColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasHistoryPullRequestNumberColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddTaskHistoryGitHubFieldsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Tasks') WHERE name = 'Difficulty';";
                var hasDifficultyColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasDifficultyColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddTaskDifficultyAndProfileDifficultyOverridesMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'TaskAttachments';";
                var hasTaskAttachmentsTable = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasTaskAttachmentsTable)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddTaskAttachmentsAndLinksMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'Uid';";
                var hasWorkspaceUidColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasWorkspaceUidColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddWorkspaceUidMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'OpenAiSessionUsageCheckpoints';";
                var hasOpenAiSessionUsageCheckpointsTable = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (hasOpenAiSessionUsageCheckpointsTable)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddOpenAiSessionUsageCheckpointsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name = 'UseWslForContainers';";
                var hasUseWslForContainersColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (!hasUseWslForContainersColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + DropWorkspaceUseWslForContainersMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('AgentProfiles') WHERE name = 'ThinkingTokenBudget';";
                var hasThinkingTokenBudgetColumn = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken)) > 0;

                if (!hasThinkingTokenBudgetColumn)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + RemapThinkingEffortAndDropThinkingTokenBudgetMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);

                    if (!hasMaxOutputTokensColumn)
                    {
                        cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddAgentProfileMaxOutputTokensMigrationId + @"', '10.0.12');";
                        await cmd.ExecuteNonQueryAsync(cancellationToken);

                        cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + DropAgentProfileMaxOutputTokensMigrationId + @"', '10.0.12');";
                        await cmd.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('SandboxEnvVarDefinitions', 'WorkspaceSandboxEnvVarBindings', 'SandboxReferenceMounts', 'WorkspaceSandboxReferenceBindings');";
                var sandboxCustomizationTableCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));

                if (sandboxCustomizationTableCount == 4)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddSandboxCustomizationMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = @"SELECT
                    (SELECT COUNT(*) FROM pragma_table_info('WorkflowDefinitions') WHERE name = 'ExecutionMode') +
                    (SELECT COUNT(*) FROM pragma_table_info('StageDefinitions') WHERE name IN ('IsConflictResolutionTarget', 'RequiresNonEmptyDiff'));";
                var workflowCapabilityColumnsCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));

                if (workflowCapabilityColumnsCount == 3)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddWorkflowCapabilitiesAndExecutionModeMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Tasks') WHERE name IN ('Kind', 'ParentTaskId');";
                var taskHierarchyColumnsCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));

                if (taskHierarchyColumnsCount == 2)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddTaskKindAndParentHierarchyMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }

                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Workspaces') WHERE name IN ('LastVerifiedAtUtc', 'LastVerifiedCommitSha', 'LastVerificationStatus', 'LastVerificationSummary');";
                var workspaceVerificationColumnsCount = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken));

                if (workspaceVerificationColumnsCount == 4)
                {
                    cmd.CommandText = @"INSERT OR IGNORE INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
VALUES ('" + AddWorkspaceVerificationFieldsMigrationId + @"', '10.0.12');";
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    /// <summary>
    /// Reads the workspace ID seed from the environment variable (or fallback) if set, and seeds sqlite_sequence.
    /// </summary>
    public async Task ApplyWorkspaceIdSeedIfConfiguredAsync(CancellationToken cancellationToken = default)
    {
        var rawValue = Environment.GetEnvironmentVariable(WorkspaceIdSeedEnvironmentVariable);

        if (!string.IsNullOrWhiteSpace(rawValue) && int.TryParse(rawValue, out var nextId) && nextId > 1)
        {
            await SeedWorkspaceIdSequenceAsync(nextId, cancellationToken);
        }
    }

    /// <summary>
    /// Seeds the SQLite autoincrement sequence for Workspaces so that the next generated Workspace ID is at least <paramref name="nextId"/>.
    /// In SQLite, autoincrement sequence values are tracked in the internal table 'sqlite_sequence' as nextId - 1.
    /// Handles both unseeded/empty tables (where no row exists in sqlite_sequence) and existing tables.
    /// </summary>
    public async Task SeedWorkspaceIdSequenceAsync(int nextId, CancellationToken cancellationToken = default)
    {
        if (!Database.IsSqlite())
        {
            return;
        }

        if (nextId <= 1)
        {
            return;
        }

        const string tableName = "Workspaces";
        var sequenceValue = nextId - 1;

        // Try updating existing sequence row if it is smaller than sequenceValue
        var rowsUpdated = await Database.ExecuteSqlRawAsync(
            "UPDATE sqlite_sequence SET seq = MAX(seq, {0}) WHERE name = {1};",
            new object[] { sequenceValue, tableName },
            cancellationToken);

        if (rowsUpdated == 0)
        {
            // If the row does not exist yet (table is newly created or empty), insert it.
            // Using NOT EXISTS ensures we don't insert a duplicate row if seq was already >= sequenceValue.
            await Database.ExecuteSqlRawAsync(
                "INSERT INTO sqlite_sequence (name, seq) SELECT {0}, {1} WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = {0});",
                new object[] { tableName, sequenceValue },
                cancellationToken);
        }
    }

    /// <summary>
    /// Seeds the standard global agent profiles (WorkspaceId == null) if not already present in the database.
    /// Preserves existing profiles and user configurations without overwriting them.
    /// </summary>
    public Task EnsureDefaultGlobalAgentProfilesAsync(
        string defaultModelName,
        CancellationToken cancellationToken = default)
        => EnsureDefaultGlobalAgentProfilesAsync(new DefaultLlmProviderOptions(DefaultModelId: defaultModelName), cancellationToken);

    /// <summary>
    /// Seeds the standard global agent profiles (WorkspaceId == null) using the configured LLM provider options
    /// if not already present in the database. Preserves existing profiles and user configurations without overwriting them.
    /// </summary>
    public async Task EnsureDefaultGlobalAgentProfilesAsync(
        ILlmProviderOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var standardProfiles = AgentProfile.CreateStandardGlobalProfiles(options);
        var existingGlobalProfiles = await AgentProfiles
            .Where(p => p.WorkspaceId == null)
            .ToListAsync(cancellationToken);

        var existingGlobalIds = existingGlobalProfiles
            .Select(p => p.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missingProfiles = standardProfiles
            .Where(p => !existingGlobalIds.Contains(p.Id))
            .ToList();

        if (missingProfiles.Count > 0)
        {
            AgentProfiles.AddRange(missingProfiles);
        }

        await ReconcileIdeationProfilesAsync(cancellationToken);
        await ReconcileTriageProfilesAsync(cancellationToken);
        await NormalizeLegacyPiRpcProfilesAsync(cancellationToken);

        if (ChangeTracker.HasChanges())
        {
            await SaveChangesAsync(cancellationToken);
        }
    }

    private async Task NormalizeLegacyPiRpcProfilesAsync(CancellationToken cancellationToken)
    {
        const string legacyPiRpcHarnessId = "pirpc";
        var allProfiles = await AgentProfiles.ToListAsync(cancellationToken);

        foreach (var profile in allProfiles)
        {
            if (string.Equals(profile.HarnessId, legacyPiRpcHarnessId, StringComparison.OrdinalIgnoreCase))
            {
                profile.HarnessId = StandardHarnessIds.Crucible;
            }

            if (profile.DifficultyOverrides is { Count: > 0 } &&
                profile.DifficultyOverrides.Values.Any(ov =>
                    ov != null && string.Equals(ov.HarnessId, legacyPiRpcHarnessId, StringComparison.OrdinalIgnoreCase)))
            {
                var updatedOverrides = profile.CloneDifficultyOverrides()!;
                foreach (var ov in updatedOverrides.Values)
                {
                    if (ov != null && string.Equals(ov.HarnessId, legacyPiRpcHarnessId, StringComparison.OrdinalIgnoreCase))
                    {
                        ov.HarnessId = StandardHarnessIds.Crucible;
                    }
                }

                profile.DifficultyOverrides = updatedOverrides;
            }
        }
    }

    /// <summary>
    /// Grants the host-level backlog mutation tools to stored ideation profiles (global and workspace-scoped)
    /// and refreshes the base persona when it still matches the unmodified legacy default.
    /// </summary>
    private static bool IsStandardLegacyIdeationToolSet(IReadOnlyCollection<string> tools) =>
        tools.Count == DefaultAgentTools.LegacyIdeation.Count &&
        DefaultAgentTools.LegacyIdeation.All(t => tools.Contains(t, StringComparer.OrdinalIgnoreCase));

    private async Task ReconcileIdeationProfilesAsync(CancellationToken cancellationToken)
    {
        var scopedSuffix = ":" + StandardStageIds.Ideation;
        var ideationProfiles = await AgentProfiles
            .Where(p => p.Id == StandardStageIds.Ideation || p.Id.EndsWith(scopedSuffix))
            .ToListAsync(cancellationToken);

        foreach (var profile in ideationProfiles)
        {
            if (profile.PermittedTools is { Count: > 0 })
            {
                var missingTools = CanonicalToolNames.BacklogMutationTools
                    .Where(t => !profile.PermittedTools.Contains(t, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                if (missingTools.Count > 0)
                {
                    profile.PermittedTools = profile.PermittedTools.Concat(missingTools).ToList();
                }

                // Standard Ideation tools gain write/edit (restricted to /workspace/memory/*.md by the sandbox).
                if (IsStandardLegacyIdeationToolSet(profile.PermittedTools))
                {
                    profile.PermittedTools = profile.PermittedTools
                        .Concat([CanonicalToolNames.Write, CanonicalToolNames.Edit])
                        .ToList();
                }
            }

            profile.SecurityTier = SandboxSecurityTier.RestrictedReadOnly;

            if (profile.SystemPrompt != null &&
                NormalizeLineEndings(profile.SystemPrompt).Trim() == NormalizeLineEndings(AgentProfile.LegacyIdeationSystemPrompt).Trim())
            {
                profile.SystemPrompt = AgentProfile.DefaultIdeationSystemPrompt;
            }
        }
    }

    /// <summary>
    /// Reconciles stored untrusted-intake triage profiles (global and workspace-scoped) to grant
    /// <see cref="DefaultAgentTools.Triage"/> (<c>propose_tasks</c>, <c>get_task</c>, <c>edit_task</c>, <c>remove_task</c>)
    /// while stripping disallowed tools such as <c>web_search</c>, <c>ask</c>, filesystem writes, and priority reordering.
    /// Deliberately leaves <see cref="AgentProfile.RoutingTarget"/> untouched so explicit user pins are preserved
    /// while freshly seeded profiles default to <see cref="OllamaRoutingTarget.Auto"/>.
    /// </summary>
    private async Task ReconcileTriageProfilesAsync(CancellationToken cancellationToken)
    {
        var scopedSuffix = ":" + StandardStageIds.Triage;
        var triageProfiles = await AgentProfiles
            .Where(p => p.Id == StandardStageIds.Triage || p.Id.EndsWith(scopedSuffix))
            .ToListAsync(cancellationToken);

        var allowedSet = new HashSet<string>(DefaultAgentTools.Triage, StringComparer.OrdinalIgnoreCase);

        foreach (var profile in triageProfiles)
        {
            List<string> targetTools;
            if (profile.PermittedTools == null || profile.PermittedTools.Count == 0)
            {
                targetTools = DefaultAgentTools.Triage.ToList();
            }
            else
            {
                var filtered = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var tool in profile.PermittedTools)
                {
                    if (string.IsNullOrWhiteSpace(tool))
                    {
                        continue;
                    }

                    var trimmed = tool.Trim();
                    if (allowedSet.Contains(trimmed) && seen.Add(trimmed))
                    {
                        filtered.Add(trimmed);
                    }
                }

                if (filtered.Count == 0)
                {
                    targetTools = DefaultAgentTools.Triage.ToList();
                }
                else
                {
                    foreach (var requiredBacklogTool in CanonicalToolNames.TriageBacklogTools)
                    {
                        if (seen.Add(requiredBacklogTool))
                        {
                            filtered.Add(requiredBacklogTool);
                        }
                    }

                    targetTools = filtered;
                }
            }

            if (profile.PermittedTools == null ||
                !profile.PermittedTools.SequenceEqual(targetTools, StringComparer.OrdinalIgnoreCase))
            {
                profile.PermittedTools = targetTools;
            }
        }
    }

    private static string NormalizeLineEndings(string value) => value.Replace("\r\n", "\n");

    /// <summary>
    /// Seeds and reconciles canonical global workflows ("standard-3-agent", "docs-and-skills", and "epic-verification")
    /// and synchronizes existing stages to match <see cref="StandardWorkflowDefinitions"/>.
    /// Preserves existing workflows without duplicating them.
    /// </summary>
    public async Task<WorkflowDefinition> EnsureDefaultWorkflowsAsync(CancellationToken cancellationToken = default)
    {
        var standardWorkflow = await ReconcileCanonicalWorkflowAsync(
            StandardWorkflowDefinitions.CreateStandard3AgentWorkflow(),
            cancellationToken);

        await ReconcileCanonicalWorkflowAsync(
            StandardWorkflowDefinitions.CreateDocsAndSkillsWorkflow(),
            cancellationToken);

        await ReconcileCanonicalWorkflowAsync(
            StandardWorkflowDefinitions.CreateEpicVerificationWorkflow(),
            cancellationToken);

        return standardWorkflow;
    }

    private async Task<WorkflowDefinition> ReconcileCanonicalWorkflowAsync(
        WorkflowDefinition canonical,
        CancellationToken cancellationToken)
    {
        var workflow = await WorkflowDefinitions
            .Include(w => w.Stages)
            .FirstOrDefaultAsync(w => w.Code == canonical.Code && w.WorkspaceId == null, cancellationToken);

        if (workflow == null)
        {
            WorkflowDefinitions.Add(canonical);
            await SaveChangesAsync(cancellationToken);
            return canonical;
        }

        var modified = false;

        if (workflow.IsDefault != canonical.IsDefault)
        {
            workflow.IsDefault = canonical.IsDefault;
            modified = true;
        }

        if (workflow.ExecutionMode != canonical.ExecutionMode)
        {
            workflow.ExecutionMode = canonical.ExecutionMode;
            modified = true;
        }

        if (string.IsNullOrWhiteSpace(workflow.Description))
        {
            workflow.Description = canonical.Description;
            modified = true;
        }

        var canonicalStageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var canonicalStage in canonical.Stages)
        {
            canonicalStageIds.Add(canonicalStage.StageId);
            var existingStage = workflow.Stages.FirstOrDefault(s =>
                string.Equals(s.StageId, canonicalStage.StageId, StringComparison.OrdinalIgnoreCase));

            if (existingStage != null)
            {
                if (existingStage.DisplayName != canonicalStage.DisplayName)
                {
                    existingStage.DisplayName = canonicalStage.DisplayName;
                    modified = true;
                }

                if (existingStage.Icon != canonicalStage.Icon)
                {
                    existingStage.Icon = canonicalStage.Icon;
                    modified = true;
                }

                if (existingStage.SequenceOrder != canonicalStage.SequenceOrder)
                {
                    existingStage.SequenceOrder = canonicalStage.SequenceOrder;
                    modified = true;
                }

                if (existingStage.QueueTier != canonicalStage.QueueTier)
                {
                    existingStage.QueueTier = canonicalStage.QueueTier;
                    modified = true;
                }

                if (existingStage.Kind != canonicalStage.Kind)
                {
                    existingStage.Kind = canonicalStage.Kind;
                    modified = true;
                }

                if (existingStage.CsharpImplementationType != canonicalStage.CsharpImplementationType)
                {
                    existingStage.CsharpImplementationType = canonicalStage.CsharpImplementationType;
                    modified = true;
                }

                if (existingStage.IsConflictResolutionTarget != canonicalStage.IsConflictResolutionTarget)
                {
                    existingStage.IsConflictResolutionTarget = canonicalStage.IsConflictResolutionTarget;
                    modified = true;
                }

                if (existingStage.RequiresNonEmptyDiff != canonicalStage.RequiresNonEmptyDiff)
                {
                    existingStage.RequiresNonEmptyDiff = canonicalStage.RequiresNonEmptyDiff;
                    modified = true;
                }

                if (!string.Equals(existingStage.ConfigurationJson?.Trim(), canonicalStage.ConfigurationJson?.Trim(), StringComparison.Ordinal))
                {
                    existingStage.ConfigurationJson = canonicalStage.ConfigurationJson ?? "{}";
                    modified = true;
                }
            }
            else
            {
                var newStage = new StageDefinition
                {
                    WorkflowId = workflow.Id,
                    Workflow = workflow,
                    StageId = canonicalStage.StageId,
                    DisplayName = canonicalStage.DisplayName,
                    Icon = canonicalStage.Icon,
                    SequenceOrder = canonicalStage.SequenceOrder,
                    QueueTier = canonicalStage.QueueTier,
                    Kind = canonicalStage.Kind,
                    CsharpImplementationType = canonicalStage.CsharpImplementationType,
                    ConfigurationJson = canonicalStage.ConfigurationJson ?? "{}",
                    IsConflictResolutionTarget = canonicalStage.IsConflictResolutionTarget,
                    RequiresNonEmptyDiff = canonicalStage.RequiresNonEmptyDiff,
                    CreatedAt = DateTime.UtcNow
                };
                StageDefinitions.Add(newStage);
                if (!workflow.Stages.Contains(newStage))
                {
                    workflow.Stages.Add(newStage);
                }
                modified = true;
            }
        }

        // Remove obsolete stages no longer present in canonical workflow
        var stagesToRemove = workflow.Stages
            .Where(s => !canonicalStageIds.Contains(s.StageId))
            .ToList();

        if (stagesToRemove.Count > 0)
        {
            StageDefinitions.RemoveRange(stagesToRemove);
            foreach (var stage in stagesToRemove)
            {
                workflow.Stages.Remove(stage);
            }
            modified = true;
        }

        if (modified)
        {
            workflow.UpdatedAt = DateTime.UtcNow;
            await SaveChangesAsync(cancellationToken);
        }

        return workflow;
    }

    /// <summary>
    /// Backfills QueueTier for any pre-existing stage definitions that have not been assigned canonical tiers.
    /// Safe, idempotent, and non-destructive for all database providers.
    /// </summary>
    public async Task BackfillStageQueueTiersAsync(CancellationToken cancellationToken = default)
    {
        await Database.ExecuteSqlRawAsync(
            $"UPDATE StageDefinitions SET QueueTier = {(int)StageQueueTier.TaskReview} WHERE StageId IN ('{StandardStageIds.TaskReview}', '{StandardStageIds.Triage}', '{StandardStageIds.Ideation}') AND QueueTier != {(int)StageQueueTier.TaskReview};",
            cancellationToken);
        await Database.ExecuteSqlRawAsync(
            $"UPDATE StageDefinitions SET QueueTier = {(int)StageQueueTier.Implementation} WHERE StageId IN ('{StandardStageIds.PreImplementationBaseline}', '{StandardStageIds.Implementation}', '{StandardStageIds.PostImplementationGates}', '{StandardStageIds.Merge}') AND QueueTier != {(int)StageQueueTier.Implementation};",
            cancellationToken);
        await Database.ExecuteSqlRawAsync(
            $"UPDATE StageDefinitions SET QueueTier = {(int)StageQueueTier.CodeReview} WHERE StageId IN ('{StandardStageIds.CodeReviewAndFix}', '{StandardStageIds.PostReviewVerification}') AND QueueTier != {(int)StageQueueTier.CodeReview};",
            cancellationToken);
    }
}
