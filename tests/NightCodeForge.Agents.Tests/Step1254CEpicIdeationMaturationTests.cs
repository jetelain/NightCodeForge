using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Context;
using NightCodeForge.Agents.Ideation;
using NightCodeForge.Agents.Tools;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Dependencies;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Services;
using NightCodeForge.Core.Streaming;
using NightCodeForge.Core.Workflow;

namespace NightCodeForge.Agents.Tests;

public class Step1254CEpicIdeationMaturationTests
{
    [Fact]
    public void IdeationSystemPromptBuilder_IncludesEpicContextChildrenAndLatestVerificationRound()
    {
        var workspace = new Workspace { Id = 1, Name = "Repo", RepositoryPath = Path.GetTempPath(), ExecutionMode = ExecutionMode.BareHost };
        var profile = new AgentProfile { Id = "ideation", Name = "Ideation", Mode = AgentMode.ReadOnly };
        var locations = new AgentWorkspaceLocations(Path.GetTempPath(), null, Path.GetTempPath());
        var promptContext = new AgentPromptContext(string.Empty, string.Empty, Array.Empty<string>())
        {
            CanWriteMemory = false
        };

        var epic = new ForgeTask
        {
            Id = 100,
            Title = "Unified Search",
            Description = "Deliver full-text search across backlog and docs.",
            Status = TaskOverallStatus.Open,
            Kind = TaskKind.Epic,
            BaseBranch = "main"
        };
        var children = new List<ForgeTask>
        {
            new() { Id = 101, Title = "Index Builder", Status = TaskOverallStatus.Closed, Priority = 2 },
            new() { Id = 102, Title = "Search UI", Status = TaskOverallStatus.Suggested, Priority = 3 }
        };
        var latestRound = new EpicVerificationRoundRecord(
            RoundIndex: 1,
            CompletedAtUtc: DateTime.UtcNow,
            StageId: StandardStageIds.EpicGoalAudit,
            ModelId: "qwen3:32b",
            BuildSucceeded: true,
            TestsTotal: 25,
            TestsPassed: 24,
            TestsFailed: 1,
            BaselineSummary: "1 test failed",
            Verdict: EpicVerificationVerdict.GapsFound,
            ReportBody: "Search ranking test failed for empty query.",
            ProposedTaskIds: new[] { 102 });

        var digest = IdeationSystemPromptBuilder.BuildEpicMaturationDigest(epic, children, latestRound);
        var prompt = IdeationSystemPromptBuilder.BuildSystemPrompt(
            workspace,
            profile,
            locations,
            topLevelSummary: "src, tests",
            promptContext,
            backlogDigest: string.Empty,
            attachmentsDigest: string.Empty,
            hotspotsDigest: string.Empty,
            customSystemPrompt: null,
            supportsVision: false,
            epicMaturationDigest: digest);

        Assert.Contains("<epic_maturation_context>", prompt);
        Assert.Contains("Unified Search", prompt);
        Assert.Contains("Deliver full-text search", prompt);
        Assert.Contains("#101", prompt);
        Assert.Contains("Index Builder", prompt);
        Assert.Contains("#102", prompt);
        Assert.Contains("GapsFound", prompt);
        Assert.Contains("Search ranking test failed for empty query.", prompt);
        Assert.Contains("edit_task(task_id: 100", prompt);
    }

    [Fact]
    public async Task BacklogMutationToolService_EpicLinkedIdeation_DefaultsParentForChildren_ButNotForNewEpics()
    {
        var taskRepo = new InMemoryTaskRepository();
        var workflowRepo = new InMemoryWorkflowRepository();
        var stdWf = await workflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateStandard3AgentWorkflow());
        var epicWf = await workflowRepo.CreateWorkflowAsync(StandardWorkflowDefinitions.CreateEpicVerificationWorkflow());

        var wsRepo = new InMemoryWorkspaceRepository();
        var ws = await wsRepo.CreateAsync(new Workspace { Name = "WS", RepositoryPath = Path.GetTempPath(), DefaultBaseBranch = "main" });

