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

public class Step1254ABacklogWorkflowToolTests
{
    private readonly InMemoryTaskRepository _taskRepo = new();
    private readonly InMemoryWorkflowRepository _workflowRepo = new();
    private readonly BacklogMutationToolService _service;
    private readonly BacklogToolScope _scope;
    private readonly WorkflowDefinition _standardWorkflow;
    private readonly WorkflowDefinition _docsWorkflow;

    public Step1254ABacklogWorkflowToolTests()
    {
        _standardWorkflow = _workflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateStandard3AgentWorkflow()).GetAwaiter().GetResult();
        _docsWorkflow = _workflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateDocsAndSkillsWorkflow()).GetAwaiter().GetResult();

        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = wsRepo.CreateAsync(new Workspace { Name = "TestWS", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" }).GetAwaiter().GetResult();
        _scope = new BacklogToolScope(ws.Id, ws.RepositoryPath, BacklogMutationMode.Ideation, "test-actor", DefaultBaseBranch: "main");

        _service = new BacklogMutationToolService(
            _taskRepo,
            new DependencyResolutionEngine(new Mock<ITaskDependencyStore>().Object),
            new Mock<ITaskMarkdownSyncService>().Object,
            new WorkspaceLockProvider(),
            Mock.Of<IAgentActivityStreamer>(),
            new BacklogMergeModeValidator(wsRepo, new Mock<IGitHubPullRequestDeliveryService>().Object, Options.Create(new SecurityOptions())),
            new InMemoryTaskAttachmentRepository(_taskRepo),
            Mock.Of<ITaskLifecycleMutationCoordinator>(),
            _workflowRepo,
            NullLogger<BacklogMutationToolService>.Instance);
    }

    [Fact]
    public async Task ProposeTasksAndEditTask_ValidWorkflowCode_PersistsAndReturnsWorkflow()
    {
        var proposals = new[]
        {
            new TaskProposal("Update skill docs", "Edit skills/foo/SKILL.md", workflow: StandardWorkflowDefinitions.DocsAndSkillsCode)
        };

        var proposeJson = await _service.ProposeTasksAsync(_scope, proposals, CancellationToken.None);
        using var proposeDoc = JsonDocument.Parse(proposeJson);
        var taskId = proposeDoc.RootElement.GetProperty("id").GetInt32();
        Assert.Equal(StandardWorkflowDefinitions.DocsAndSkillsCode, proposeDoc.RootElement.GetProperty("workflow").GetString());

        var created = await _taskRepo.GetByIdAsync(taskId);
        Assert.Equal(_docsWorkflow.Id, created!.WorkflowId);

        await _service.EditTaskAsync(_scope, new TaskEditRequest(taskId, Workflow: StandardWorkflowDefinitions.Standard3AgentCode), CancellationToken.None);
        var edited = await _taskRepo.GetByIdAsync(taskId);
        Assert.Equal(_standardWorkflow.Id, edited!.WorkflowId);
    }

    [Fact]
    public async Task ProposeTasksAsync_UnknownWorkflowCode_FailsFastWithZeroPartialWrites()
    {
        var proposals = new[]
        {
            new TaskProposal("Valid task", "desc", workflow: StandardWorkflowDefinitions.DocsAndSkillsCode),
            new TaskProposal("Invalid workflow task", "desc", workflow: "non-existent-workflow")
        };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.ProposeTasksAsync(_scope, proposals, CancellationToken.None));

        var remaining = await _taskRepo.GetByWorkspaceIdAsync(_scope.WorkspaceId);
        Assert.Empty(remaining);
    }

    [Fact]
    public async Task EditTaskAsync_UnknownWorkflowCode_ThrowsArgumentException()
    {
        var task = await _taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = _scope.WorkspaceId,
            Title = "Doc task",
            Status = TaskOverallStatus.Draft
        });

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _service.EditTaskAsync(_scope, new TaskEditRequest(task.Id, Workflow: "unknown-wf"), CancellationToken.None));
    }

    [Fact]
    public async Task GetTaskAsync_ReturnsUpdatedWorkflowWhenNavPropWasPopulated_AndThrowsOnDanglingWorkflowId()
    {
        var task = await _taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = _scope.WorkspaceId,
            Title = "Populated nav prop task",
            Status = TaskOverallStatus.Draft,
            WorkflowId = _standardWorkflow.Id,
            Workflow = _standardWorkflow
        });

        await _service.EditTaskAsync(_scope, new TaskEditRequest(task.Id, Workflow: StandardWorkflowDefinitions.DocsAndSkillsCode), CancellationToken.None);

        var taskJson = await _service.GetTaskAsync(_scope, task.Id, CancellationToken.None);
        using var doc = JsonDocument.Parse(taskJson);
        Assert.Equal(StandardWorkflowDefinitions.DocsAndSkillsCode, doc.RootElement.GetProperty("workflow").GetString());

        // Dangling WorkflowId must fail fast rather than silently returning null workflow code
        var danglingTask = await _taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = _scope.WorkspaceId,
            Title = "Dangling workflow task",
            Status = TaskOverallStatus.Draft,
            WorkflowId = 999999,
            Workflow = null
        });

        await Assert.ThrowsAsync<WorkflowNotFoundException>(() =>
            _service.GetTaskAsync(_scope, danglingTask.Id, CancellationToken.None));
    }

    [Fact]
    public async Task BacklogManagementToolModule_ProposeTasksJsonAliases_ExtractsWorkflowCodes()
    {
        var serviceMock = new Mock<IBacklogMutationToolService>();
        IReadOnlyList<TaskProposal>? captured = null;
        serviceMock
            .Setup(s => s.ProposeTasksAsync(It.IsAny<BacklogToolScope>(), It.IsAny<IReadOnlyList<TaskProposal>>(), It.IsAny<CancellationToken>()))
            .Callback<BacklogToolScope, IReadOnlyList<TaskProposal>, CancellationToken>((_, proposals, _) => captured = proposals)
            .ReturnsAsync("[]");

        var toolScope = new CanonicalToolScope(
            WorkspaceRoot: _scope.RepositoryPath,
            WorkspaceId: _scope.WorkspaceId,
            BacklogMutationPolicy: new BacklogMutationSessionPolicy(BacklogMutationMode.Ideation, "test"));
        var module = new BacklogManagementToolModule(toolScope)
        {
            BacklogMutationService = serviceMock.Object
        };

        const string batchJson = """
            [
              { "title": "T1", "description": "D1", "workflow": "docs-and-skills" },
              { "title": "T2", "description": "D2", "workflow_code": "standard-3-agent" },
              { "title": "T3", "description": "D3", "workflowCode": "docs-and-skills" }
            ]
            """;

        await module.ProposeTasksAsync(tasks: batchJson);

        Assert.NotNull(captured);
        Assert.Equal(3, captured!.Count);
        Assert.Equal("docs-and-skills", captured[0].Workflow);
        Assert.Equal("standard-3-agent", captured[1].Workflow);
        Assert.Equal("docs-and-skills", captured[2].Workflow);
    }
}
