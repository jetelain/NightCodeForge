using Bunit;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class StageHarnessPresentationTests : BunitContext
{
    [Theory]
    [InlineData(WorkflowStageKind.Deterministic, null, "⚙️ CPU", "badge-cpu", "badge-teal")]
    [InlineData(WorkflowStageKind.Deterministic, StandardHarnessIds.Acp, "⚙️ CPU", "badge-cpu", "badge-teal")]
    [InlineData(WorkflowStageKind.Agentic, null, "⚡ GPU", "badge-gpu", "badge-indigo")]
    [InlineData(WorkflowStageKind.Agentic, StandardHarnessIds.Crucible, "⚡ GPU", "badge-gpu", "badge-indigo")]
    [InlineData(WorkflowStageKind.Agentic, StandardHarnessIds.Acp, "🔌 ACP", "badge-acp", "badge-purple")]
    [InlineData(WorkflowStageKind.Agentic, " ACP ", "🔌 ACP", "badge-acp", "badge-purple")]
    public void StageHarnessPresentationHelper_FormatsLabelsAndClassesCorrectly(
        WorkflowStageKind kind,
        string? harnessId,
        string expectedStepperLabel,
        string expectedStepperClass,
        string expectedComputeClass)
    {
        Assert.Equal(expectedStepperLabel, StageHarnessPresentationHelper.FormatStepperBadgeLabel(kind, harnessId));
        Assert.Equal(expectedStepperClass, StageHarnessPresentationHelper.GetStepperBadgeCssClass(kind, harnessId));
        Assert.Equal(expectedComputeClass, StageHarnessPresentationHelper.GetStageComputeBadgeCssClass(kind, harnessId));

        var expectedComputeLabel = kind == WorkflowStageKind.Deterministic
            ? TaskDifficultyPresentationHelper.DeterministicComputeLabel
            : (expectedStepperClass == StageHarnessPresentationHelper.StepperBadgeAcpClass
                ? TaskDifficultyPresentationHelper.AntigravityAcpComputeLabel
                : TaskDifficultyPresentationHelper.AgenticGpuComputeLabel);
        Assert.Equal(expectedComputeLabel, TaskDifficultyPresentationHelper.FormatStageComputeLabel(kind, harnessId));
    }

    [Fact]
    public void ResolveStageHarnessId_RespectsPrecedence_ConversationThenExecutionRecordThenConfigured()
    {
        var configured = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [StandardStageIds.Implementation] = StandardHarnessIds.Acp
        };

        // 1. Configured only
        Assert.Equal(
            StandardHarnessIds.Acp,
            StageHarnessPresentationHelper.ResolveStageHarnessId(StandardStageIds.Implementation, null, null, configured));

        // 2. ExecutionRecord overrides configured
        var records = new[]
        {
            new StageExecutionRecord
            {
                Id = 1,
                StageId = StandardStageIds.Implementation,
                HarnessId = StandardHarnessIds.Crucible,
                StartedAt = DateTime.UtcNow.AddMinutes(-10)
            },
            new StageExecutionRecord
            {
                Id = 2,
                StageId = StandardStageIds.Implementation,
                HarnessId = StandardHarnessIds.Acp,
                StartedAt = DateTime.UtcNow.AddMinutes(-5)
            }
        };
        Assert.Equal(
            StandardHarnessIds.Acp,
            StageHarnessPresentationHelper.ResolveStageHarnessId(StandardStageIds.Implementation, null, records, configured));

        // 3. Latest Conversation overrides ExecutionRecord
        var conversations = new[]
        {
            new Conversation
            {
                Id = 10,
                StageId = StandardStageIds.Implementation,
                AttemptIndex = 1,
                HarnessId = StandardHarnessIds.Acp
            },
            new Conversation
            {
                Id = 11,
                StageId = StandardStageIds.Implementation,
                AttemptIndex = 2,
                HarnessId = StandardHarnessIds.Crucible
            }
        };
        Assert.Equal(
            StandardHarnessIds.Crucible,
            StageHarnessPresentationHelper.ResolveStageHarnessId(StandardStageIds.Implementation, conversations, records, configured));
    }

    [Fact]
    public void BuildConfiguredHarnessMap_HonorsWorkspaceOverrideAndDifficultyEscalation()
    {
        var stages = new[]
        {
            new StageDefinition
            {
                StageId = StandardStageIds.TaskReview,
                SequenceOrder = 1,
                Kind = WorkflowStageKind.Agentic,
                ConfigurationJson = $"{{\"agentProfileId\":\"{StandardStageIds.TaskReview}\"}}"
            },
            new StageDefinition
            {
                StageId = StandardStageIds.PreImplementationBaseline,
                SequenceOrder = 2,
                Kind = WorkflowStageKind.Deterministic
            },
            new StageDefinition
            {
                StageId = StandardStageIds.Implementation,
                SequenceOrder = 3,
                Kind = WorkflowStageKind.Agentic,
                ConfigurationJson = $"{{\"agentProfileId\":\"{StandardStageIds.Implementation}\"}}"
            }
        };

        var profiles = new[]
        {
            new AgentProfile
            {
                Id = StandardStageIds.TaskReview,
                WorkspaceId = null,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "qwen3:32b",
                DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
                {
                    [TaskDifficulty.Expert] = new()
                    {
                        HarnessId = StandardHarnessIds.Acp,
                        ModelName = "gemini-4-argon"
                    }
                }
            },
            new AgentProfile
            {
                Id = $"ws-7:{StandardStageIds.Implementation}",
                WorkspaceId = 7,
                HarnessId = StandardHarnessIds.Acp,
                ModelName = "gemini-4-argon"
            }
        };

        var standardMap = StageHarnessPresentationHelper.BuildConfiguredHarnessMap(stages, profiles, workspaceId: 7, TaskDifficulty.Standard, NullLogger.Instance);
        Assert.Equal(StandardHarnessIds.Crucible, standardMap[StandardStageIds.TaskReview]);
        Assert.Equal(StandardHarnessIds.Acp, standardMap[StandardStageIds.Implementation]);
        Assert.False(standardMap.ContainsKey(StandardStageIds.PreImplementationBaseline));

        var expertMap = StageHarnessPresentationHelper.BuildConfiguredHarnessMap(stages, profiles, workspaceId: 7, TaskDifficulty.Expert, NullLogger.Instance);
        Assert.Equal(StandardHarnessIds.Acp, expertMap[StandardStageIds.TaskReview]);
        Assert.Equal(StandardHarnessIds.Acp, expertMap[StandardStageIds.Implementation]);
    }

    [Fact]
    public async Task LoadConfiguredHarnessMapAsync_UsesWorkspaceRepository_WithWorkspaceOverridePrecedenceOverGlobal()
    {
        var workspaceRepo = new InMemoryWorkspaceRepository();
        workspaceRepo.SeedGlobalProfiles(
        [
            new AgentProfile
            {
                Id = StandardStageIds.TaskReview,
                WorkspaceId = null,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "qwen3:32b"
            },
            new AgentProfile
            {
                Id = StandardStageIds.Implementation,
                WorkspaceId = null,
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "qwen3:32b"
            }
        ]);

        var workspace = await workspaceRepo.CreateAsync(new Workspace
        {
            Id = 7,
            Name = "Demo",
            AgentProfiles =
            [
                new AgentProfile
                {
                    Id = AgentProfile.FormatWorkspaceProfileId(7, StandardStageIds.Implementation),
                    WorkspaceId = 7,
                    HarnessId = StandardHarnessIds.Acp,
                    ModelName = "gemini-4-argon"
                }
            ]
        });

        var stages = new[]
        {
            new StageDefinition
            {
                StageId = StandardStageIds.TaskReview,
                SequenceOrder = 1,
                Kind = WorkflowStageKind.Agentic,
                ConfigurationJson = $"{{\"agentProfileId\":\"{StandardStageIds.TaskReview}\"}}"
            },
            new StageDefinition
            {
                StageId = StandardStageIds.Implementation,
                SequenceOrder = 2,
                Kind = WorkflowStageKind.Agentic,
                ConfigurationJson = $"{{\"agentProfileId\":\"{StandardStageIds.Implementation}\"}}"
            }
        };

        var map = await StageHarnessPresentationHelper.LoadConfiguredHarnessMapAsync(
            workspaceRepo,
            stages,
            workspace.Id,
            TaskDifficulty.Standard,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Equal(StandardHarnessIds.Crucible, map[StandardStageIds.TaskReview]);
        Assert.Equal(StandardHarnessIds.Acp, map[StandardStageIds.Implementation]);
    }

    [Fact]
    public void PipelineStepper_RendersAcpBadge_ForExecutedOrConfiguredAcpStages_AndPreservesGpuAndCpu()
    {
        var stages = new List<StageDefinition>
        {
            new() { SequenceOrder = 1, StageId = StandardStageIds.TaskReview, DisplayName = "Review", Kind = WorkflowStageKind.Agentic },
            new() { SequenceOrder = 2, StageId = StandardStageIds.PreImplementationBaseline, DisplayName = "Baseline", Kind = WorkflowStageKind.Deterministic },
            new() { SequenceOrder = 3, StageId = StandardStageIds.Implementation, DisplayName = "Implement", Kind = WorkflowStageKind.Agentic },
            new() { SequenceOrder = 4, StageId = StandardStageIds.CodeReviewAndFix, DisplayName = "Code Review", Kind = WorkflowStageKind.Agentic }
        };

        var records = new[]
        {
            new StageExecutionRecord
            {
                Id = 1,
                StageId = StandardStageIds.TaskReview,
                HarnessId = StandardHarnessIds.Acp,
                StartedAt = DateTime.UtcNow
            }
        };

        var configured = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [StandardStageIds.Implementation] = StandardHarnessIds.Acp
        };

        var cut = Render<PipelineStepper>(p => p
            .Add(c => c.WorkflowStages, stages)
            .Add(c => c.ExecutionRecords, records)
            .Add(c => c.ConfiguredHarnessByStageId, configured));

        var steps = cut.FindAll(".step-item");
        Assert.Contains("🔌 ACP", steps[0].TextContent);
        Assert.Contains("badge-acp", steps[0].QuerySelector(".step-badge")?.ClassName);
        Assert.Contains("⚙️ CPU", steps[1].TextContent);
        Assert.Contains("badge-cpu", steps[1].QuerySelector(".step-badge")?.ClassName);
        Assert.Contains("🔌 ACP", steps[2].TextContent);
        Assert.Contains("badge-acp", steps[2].QuerySelector(".step-badge")?.ClassName);
        Assert.Contains("⚡ GPU", steps[3].TextContent);
        Assert.Contains("badge-gpu", steps[3].QuerySelector(".step-badge")?.ClassName);
    }

    [Fact]
    public void StageRunSelector_RendersAntigravityAcp_ForAcpStages_AndPreservesGpuAndCpu()
    {
        var conversations = new List<Conversation>
        {
            new()
            {
                Id = 1,
                TaskId = 1,
                StageId = StandardStageIds.PreImplementationBaseline,
                StageKind = WorkflowStageKind.Deterministic,
                AttemptIndex = 1,
                StartedAt = DateTime.UtcNow.AddMinutes(-3)
            },
            new()
            {
                Id = 2,
                TaskId = 1,
                StageId = StandardStageIds.TaskReview,
                StageKind = WorkflowStageKind.Agentic,
                HarnessId = StandardHarnessIds.Acp,
                AttemptIndex = 1,
                StartedAt = DateTime.UtcNow.AddMinutes(-2)
            },
            new()
            {
                Id = 3,
                TaskId = 1,
                StageId = StandardStageIds.Implementation,
                StageKind = WorkflowStageKind.Agentic,
                HarnessId = StandardHarnessIds.Crucible,
                AttemptIndex = 1,
                StartedAt = DateTime.UtcNow.AddMinutes(-1)
            }
        };

        var cut = Render<StageRunSelector>(p => p
            .Add(c => c.Conversations, conversations));

        Assert.Contains(TaskDifficultyPresentationHelper.DeterministicComputeLabel, cut.Markup);
        Assert.Contains(TaskDifficultyPresentationHelper.AntigravityAcpComputeLabel, cut.Markup);
        Assert.Contains(TaskDifficultyPresentationHelper.AgenticGpuComputeLabel, cut.Markup);
    }
}