        var linkedEpic = await taskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Main Epic",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            WorkflowId = epicWf.Id
        });

        var service = new BacklogMutationToolService(
            taskRepo,
            new DependencyResolutionEngine(new Mock<ITaskDependencyStore>().Object),
            new Mock<ITaskMarkdownSyncService>().Object,
            new WorkspaceLockProvider(),
            Mock.Of<IAgentActivityStreamer>(),
            new BacklogMergeModeValidator(wsRepo, new Mock<IGitHubPullRequestDeliveryService>().Object, Options.Create(new SecurityOptions())),
            new InMemoryTaskAttachmentRepository(taskRepo),
            Mock.Of<ITaskLifecycleMutationCoordinator>(),
            workflowRepo,
            NullLogger<BacklogMutationToolService>.Instance);

        var scope = new BacklogToolScope(
            ws.Id,
            ws.RepositoryPath,
            BacklogMutationMode.Ideation,
            AuditActors.IdeationAgent,
            DefaultBaseBranch: "main",
            SessionTaskId: linkedEpic.Id);

        var json = await service.ProposeTasksAsync(
            scope,
            new[]
            {
                new TaskProposal("Child task without parent", "Should bind to linked Epic", workflow: stdWf.Code),
                new TaskProposal("Separate Epic", "Must stay top-level", kind: "epic")
            },
            CancellationToken.None);

        using var doc = JsonDocument.Parse(json);
        var childId = doc.RootElement[0].GetProperty("id").GetInt32();
        var otherEpicId = doc.RootElement[1].GetProperty("id").GetInt32();

        var child = await taskRepo.GetByIdAsync(childId);
        var otherEpic = await taskRepo.GetByIdAsync(otherEpicId);

        Assert.Equal(linkedEpic.Id, child!.ParentTaskId);
        Assert.Equal(TaskKind.Task, child.Kind);
        Assert.Null(otherEpic!.ParentTaskId);
        Assert.Equal(TaskKind.Epic, otherEpic.Kind);
    }

    [Theory]
    [InlineData("dotnet test")]
    [InlineData("dotnet test --no-build")]
    [InlineData("dotnet test --no-build --filter \"FullyQualifiedName~Foo\"")]
    [InlineData("dotnet build")]
    [InlineData("dotnet build --no-incremental")]
    [InlineData("cargo test")]
    [InlineData("go test ./...")]
    [InlineData("npm test")]
    [InlineData("pytest -q")]
    [InlineData("git status")]
    [InlineData("git diff HEAD~1")]
    public void ReadOnlyCommandValidator_VerificationPolicy_AllowsTargetedBuildAndTestCommands(string command)
    {
        var (allowed, reason) = ReadOnlyCommandValidator.ValidateVerificationCommand(command);
        Assert.True(allowed, $"Expected '{command}' to be allowed in verification mode, but got: {reason}");
    }

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("git commit -m \"oops\"")]
    [InlineData("git checkout -b hack")]
    [InlineData("rm -rf src")]
    [InlineData("dotnet nuget push foo.nupkg")]
    [InlineData("dotnet tool install -g evil")]
    [InlineData("dotnet --info")]
    [InlineData("dotnet build -o /tmp/evil")]
    [InlineData("dotnet build -o:/tmp/evil")]
    [InlineData("dotnet build -o=/tmp/evil")]
    [InlineData("dotnet build --output:/tmp/evil")]
    [InlineData("dotnet restore -s https://evil")]
    [InlineData("dotnet restore -s:https://evil")]
    [InlineData("dotnet restore --source:https://evil")]
    [InlineData("dotnet build --configfile:/tmp/x")]
    [InlineData("dotnet build -t Clean")]
    [InlineData("dotnet build -t:Clean")]
    [InlineData("dotnet build /t:Clean")]
    [InlineData("dotnet build -target:Clean")]
    [InlineData("dotnet build /target:Clean")]
    [InlineData("dotnet build --target:Clean")]
    [InlineData("dotnet build --target=Clean")]
    [InlineData("dotnet build -p:Exec=1")]
    [InlineData("dotnet build /p:Exec=1")]
    [InlineData("dotnet build -property:Exec=1")]
    [InlineData("dotnet build /property:Exec=1")]
    [InlineData("dotnet build -p\":Exec=1\"")]
    [InlineData("dotnet build \\-p:Exec=1")]
    [InlineData("echo ok;dotnet build -p:Exec=1")]
    [InlineData("echo ok&&dotnet build -p:Exec=1")]
    [InlineData("echo ok\ndotnet build -p:Exec=1")]
    [InlineData("go test -exec /bin/sh ./...")]
    [InlineData("go test -exec=/bin/sh ./...")]
    [InlineData("go test -toolexec /bin/sh ./...")]
    [InlineData("go build -o /tmp/evil")]
    [InlineData("go test -exec\"=/bin/sh\" ./...")]
    [InlineData("npm run build")]
    [InlineData("npm run test")]
    [InlineData("npm ci")]
    [InlineData("npm --script-shell=/bin/sh test")]
    [InlineData("npm --script-shell\"=/bin/sh\" test")]
    [InlineData("npm --prefix /tmp test")]
    [InlineData("pytest -o foo=bar")]
    [InlineData("pytest --override-ini=foo=bar")]
    [InlineData("pytest --rootdir=/tmp")]
    [InlineData("cargo test --config build.rustc-wrapper=/bin/sh")]
    [InlineData("cargo test --config=build.rustc-wrapper=/bin/sh")]
    public void ReadOnlyCommandValidator_VerificationPolicy_BlocksMutationsAndPushes(string command)
    {
        var (allowed, reason) = ReadOnlyCommandValidator.ValidateVerificationCommand(command);
        Assert.False(allowed, $"Expected '{command}' to be blocked in verification mode.");
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData("dotnet test --no-build")]
    [InlineData("dotnet build --no-incremental")]
    public void ReadOnlyCommandValidator_StandardReadOnlyPolicy_StillBlocksBuildAndTest(string command)
    {
        var (allowed, _) = ReadOnlyCommandValidator.ValidateCommand(command);
        Assert.False(allowed, $"Expected standard ReadOnly mode (Triage/Ideation) to block '{command}'.");
    }

    [Fact]
    public async Task SandboxBashToolModule_EnforcesAllowVerificationCommandsInReadOnlyScope()
    {
        var workDir = Path.GetTempPath();
        var envMock = new Mock<IExecutionEnvironment>();
        envMock.SetupGet(e => e.Tier).Returns(ExecutionTier.BareHost);
        envMock.Setup(e => e.ExecuteAsync(
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(0, "Passed!", string.Empty, TimeSpan.FromMilliseconds(50)));

        var resolverMock = new Mock<ISandboxPathResolver>();
        resolverMock.Setup(r => r.ResolveBashWorkingDirectory(It.IsAny<string?>(), It.IsAny<ExecutionTier>())).Returns(workDir);
        resolverMock.Setup(r => r.TranslateBashCommand(It.IsAny<string>(), It.IsAny<ExecutionTier>())).Returns<string, ExecutionTier>((cmd, _) => cmd);

        var filterRegistry = Mock.Of<NightCodeForge.Core.Workflow.Filtering.ICliOutputFilterRegistry>();

        // Verification scope (epic-goal-audit): allows dotnet test, blocks git push.
        var verifyScope = new CanonicalToolScope(workDir, IsReadOnly: true)
        {
            AllowVerificationCommandsInReadOnlyScope = true
        };
        var verifyModule = new SandboxBashToolModule(
            verifyScope,
            resolverMock.Object,
            envMock.Object,
            filterRegistry,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var testRes = await verifyModule.ExecuteStructuredAsync("dotnet test --no-build");
        Assert.Equal(0, testRes.ExitCode);
        envMock.Verify(e => e.ExecuteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<IReadOnlyDictionary<string, string>?>(), It.IsAny<CancellationToken>()), Times.Once);

        var pushRes = await verifyModule.ExecuteStructuredAsync("git push origin main");
        Assert.Equal(1, pushRes.ExitCode);
        Assert.Contains("[READ-ONLY VIOLATION]", pushRes.FormattedOutput);

        // Standard ReadOnly scope (Triage/Ideation): blocks dotnet test.
        var strictScope = new CanonicalToolScope(workDir, IsReadOnly: true)
        {
            AllowVerificationCommandsInReadOnlyScope = false
        };
        var strictModule = new SandboxBashToolModule(
            strictScope,
            resolverMock.Object,
            envMock.Object,
            filterRegistry,
            SecretRedactor.CreatePatternOnly(),
            NullLogger.Instance);

        var blockedRes = await strictModule.ExecuteStructuredAsync("dotnet test --no-build");
        Assert.Equal(1, blockedRes.ExitCode);
        Assert.Contains("[READ-ONLY VIOLATION]", blockedRes.FormattedOutput);
    }

    [Fact]
    public void IdeationSystemPromptBuilder_DeltaRefresh_EmitsUpdatedEpicMaturationContext()
    {
        var delta = IdeationSystemPromptBuilder.BuildWorkspaceContextUpdateDelta(
            previousBacklogDigest: "b",
            currentBacklogDigest: "b",
            previousAttachmentsDigest: "a",
            currentAttachmentsDigest: "a",
            previousHotspotsDigest: "h",
            currentHotspotsDigest: "h",
            previousEpicContextDigest: "<epic_maturation_context>Round 1</epic_maturation_context>",
            currentEpicContextDigest: "<epic_maturation_context>Round 2 Passed</epic_maturation_context>");

        Assert.NotNull(delta);
        Assert.Contains("<workspace_context_update>", delta!);
        Assert.Contains("Round 2 Passed", delta);

        var policy = BacklogMutationSessionPolicy.ForIdeation(sessionTaskId: 42);
        Assert.Equal(42, policy.SessionTaskId);
        Assert.Equal(BacklogMutationMode.Ideation, policy.Mode);
    }
}
