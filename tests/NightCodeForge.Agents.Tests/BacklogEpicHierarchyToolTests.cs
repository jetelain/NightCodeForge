using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Agents.Tests;

public class BacklogEpicHierarchyToolTests
{
    private const int WorkspaceId = 1;
    private readonly InMemoryTaskRepository _repository = new();
    private readonly InMemoryWorkflowRepository _workflowRepository;
    private readonly Mock<ITaskLifecycleMutationCoordinator> _lifecycleCoordinator = new();
    private readonly BacklogMutationToolService _service;
    private readonly BacklogToolScope _scope = new(WorkspaceId, "/repo");

    public BacklogEpicHierarchyToolTests()
    {
        var standardWf = StandardWorkflowDefinitions.CreateStandard3AgentWorkflow();
        standardWf.Id = 1;

        var epicWf = new WorkflowDefinition
        {
            Id = 2,
            Code = StandardWorkflowDefinitions.EpicVerificationCode,
            Name = "Epic Verification",
            ExecutionMode = WorkflowExecutionMode.VerifyOnBaseBranch,
            IsDefault = false,
            Stages = new List<StageDefinition>
            {
                new()
                {
                    Id = 10,
                    WorkflowId = 2,
                    StageId = "epic-verify",
                    DisplayName = "Epic Verify",
                    SequenceOrder = 1,
                    QueueTier = StageQueueTier.TaskReview,
                    Kind = WorkflowStageKind.Deterministic,
                    CsharpImplementationType = StageImplementationTypes.DeterministicComposite,
                    ConfigurationJson = """{"Action":"CompositeVerification","FailOnError":true,"TimeoutSeconds":60,"ExtraParameters":{"Stages":"build"}}"""
                }
            }
        };
        _workflowRepository = new InMemoryWorkflowRepository(new[] { standardWf, epicWf });

        var wsRepo = new Mock<IWorkspaceRepository>();
        wsRepo.Setup(r => r.GetByIdAsync(WorkspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = WorkspaceId, Name = "TestWs", RepositoryPath = "/repo" });

        _service = new BacklogMutationToolService(
            _repository,
            new DependencyResolutionEngine(new InMemoryTaskDependencyStore()),
            new Mock<ITaskMarkdownSyncService>().Object,
            new WorkspaceLockProvider(),
            new Mock<IAgentActivityStreamer>().Object,
            new BacklogMergeModeValidator(
                wsRepo.Object,
                new Mock<IGitHubPullRequestDeliveryService>().Object,
                Options.Create(new SecurityOptions())),
            new InMemoryTaskAttachmentRepository(_repository),
            _lifecycleCoordinator.Object,
            _workflowRepository,
            NullLogger<BacklogMutationToolService>.Instance);
    }

    [Fact]
    public async Task ProposeTasksAsync_BatchEpicAndChildren_CreatesEpicFirstAndResolvesParentRefsInCallerOrder()
    {
        // Put child BEFORE epic in the batch array to prove 2-pass creation works regardless of input order!
        var proposals = new List<TaskProposal>
        {
            new("Build OAuth Callback", "Callback endpoint", kind: "task", parentRef: "oauth-initiative"),
            new("OAuth Initiative", "Overarching Epic", kind: "epic")
        };

        var json = await _service.ProposeTasksAsync(_scope, proposals);
        using var doc = JsonDocument.Parse(json);
        var arr = doc.RootElement.EnumerateArray().ToList();

        Assert.Equal(2, arr.Count);
        // Caller order preserved: child is index 0, epic is index 1
        Assert.Equal("Build OAuth Callback", arr[0].GetProperty("title").GetString());
        Assert.Equal("task", arr[0].GetProperty("kind").GetString());
        Assert.Equal("OAuth Initiative", arr[1].GetProperty("title").GetString());
        Assert.Equal("epic", arr[1].GetProperty("kind").GetString());

        var epicId = arr[1].GetProperty("id").GetInt32();
        Assert.Equal(epicId, arr[0].GetProperty("parentTaskId").GetInt32());

        // Verify get_task exposes kind and parentTaskId
        var fetchedJson = await _service.GetTaskAsync(_scope, arr[0].GetProperty("id").GetInt32(), CancellationToken.None);
        using var fetchedDoc = JsonDocument.Parse(fetchedJson);
        Assert.Equal("task", fetchedDoc.RootElement.GetProperty("kind").GetString());
        Assert.Equal(epicId, fetchedDoc.RootElement.GetProperty("parentTaskId").GetInt32());
    }

