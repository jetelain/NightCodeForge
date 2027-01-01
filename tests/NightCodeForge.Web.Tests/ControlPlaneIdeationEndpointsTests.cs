using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public class ControlPlaneIdeationEndpointsTests
{
    private const string FakeSecret = "sk-splitsecret1234567890abcdef1234567890";

    [Fact]
    public async Task SessionCrud_IncludesGeneralAndEpicSessions_PreservesStageRunIsolation_AndModelOverride()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var ws = new Workspace { Id = 1, Name = "alpha", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(ws);

        var epic = await host.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Epic Alpha",
            Kind = TaskKind.Epic,
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        });
        var regularTask = await host.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Regular Task",
            Kind = TaskKind.Task,
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        });
        await host.TaskRepo.StartConversationAsync(epic.Id, StandardStageIds.Implementation, WorkflowStageKind.Agentic, 1, workspaceId: 1, conversationType: ConversationType.StageRun);

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());

        // Create general session with modelOverride
        var createGeneral = await client.PostAsync(
            "/api/v1/workspaces/1/ideation/sessions",
            IdeationTestHost.JsonBody("""{"title":"General Chat","modelOverride":"qwen3-coder:30b"}"""));
        Assert.Equal(HttpStatusCode.Created, createGeneral.StatusCode);
        using var genDoc = JsonDocument.Parse(await createGeneral.Content.ReadAsStringAsync());
        var generalId = genDoc.RootElement.GetProperty("sessionId").GetInt32();
        Assert.Equal("qwen3-coder:30b", genDoc.RootElement.GetProperty("modelOverride").GetString());

        // Create Epic-linked session
        var createEpic = await client.PostAsync(
            "/api/v1/workspaces/1/ideation/sessions",
            IdeationTestHost.JsonBody($$"""{"title":"Epic Maturation","taskId":{{epic.Id}}}"""));
        Assert.Equal(HttpStatusCode.Created, createEpic.StatusCode);
        using var epicDoc = JsonDocument.Parse(await createEpic.Content.ReadAsStringAsync());
        var epicSessionId = epicDoc.RootElement.GetProperty("sessionId").GetInt32();
        Assert.Equal(epic.Id, epicDoc.RootElement.GetProperty("taskId").GetInt32());

        // Non-Epic refinement delegates to IdeationRefinementService
        var createRefine = await client.PostAsync(
            "/api/v1/workspaces/1/ideation/sessions",
            IdeationTestHost.JsonBody($$"""{"taskId":{{regularTask.Id}}}"""));
        Assert.Equal(HttpStatusCode.Created, createRefine.StatusCode);
        using var refineDoc = JsonDocument.Parse(await createRefine.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(refineDoc.RootElement.GetProperty("seedPrompt").GetString()));

        // Verify StageRun isolation on the Epic task!
        var stageConvs = await host.TaskRepo.GetConversationsAsync(epic.Id);
        Assert.Single(stageConvs);
        Assert.All(stageConvs, c => Assert.Equal(ConversationType.StageRun, c.ConversationType));

        // Verify list returns all 3 ideation sessions (general + epic + refine)
        var listResp = await client.GetStringAsync("/api/v1/workspaces/1/ideation/sessions");
        using var listDoc = JsonDocument.Parse(listResp);
        Assert.Equal(3, listDoc.RootElement.GetProperty("sessions").GetArrayLength());

        // Filter by Epic taskId
        var filteredResp = await client.GetStringAsync($"/api/v1/workspaces/1/ideation/sessions?taskId={epic.Id}");
        using var filteredDoc = JsonDocument.Parse(filteredResp);
        Assert.Single(filteredDoc.RootElement.GetProperty("sessions").EnumerateArray());
        Assert.Equal(epicSessionId, filteredDoc.RootElement.GetProperty("sessions")[0].GetProperty("sessionId").GetInt32());

        // Delete general session when idle
        var delResp = await client.DeleteAsync($"/api/v1/ideation/sessions/{generalId}");
        Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
    }

    [Fact]
    public async Task SendMessageJson_Returns202OnQuestionAsked_WithoutDeadlocking_AndUnblocksViaAnswerEndpoint()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var ws = new Workspace { Id = 1, Name = "alpha", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(ws);
        var conv = await host.TaskRepo.StartIdeationConversationAsync(1, "Ask Test");

        var groupId = Guid.NewGuid();
        var question = new IdeationQuestion("Which database?", "Persistence choice", ["SQLite", "Postgres"]);
        Action<IdeationStreamUpdate>? subscriber = null;
        var answerSubmitted = false;

        host.Coordinator
            .Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns((int _, Action<IdeationStreamUpdate> cb) =>
            {
                subscriber = cb;
                return new IdeationStreamSubscription(null, () => subscriber = null);
            });

        host.Coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IdeationSendRequest _, CancellationToken _) =>
            {
                subscriber?.Invoke(new IdeationStreamUpdate(
                    IdeationStreamUpdateKind.QuestionAsked,
                    Questions: [question],
                    ConversationId: conv.Id,
                    QuestionGroupId: groupId));
                return true;
            });

        host.Coordinator
            .Setup(c => c.SubmitQuestionAnswersAsync(
                conv.Id,
                groupId,
                It.IsAny<IReadOnlyDictionary<int, string>>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                answerSubmitted = true;
                return true;
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/ideation/sessions/{conv.Id}/messages")
        {
            Content = IdeationTestHost.JsonBody("""{"prompt":"Design persistence"}""")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("waiting_for_question", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(groupId, doc.RootElement.GetProperty("questionGroupId").GetGuid());
        Assert.Equal("Which database?", doc.RootElement.GetProperty("questions")[0].GetProperty("prompt").GetString());

        // Submit answer to unblock
        var answerResp = await client.PostAsync(
            $"/api/v1/ideation/sessions/{conv.Id}/questions/{groupId}/answer",
            IdeationTestHost.JsonBody("""{"answers":{"0":"SQLite"}}"""));
        Assert.Equal(HttpStatusCode.OK, answerResp.StatusCode);
        Assert.True(answerSubmitted);
    }

    [Fact]
    public async Task SendMessageSse_RedactsSplitSecretAcrossDeltas_AndCancelsTurnOnDisconnect()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var conv = await host.TaskRepo.StartIdeationConversationAsync(1, "Stream Test");

        Action<IdeationStreamUpdate>? subscriber = null;
        var cancelCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        host.Coordinator
            .Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns((int _, Action<IdeationStreamUpdate> cb) =>
            {
                subscriber = cb;
                return new IdeationStreamSubscription(null, () => subscriber = null);
            });

        host.Coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Emit split secret across multiple small delta chunks!
                _ = Task.Run(async () =>
                {
                    await Task.Delay(25);
                    subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.MessageDelta, TextDelta: "Token: "));
                    subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.MessageDelta, TextDelta: FakeSecret[..10]));
                    subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.MessageDelta, TextDelta: FakeSecret[10..]));
                    subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.MessageDelta, TextDelta: " done."));
                    subscriber?.Invoke(new IdeationStreamUpdate(
                        IdeationStreamUpdateKind.Completed,
                        FinalResult: new IdeationResult($"Token: {FakeSecret} done.", [])));
                });
                return true;
            });

        host.Coordinator
            .Setup(c => c.CancelActiveTurnAsync(conv.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cancelCalled.TrySetResult();
                return Task.CompletedTask;
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/ideation/sessions/{conv.Id}/messages")
        {
            Content = IdeationTestHost.JsonBody("""{"prompt":"Stream please"}""")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("no-cache", resp.Headers.CacheControl?.ToString());
        Assert.Equal("no", resp.Headers.GetValues("X-Accel-Buffering").Single());
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("event: delta", body);
        Assert.Contains("event: completed", body);
        Assert.DoesNotContain(FakeSecret, body);

        // Now verify aborting an active SSE stream cancels the turn on the coordinator.
        host.Coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.MessageDelta, TextDelta: "working..."));
                return true;
            });

        using var abortCts = new CancellationTokenSource();
        using var abortReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/ideation/sessions/{conv.Id}/messages")
        {
            Content = IdeationTestHost.JsonBody("""{"prompt":"Hang forever"}""")
        };
        abortReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using (var abortResp = await client.SendAsync(abortReq, HttpCompletionOption.ResponseHeadersRead, abortCts.Token))
        {
            await using var s = await abortResp.Content.ReadAsStreamAsync(abortCts.Token);
            using var r = new StreamReader(s, Encoding.UTF8);
            var line = await r.ReadLineAsync(abortCts.Token);
            Assert.NotNull(line);
            abortCts.Cancel();
        }

        await cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendMessageSse_DisconnectAfterQuestionAsked_LeavesTurnSuspended_AndAllowsAnswer()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var conv = await host.TaskRepo.StartIdeationConversationAsync(1, "Question SSE Test");

        var groupId = Guid.NewGuid();
        var question = new IdeationQuestion(
            $"Use key {FakeSecret}?",
            $"Because {FakeSecret}",
            [$"OptA-{FakeSecret}", "OptB"]);
        Action<IdeationStreamUpdate>? subscriber = null;
        var cancelCalled = false;
        var answerSubmitted = false;

        host.Coordinator
            .Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns((int _, Action<IdeationStreamUpdate> cb) =>
            {
                subscriber = cb;
                return new IdeationStreamSubscription(null, () => subscriber = null);
            });

        host.Coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                subscriber?.Invoke(new IdeationStreamUpdate(
                    IdeationStreamUpdateKind.QuestionAsked,
                    Questions: [question],
                    ConversationId: conv.Id,
                    QuestionGroupId: groupId));
                return true;
            });

        host.Coordinator
            .Setup(c => c.CancelActiveTurnAsync(conv.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cancelCalled = true;
                return Task.CompletedTask;
            });

        host.Coordinator
            .Setup(c => c.SubmitQuestionAnswersAsync(
                conv.Id,
                groupId,
                It.IsAny<IReadOnlyDictionary<int, string>>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                answerSubmitted = true;
                return true;
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        using (var cts = new CancellationTokenSource())
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/ideation/sessions/{conv.Id}/messages")
            {
                Content = IdeationTestHost.JsonBody("""{"prompt":"Ask me"}""")
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var eventLine = await reader.ReadLineAsync(cts.Token);
            var dataLine = await reader.ReadLineAsync(cts.Token);
            Assert.Equal("event: question", eventLine);
            Assert.NotNull(dataLine);
            Assert.DoesNotContain(FakeSecret, dataLine);
            cts.Cancel();
        }

        await Task.Delay(150);
        Assert.False(cancelCalled);

        var answerResp = await client.PostAsync(
            $"/api/v1/ideation/sessions/{conv.Id}/questions/{groupId}/answer",
            IdeationTestHost.JsonBody("""{"answers":{"0":"OptB"}}"""));
        Assert.Equal(HttpStatusCode.OK, answerResp.StatusCode);
        Assert.True(answerSubmitted);
    }

    [Fact]
    public async Task SendMessageSse_RedactsSplitThinkingDelta_AndFlushesBeforeToolStart()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var conv = await host.TaskRepo.StartIdeationConversationAsync(1, "Thinking Flush Test");

        Action<IdeationStreamUpdate>? subscriber = null;
        host.Coordinator
            .Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns((int _, Action<IdeationStreamUpdate> cb) =>
            {
                subscriber = cb;
                return new IdeationStreamSubscription(null, () => subscriber = null);
            });

        host.Coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.ThinkingDelta, TextDelta: "Key "));
                subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.ThinkingDelta, TextDelta: FakeSecret[..8]));
                subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.ThinkingDelta, TextDelta: FakeSecret[8..]));
                subscriber?.Invoke(new IdeationStreamUpdate(IdeationStreamUpdateKind.MessageDelta, TextDelta: "draft"));
                subscriber?.Invoke(new IdeationStreamUpdate(
                    IdeationStreamUpdateKind.ToolCallStarted,
                    ToolCall: new IdeationToolCallInfo("c1", "read_file", "{}")));
                subscriber?.Invoke(new IdeationStreamUpdate(
                    IdeationStreamUpdateKind.Completed,
                    FinalResult: new IdeationResult("ok", [])));
                return true;
            });

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/ideation/sessions/{conv.Id}/messages")
        {
            Content = IdeationTestHost.JsonBody("""{"prompt":"Think then call tool"}""")
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var resp = await client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.DoesNotContain(FakeSecret, body);

        var deltaIdx = body.IndexOf("draft", StringComparison.Ordinal);
        var toolIdx = body.IndexOf("event: tool_start", StringComparison.Ordinal);
        Assert.True(deltaIdx >= 0 && toolIdx > deltaIdx, "Message delta buffer must be flushed before tool_start.");
    }

    [Fact]
    public async Task SendMessage_ConcurrentTurnReturns409SessionTurnInProgress_AndUnmatchedAnswerReturns409Conflict()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var conv = await host.TaskRepo.StartIdeationConversationAsync(1, "Concurrent Guard");

        host.Coordinator
            .Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns(new IdeationStreamSubscription(null, static () => { }));
        host.Coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        host.Coordinator
            .Setup(c => c.SubmitQuestionAnswersAsync(
                conv.Id,
                It.IsAny<Guid>(),
                It.IsAny<IReadOnlyDictionary<int, string>>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        using var client = host.CreateAuthorizedClient(host.GetDefaultKey());
        var busyResp = await client.PostAsync(
            $"/api/v1/ideation/sessions/{conv.Id}/messages",
            IdeationTestHost.JsonBody("""{"prompt":"Competing turn"}"""));
        Assert.Equal(HttpStatusCode.Conflict, busyResp.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.SessionTurnInProgress, await busyResp.Content.ReadAsStringAsync());

        var badAnswerResp = await client.PostAsync(
            $"/api/v1/ideation/sessions/{conv.Id}/questions/{Guid.NewGuid()}/answer",
            IdeationTestHost.JsonBody("""{"answers":{"0":"Yes"}}"""));
        Assert.Equal(HttpStatusCode.Conflict, badAnswerResp.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.Conflict, await badAnswerResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Proposals_AcceptAndReject_DeleteGuard_ReadOnlyForbidden_AndStandby409()
    {
        await using var host = await IdeationTestHost.CreateAsync(isStandby: false);
        var ws = new Workspace { Id = 1, Name = "alpha", DefaultBaseBranch = "main", RepositoryPath = host.TempRoot };
        host.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(ws);
        var conv = await host.TaskRepo.StartIdeationConversationAsync(1, "Proposals");

        var draft = await host.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Draft Task",
            Description = "Desc",
            Status = TaskOverallStatus.Draft,
            BaseBranch = "main"
        });
        var openTask = await host.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Open Task",
            Description = "Already open",
            Status = TaskOverallStatus.Open,
            BaseBranch = "main"
        });

        host.ProposalService
            .Setup(p => p.ApproveAndQueueProposalAsync(ws, It.IsAny<IdeationProposalViewModel>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Workspace _, IdeationProposalViewModel vm, CancellationToken _) =>
            {
                draft.Status = TaskOverallStatus.Open;
                return new PromoteProposalResult(draft, null, WasScheduled: true);
            });

        host.ProposalService
            .Setup(p => p.PurgeDraftProposalAsync(ws, It.IsAny<IdeationProposalViewModel>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Cannot discard Draft task because active task depends on it."));

        using var fullClient = host.CreateAuthorizedClient(host.GetDefaultKey());
        var roKey = await host.MintKeyAsync("ro", ControlPlaneScopes.ApiRead);
        using var roClient = host.CreateAuthorizedClient(roKey);

        // Read-only forbidden on mutating ideation endpoints
        var roCreate = await roClient.PostAsync("/api/v1/workspaces/1/ideation/sessions", IdeationTestHost.JsonBody("""{"title":"Nope"}"""));
        Assert.Equal(HttpStatusCode.Forbidden, roCreate.StatusCode);

        // Accept non-Draft returns 409
        var conflictAccept = await fullClient.PostAsync(
            $"/api/v1/ideation/sessions/{conv.Id}/proposals/{openTask.Id}/accept",
            IdeationTestHost.JsonBody("""{"promote":true}"""));
        Assert.Equal(HttpStatusCode.Conflict, conflictAccept.StatusCode);

        // Accept Draft with promote=true
        var acceptResp = await fullClient.PostAsync(
            $"/api/v1/ideation/sessions/{conv.Id}/proposals/{draft.Id}/accept",
            IdeationTestHost.JsonBody("""{"promote":true}"""));
        Assert.Equal(HttpStatusCode.OK, acceptResp.StatusCode);
        using var accDoc = JsonDocument.Parse(await acceptResp.Content.ReadAsStringAsync());
        Assert.Equal("Open", accDoc.RootElement.GetProperty("status").GetString());
        Assert.True(accDoc.RootElement.GetProperty("wasScheduled").GetBoolean());

        // Reject Draft with blocking dependent returns 409
        var draft2 = await host.TaskRepo.CreateAsync(new ForgeTask
        {
            WorkspaceId = 1,
            Title = "Draft 2",
            Description = "Blocked",
            Status = TaskOverallStatus.Draft,
            BaseBranch = "main"
        });
        var rejectResp = await fullClient.PostAsync($"/api/v1/ideation/sessions/{conv.Id}/proposals/{draft2.Id}/reject", null);
        Assert.Equal(HttpStatusCode.Conflict, rejectResp.StatusCode);

        // Delete session while turn is actively running returns 409
        host.Coordinator.Setup(c => c.IsConversationGenerating(conv.Id)).Returns(true);
        var busyDelete = await fullClient.DeleteAsync($"/api/v1/ideation/sessions/{conv.Id}");
        Assert.Equal(HttpStatusCode.Conflict, busyDelete.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.SessionTurnInProgress, await busyDelete.Content.ReadAsStringAsync());

        // Standby 409 check
        await using var standbyHost = await IdeationTestHost.CreateAsync(isStandby: true);
        using var standbyClient = standbyHost.CreateAuthorizedClient(standbyHost.GetDefaultKey());
        var standbyResp = await standbyClient.PostAsync("/api/v1/workspaces/1/ideation/sessions", IdeationTestHost.JsonBody("""{"title":"Nope"}"""));
        Assert.Equal(HttpStatusCode.Conflict, standbyResp.StatusCode);
        Assert.Contains(ControlPlaneErrorCodes.InstanceStandby, await standbyResp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StreamMessageAsync_MultipleIdleKeepalives_DoNotThrow_AndStillStreamsEvents()
    {
        var workspaceRepo = new Mock<IWorkspaceRepository>();
        var taskRepo = new InMemoryTaskRepository();
        var coordinator = new Mock<IIdeationConversationCoordinator>();
        var proposalService = new Mock<IIdeationProposalService>();
        var redactor = SecretRedactor.CreatePatternOnly();
        var refinementService = new IdeationRefinementService(taskRepo);

        var ws = new Workspace { Id = 1, Name = "alpha", DefaultBaseBranch = "main", RepositoryPath = Path.GetTempPath() };
        workspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(ws);
        var conv = await taskRepo.StartIdeationConversationAsync(1, "Keepalive Test");

        Action<IdeationStreamUpdate>? subscriber = null;
        coordinator
            .Setup(c => c.Subscribe(conv.Id, It.IsAny<Action<IdeationStreamUpdate>>()))
            .Returns((int _, Action<IdeationStreamUpdate> cb) =>
            {
                subscriber = cb;
                return new IdeationStreamSubscription(null, () => subscriber = null);
            });
        coordinator
            .Setup(c => c.StartTurnAsync(It.IsAny<IdeationSendRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var service = new ControlPlaneIdeationService(
            workspaceRepo.Object,
            taskRepo,
            coordinator.Object,
            proposalService.Object,
            refinementService,
            redactor,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlPlaneIdeationService>.Instance)
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(25)
        };

        var pipe = new System.IO.Pipelines.Pipe();
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        httpContext.Response.Body = pipe.Writer.AsStream();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var streamTask = service.StreamMessageAsync(
            conv.Id,
            new ControlPlaneSendIdeationMessageRequest("Hello"),
            httpContext.Response,
            cts.Token);

        await using var readerStream = pipe.Reader.AsStream();
        using var reader = new StreamReader(readerStream, Encoding.UTF8);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(": keepalive", await reader.ReadLineAsync(cts.Token));
            Assert.Equal(string.Empty, await reader.ReadLineAsync(cts.Token));
        }

        Assert.NotNull(subscriber);
        subscriber!(new IdeationStreamUpdate(
            IdeationStreamUpdateKind.MessageDelta,
            TextDelta: "After keepalives",
            ConversationId: conv.Id));
        subscriber!(new IdeationStreamUpdate(
            IdeationStreamUpdateKind.Completed,
            FinalResult: new IdeationResult("After keepalives", Array.Empty<IdeationProposal>(), IsCancelled: false),
            ConversationId: conv.Id));

        await streamTask;
        await pipe.Writer.CompleteAsync();

        var remaining = await reader.ReadToEndAsync(cts.Token);
        Assert.Contains("event: delta", remaining);
        Assert.Contains("After keepalives", remaining);
        Assert.Contains("event: completed", remaining);
    }

    private sealed class IdeationTestHost : IAsyncDisposable
    {
        public string TempRoot { get; }
        public WebApplication Host { get; }
        public Mock<IWorkspaceRepository> WorkspaceRepo { get; } = new();
        public InMemoryTaskRepository TaskRepo { get; } = new();
        public Mock<IIdeationConversationCoordinator> Coordinator { get; } = new();
        public Mock<IIdeationProposalService> ProposalService { get; } = new();

        private IdeationTestHost(string tempRoot, WebApplication host)
        {
            TempRoot = tempRoot;
            Host = host;
        }

        public static async Task<IdeationTestHost> CreateAsync(bool isStandby)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-1268d-ideation-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            var ownership = new Mock<IInstanceOwnershipStore>();
            ownership.Setup(o => o.IsStandby).Returns(isStandby);
            ownership.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
            {
                State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
            });

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = tempRoot,
                EnvironmentName = Environments.Production
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            var ctx = new IdeationTestHost(tempRoot, null!);
            ctx.Coordinator
                .Setup(c => c.StartConversationAsync(
                    It.IsAny<int>(),
                    It.IsAny<string?>(),
                    It.IsAny<int?>(),
                    It.IsAny<string?>(),
                    It.IsAny<IdeationSessionOptions?>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<int?>()))
                .Returns(async (int wsId, string? title, int? _, string? __, IdeationSessionOptions? opts, CancellationToken ct, int? taskId) =>
                {
                    var conv = await ctx.TaskRepo.StartIdeationConversationAsync(wsId, title, opts?.ModelOverride, cancellationToken: ct, taskId: taskId);
                    return new IdeationSessionHandle(conv, null, opts);
                });

            ctx.Coordinator
                .Setup(c => c.DeleteConversationAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int wsId, int convId, CancellationToken ct) => ctx.TaskRepo.DeleteIdeationConversationAsync(wsId, convId, ct));

            builder.Services.AddNightCodeForgeWebAuth(tempRoot, isShowcaseMode: false, bootstrapLogger: null);
            builder.Services.AddSingleton<ISecretRedactor>(SecretRedactor.CreatePatternOnly());
            builder.Services.AddSingleton(ownership.Object);
            builder.Services.AddSingleton(ctx.WorkspaceRepo.Object);
            builder.Services.AddSingleton<ITaskRepository>(ctx.TaskRepo);
            builder.Services.AddSingleton(ctx.Coordinator.Object);
            builder.Services.AddSingleton(ctx.ProposalService.Object);
            builder.Services.AddScoped<IdeationRefinementService>();
            builder.Services.AddSingleton(Mock.Of<IControlPlaneQueryService>());
            builder.Services.AddSingleton(Mock.Of<IControlPlaneMutationService>());
            builder.Services.AddSingleton(Mock.Of<NightCodeForge.Core.Interfaces.IContainerStackImageMaintenanceService>());
            builder.Services.AddScoped<IControlPlaneIdeationService, ControlPlaneIdeationService>();

            var app = builder.Build();
            app.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();
            app.UseControlPlaneJsonStatusCodes();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapControlPlaneEndpoints();
            await app.StartAsync();

            var field = typeof(IdeationTestHost).GetField("<Host>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            field.SetValue(ctx, app);
            return ctx;
        }

        public HttpClient CreateAuthorizedClient(string apiKey)
        {
            var client = new HttpClient { BaseAddress = new Uri(Host.Urls.Single()) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            return client;
        }

        public string GetDefaultKey() => Host.Services.GetRequiredService<IApiKeyStore>().GetDefaultKey();

        public async Task<string> MintKeyAsync(string name, params string[] scopes)
        {
            var store = Host.Services.GetRequiredService<IApiKeyStore>();
            var res = await store.CreateUserKeyAsync(name, new ApiKeyCreateOptions
            {
                Scopes = scopes,
                ValidFor = TimeSpan.FromHours(1)
            });
            Assert.True(res.Success);
            return res.Created!.Key;
        }

        public static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync();
            await Host.DisposeAsync();
            try { Directory.Delete(TempRoot, recursive: true); } catch { /* temp cleanup */ }
        }
    }
}
