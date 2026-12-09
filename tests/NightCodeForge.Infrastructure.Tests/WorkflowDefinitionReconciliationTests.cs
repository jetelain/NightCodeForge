using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests;

public class WorkflowDefinitionReconciliationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public WorkflowDefinitionReconciliationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    [Fact]
    public async Task EnsureDefaultWorkflowsAsync_WhenOutdatedTaskReviewStageExists_ReconcilesToCanonicalConfiguration()
    {
        using var context = new AppDbContext(_options);
        await context.Database.EnsureCreatedAsync();

        var workflow = await context.EnsureDefaultWorkflowsAsync();

        // 1. Artificially simulate pre-Step-11.41 outdated TaskReview configuration
        var taskReviewStage = workflow.Stages.First(s => s.StageId == StandardStageIds.TaskReview);
        taskReviewStage.ConfigurationJson = """
        {
          "AgentProfileId": null,
          "RequiredMode": 1,
          "MaxRetries": 3,
          "TimeoutMinutes": 30,
          "StageDirective": "Legacy task review directive without plain-text question warning.",
          "PromptTemplate": "Legacy prompt template without strict gating notice."
        }
        """;
        taskReviewStage.DisplayName = "Old Review Name";
        taskReviewStage.Icon = "❓";
        await context.SaveChangesAsync();

        // 2. Run EnsureDefaultWorkflowsAsync to trigger reconciliation
        var reconciled = await context.EnsureDefaultWorkflowsAsync();

        var canonical = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();
        var canonicalReview = canonical.Stages.First(s => s.StageId == StandardStageIds.TaskReview);
        var reconciledReview = reconciled.Stages.First(s => s.StageId == StandardStageIds.TaskReview);

        // 3. Verify that TaskReview was updated to the latest canonical definition
        Assert.Equal(canonicalReview.DisplayName, reconciledReview.DisplayName);
        Assert.Equal(canonicalReview.Icon, reconciledReview.Icon);
        Assert.Equal(canonicalReview.ConfigurationJson, reconciledReview.ConfigurationJson);
        Assert.Contains("Never output questions as conversational plain text", reconciledReview.ConfigurationJson);
        Assert.Contains("Stage completion is strictly gated on writing or editing this markdown document", reconciledReview.ConfigurationJson);
    }

    [Fact]
    public async Task EnsureDefaultWorkflowsAsync_WhenLegacySweBenchTaskReviewDirectiveExists_ReconcilesToPrCalibratedDirective()
    {
        using var context = new AppDbContext(_options);
        await context.Database.EnsureCreatedAsync();

        var workflow = await context.EnsureDefaultWorkflowsAsync();
        var canonical = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();
        var canonicalReview = canonical.Stages.First(s => s.StageId == StandardStageIds.TaskReview);

        // Preserve exact canonical JSON formatting, DisplayName, Icon, and PromptTemplate so ONLY StageDirective differs
        using var canonicalDoc = JsonDocument.Parse(canonicalReview.ConfigurationJson!);
        var canonicalStageDirective = canonicalDoc.RootElement.GetProperty("StageDirective").GetString()!;
        var canonicalPromptTemplate = canonicalDoc.RootElement.GetProperty("PromptTemplate").GetString()!;

        const string legacySweBenchDirective =
            "You are a Staff Software Architect & Requirements Investigator.\n" +
            "1. Thoroughly investigate the task requirements and inspect the codebase using 'read' and 'bash' (ls, rg, find) to locate affected files, dependencies, and interfaces.\n" +
            "2. MANDATORY FILE EDIT: You must edit the task specification document on disk (specified in [ForgeTask Specification Document] or docs/tasks/) using 'edit' (or 'write'). Enrich it with your approved technical architecture, affected files/classes, step-by-step implementation plan, and testable acceptance criteria. Also evaluate the task's true technical complexity ('standard', 'difficult', or 'expert') after inspecting the codebase and update 'difficulty:' in the YAML frontmatter when escalation to 'difficult' or 'expert' is warranted using these rubric tiers: 'standard' for localized single-method/single-file changes (including targeted guards, bounds/overflow clamps, or straightforward control-flow fixes) with isolated unit tests; 'difficult' for multi-file or stateful changes, complex encoding/parsing/boundary mechanics across subsystems, or cross-component API-boundary coordination; 'expert' for concurrency/re-entrancy/scheduling/reactivity internals, compiler/DI/pipeline resolution mechanics, or deep cross-cutting invariants with high regression risk. When you finish, the system automatically reads back the file from disk to update the task specification and guide the implementation agent. Always preserve the YAML frontmatter block (between --- and ---) at the top of the file without modifying the id or status fields. Do not append conversational chat history, transcript dialogue, or duplicate reasoning monologues. The task markdown document must remain a structured, clean technical specification.\n" +
            "3. Gather all questions and ambiguities into a single 'ask' call using the question list, expecting all answers at once. Include affected file path(s) and key symbol(s) in each 'ask' prompt or rationale. Follow-up asks are permitted only for newly discovered blockers after answers arrive. CRITICAL: Never output questions as conversational plain text. If you require answers from the maintainer, you MUST invoke the 'ask' tool. Plain text questions cannot be processed and will trigger a stage failure. Do not guess.\n" +
            "4. Do not write or modify production code in this stage.";

        var relaxedOptions = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var serializedCanonicalDirective = JsonSerializer.Serialize(canonicalStageDirective, relaxedOptions);
        var serializedLegacyDirective = JsonSerializer.Serialize(legacySweBenchDirective, relaxedOptions);
        Assert.Contains(serializedCanonicalDirective, canonicalReview.ConfigurationJson, StringComparison.Ordinal);

        var legacyConfigJson = canonicalReview.ConfigurationJson!.Replace(
            serializedCanonicalDirective,
            serializedLegacyDirective,
            StringComparison.Ordinal);
        using (var legacyDoc = JsonDocument.Parse(legacyConfigJson))
        {
            Assert.Equal(legacySweBenchDirective, legacyDoc.RootElement.GetProperty("StageDirective").GetString());
            Assert.Equal(canonicalPromptTemplate, legacyDoc.RootElement.GetProperty("PromptTemplate").GetString());
        }

        var taskReviewStage = workflow.Stages.First(s => s.StageId == StandardStageIds.TaskReview);
        taskReviewStage.ConfigurationJson = legacyConfigJson;
        await context.SaveChangesAsync();

        await context.EnsureDefaultWorkflowsAsync();

        using var verifyContext = new AppDbContext(_options);
        var persistedWorkflow = await verifyContext.WorkflowDefinitions
            .Include(w => w.Stages)
            .SingleAsync(w => w.Code == StandardWorkflowDefinitions.Standard3AgentCode);
        var reconciledReview = persistedWorkflow.Stages.First(s => s.StageId == StandardStageIds.TaskReview);

        Assert.Equal(canonicalReview.ConfigurationJson, reconciledReview.ConfigurationJson);
        using var reconciledDoc = JsonDocument.Parse(reconciledReview.ConfigurationJson!);
        var reconciledDirective = reconciledDoc.RootElement.GetProperty("StageDirective").GetString()!;
        Assert.Equal(canonicalPromptTemplate, reconciledDoc.RootElement.GetProperty("PromptTemplate").GetString());
        Assert.DoesNotContain("localized single-method/single-file changes", reconciledDirective, StringComparison.Ordinal);
        Assert.DoesNotContain("bounds/overflow clamps", reconciledDirective, StringComparison.Ordinal);
        Assert.DoesNotContain("complex encoding/parsing/boundary mechanics", reconciledDirective, StringComparison.Ordinal);
        Assert.Contains("multi-file changes", reconciledDirective, StringComparison.Ordinal);
        Assert.Contains("do NOT warrant escalation", reconciledDirective, StringComparison.Ordinal);
        Assert.Contains("downgrading", reconciledDirective, StringComparison.Ordinal);
        Assert.Contains("Never output questions as conversational plain text", reconciledDirective, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureDefaultWorkflowsAsync_WhenMissingOrObsoleteStagesExist_ReconcilesStagesAccurately()
    {
        using var context = new AppDbContext(_options);
        await context.Database.EnsureCreatedAsync();

        var workflow = await context.EnsureDefaultWorkflowsAsync();

        // 1. Remove PostReviewVerification (simulate missing canonical stage)
        var postReviewStage = workflow.Stages.First(s => s.StageId == StandardStageIds.PostReviewVerification);
        context.StageDefinitions.Remove(postReviewStage);
        workflow.Stages.Remove(postReviewStage);

        // 2. Add an obsolete stage not present in canonical
        var obsoleteStage = new StageDefinition
        {
            WorkflowId = workflow.Id,
            Workflow = workflow,
            StageId = "obsolete-legacy-stage",
            DisplayName = "Obsolete Stage",
            Icon = "🗑️",
            SequenceOrder = 99,
            QueueTier = StageQueueTier.Implementation,
            Kind = WorkflowStageKind.Deterministic,
            CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
            ConfigurationJson = "{}"
        };
        context.StageDefinitions.Add(obsoleteStage);
        workflow.Stages.Add(obsoleteStage);

        await context.SaveChangesAsync();

        // 3. Reconcile
        var reconciled = await context.EnsureDefaultWorkflowsAsync();
        var canonical = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();

        // 4. Verify missing stage was re-created
        Assert.Contains(reconciled.Stages, s => s.StageId == StandardStageIds.PostReviewVerification);

        // 5. Verify obsolete stage was pruned
        Assert.DoesNotContain(reconciled.Stages, s => s.StageId == "obsolete-legacy-stage");

        // 6. Total stage count matches canonical
        Assert.Equal(canonical.Stages.Count, reconciled.Stages.Count);
    }
}