    [Fact]
    public async Task EditTaskAsync_EnforcesHierarchyAndWorkflowGuards_AndSupportsClearParent()
    {
        var epic = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Parent Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Suggested,
            WorkflowId = 2
        });
        var child = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Child Task",
            Kind = TaskKind.Task,
            ParentTaskId = epic.Id,
            Status = TaskOverallStatus.Suggested,
            WorkflowId = 1
        });

        // Demoting Epic with child fails fast
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(epic.Id, Kind: "task"), CancellationToken.None));

        // Assigning BranchAndMerge workflow to Epic fails fast
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(epic.Id, Workflow: StandardWorkflowDefinitions.Standard3AgentCode), CancellationToken.None));

        // Switching child to Epic while parented fails fast
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(child.Id, Kind: "epic"), CancellationToken.None));

        // Detaching child with ClearParent succeeds
        await _service.EditTaskAsync(_scope, new TaskEditRequest(child.Id, ClearParent: true), CancellationToken.None);
        var updatedChild = await _repository.GetByIdAsync(child.Id);
        Assert.Null(updatedChild!.ParentTaskId);
        Assert.Null(updatedChild.ParentTask);

        // Now demoting childless Epic with compatible workflow succeeds
        await _service.EditTaskAsync(
            _scope,
            new TaskEditRequest(epic.Id, Kind: "task", Workflow: StandardWorkflowDefinitions.Standard3AgentCode),
            CancellationToken.None);
        var demoted = await _repository.GetByIdAsync(epic.Id);
        Assert.Equal(TaskKind.Task, demoted!.Kind);
    }

    [Fact]
    public async Task RemoveTaskAsync_TriggersParentEpicReevaluation()
    {
        var epic = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Parent Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            WorkflowId = 2
        });
        var child = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Blocking Child",
            Kind = TaskKind.Task,
            ParentTaskId = epic.Id,
            Status = TaskOverallStatus.Open,
            WorkflowId = 1
        });

        await _service.RemoveTaskAsync(_scope, child.Id, "Dropped", CancellationToken.None);

        _lifecycleCoordinator.Verify(
            c => c.TryReevaluateParentEpicAsync(epic.Id, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task EditTaskAsync_PromoteToEpicWithoutWorkflow_ResolvesEpicVerification_AndDetachingReevaluatesParent()
    {
        var epic = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Existing Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            WorkflowId = 2
        });
        var child = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Child Task",
            Kind = TaskKind.Task,
            ParentTaskId = epic.Id,
            Status = TaskOverallStatus.Suggested,
            WorkflowId = 1
        });
        var standalone = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = WorkspaceId,
            Title = "Standalone Task",
            Kind = TaskKind.Task,
            Status = TaskOverallStatus.Suggested,
            WorkflowId = null
        });
        var otherWorkspaceEpic = await _repository.CreateAsync(new ForgeTask
        {
            WorkspaceId = 999,
            Title = "Other Workspace Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            WorkflowId = 2
        });

        // Cross-workspace parent rejected
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(standalone.Id, ParentTaskId: otherWorkspaceEpic.Id), CancellationToken.None));

        // Self-parent rejected
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(standalone.Id, ParentTaskId: standalone.Id), CancellationToken.None));

        // Non-Epic parent rejected
        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(standalone.Id, ParentTaskId: child.Id), CancellationToken.None));

        // Promoting Task -> Epic without explicit workflow resolves epic-verification (#2)
        await _service.EditTaskAsync(_scope, new TaskEditRequest(standalone.Id, Kind: "epic"), CancellationToken.None);
        var promoted = await _repository.GetByIdAsync(standalone.Id);
        Assert.Equal(TaskKind.Epic, promoted!.Kind);
        Assert.Equal(2, promoted.WorkflowId);

        // Detaching child triggers TryReevaluateParentEpicAsync on previous parent Epic
        await _service.EditTaskAsync(_scope, new TaskEditRequest(child.Id, ClearParent: true), CancellationToken.None);
        _lifecycleCoordinator.Verify(
            c => c.TryReevaluateParentEpicAsync(epic.Id, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ProposeTasksAsync_InvalidChildParentRef_PerformsZeroPartialWrites()
    {
        var proposals = new List<TaskProposal>
        {
            new("Valid Epic", "Should NOT be persisted if child fails validation", kind: "epic"),
            new("Broken Child", "References nonexistent epic", kind: "task", parentRef: "missing-epic-slug")
        };

        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.ProposeTasksAsync(_scope, proposals));

        var allTasks = await _repository.GetByWorkspaceIdAsync(WorkspaceId);
        Assert.Empty(allTasks);
    }

    [Fact]
    public async Task ProposeTasksAsync_ConflictingParentTaskIdAndParentRef_FailsFast()
    {
        var proposals = new List<TaskProposal>
        {
            new("Epic A", "desc", kind: "epic"),
            new("Child", "desc", kind: "task", parentRef: "other-slug", parentTaskId: 123)
        };

        await Assert.ThrowsAsync<TaskHierarchyValidationException>(() =>
            _service.ProposeTasksAsync(_scope, proposals));
        Assert.Empty(await _repository.GetByWorkspaceIdAsync(WorkspaceId));
    }

    [Fact]
    public async Task BacklogManagementToolModule_ConflictingParentIdAndParent_FailsFast()
    {
        var module = new BacklogManagementToolModule(new CanonicalToolScope("/repo", WorkspaceId))
        {
            BacklogMutationService = _service
        };

        using var doc = JsonDocument.Parse("""
        [
          { "title": "Epic A", "description": "desc", "kind": "epic" },
          { "title": "Child", "description": "desc", "parent_id": 100, "parent": "other-slug" }
        ]
        """);

        var result = await module.ProposeTasksAsync(
            tasks: doc.RootElement.Clone(),
            title: null,
            description: null,
            priority: null,
            dependsOnIds: null,
            difficulty: null,
            attachmentIds: null,
            workflow: null,
            kind: null,
            parent: null,
            cancellationToken: CancellationToken.None);

        Assert.StartsWith("Error:", result, StringComparison.Ordinal);
        Assert.Contains("conflicting", result, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await _repository.GetByWorkspaceIdAsync(WorkspaceId));
    }
}
