using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneMutationCliTests : IDisposable
{
    private readonly string _tempRoot;

    public ControlPlaneMutationCliTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-cp-mut-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Theory]
    [InlineData("approve", "10")]
    [InlineData("reject", "10")]
    [InlineData("cancel", "10")]
    public void TaskCommand_DestructiveSubcommands_RequireConfirmFlag(string sub, string id)
    {
        var opts = TaskCommand.ParseOptions([sub, id], out var error);
        Assert.Null(opts);
        Assert.NotNull(error);
        Assert.Contains("--confirm", error, StringComparison.Ordinal);

        var confirmed = TaskCommand.ParseOptions([sub, id, "--confirm", "--as", "agent", "--json"], out var confirmedErr);
        Assert.Null(confirmedErr);
        Assert.NotNull(confirmed);
        Assert.True(confirmed!.Confirm);
        Assert.Equal(ControlPlaneActorValues.CliAgent, confirmed.Connection.ActorHeader);
    }

    [Fact]
    public void TaskRestart_HardResetRequiresConfirm_PreserveWorkDoesNot()
    {
        var missingConfirm = TaskCommand.ParseOptions(["restart", "10", "--mode", "hard-reset"], out var err);
        Assert.Null(missingConfirm);
        Assert.Contains("--confirm", err, StringComparison.Ordinal);

        var preserve = TaskCommand.ParseOptions(["restart", "10", "--mode", "preserve-work", "--hint", "Retry cleanly"], out var pErr);
        Assert.Null(pErr);
        Assert.NotNull(preserve);
        Assert.Equal("preserve-work", preserve!.RestartMode);
    }

    [Fact]
    public void ConnectionOptions_AsFlag_RejectsInvalidValues()
    {
        var userOpts = TaskCommand.ParseOptions(["show", "1", "--as", "user"], out var uErr);
        Assert.Null(uErr);
        Assert.Equal(ControlPlaneActorValues.CliUser, userOpts!.Connection.ActorHeader);

        var bad = TaskCommand.ParseOptions(["show", "1", "--as", "root"], out var bErr);
        Assert.Null(bad);
        Assert.Contains("Expected 'user' or 'agent'", bErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskCommand_AnswerFromFileAndStdin_PromoteDryRun_AndRestartRouting()
    {
        var captured = new List<(HttpMethod Method, string Path, string? Actor, string Body)>();
        var handler = new RecordingHandler(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            var actor = req.Headers.TryGetValues(ControlPlaneHeaders.Actor, out var vals) ? string.Join(",", vals) : null;
            captured.Add((req.Method, req.RequestUri!.PathAndQuery, actor, body));

            if (req.RequestUri.PathAndQuery == "/api/v1/tasks/promote-batch")
            {
                return JsonResponse("""{"dryRun":true,"promotedTaskIds":[1,2],"items":[{"taskId":1,"title":"A","action":"would_promote"},{"taskId":2,"title":"B","action":"would_promote"}]}""");
            }
            return JsonResponse("""{"taskId":10,"action":"ok","status":"Open","actor":"cli:agent","message":"Done"}""");
        });

        var answerFile = Path.Combine(_tempRoot, "answers.json");
        await File.WriteAllTextAsync(answerFile, """[{"questionId":5,"answer":"Use PostgreSQL"}]""");

        var cmd = new TaskCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            name => name == "NCF_API_KEY" ? "test-key" : null,
            () => """{"answers":[{"questionId":6,"answer":"Yes"}]}""",
            null,
            _tempRoot);

        var stdout = new List<string>();
        var stderr = new List<string>();

        // 1. answer --file
        var fileOpts = TaskCommand.ParseOptions(["answer", "10", "-f", answerFile, "--as", "agent", "--url", "http://127.0.0.1:5000", "--json"], out var err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(fileOpts!, stdout.Add, stderr.Add, CancellationToken.None));

        // 2. answer --stdin
        var stdinOpts = TaskCommand.ParseOptions(["answer", "10", "--stdin", "--as", "user", "--url", "http://127.0.0.1:5000"], out err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(stdinOpts!, stdout.Add, stderr.Add, CancellationToken.None));

        // 3. promote --dry-run
        var promoteOpts = TaskCommand.ParseOptions(["promote", "1", "2", "--priority", "2", "--merge-mode", "pr", "--dry-run", "--url", "http://127.0.0.1:5000"], out err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(promoteOpts!, stdout.Add, stderr.Add, CancellationToken.None));

        // 4. restart --mode hard-reset --confirm routes to /hard-reset
        var hardResetOpts = TaskCommand.ParseOptions(["restart", "10", "--mode", "hard-reset", "--confirm", "--as", "agent", "--url", "http://127.0.0.1:5000"], out err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(hardResetOpts!, stdout.Add, stderr.Add, CancellationToken.None));

        Assert.Equal("/api/v1/tasks/10/answer", captured[0].Path);
        Assert.Equal(ControlPlaneActorValues.CliAgent, captured[0].Actor);
        Assert.Contains("Use PostgreSQL", captured[0].Body, StringComparison.Ordinal);

        Assert.Equal("/api/v1/tasks/10/answer", captured[1].Path);
        Assert.Equal(ControlPlaneActorValues.CliUser, captured[1].Actor);
        Assert.Contains("Yes", captured[1].Body, StringComparison.Ordinal);

        Assert.Equal("/api/v1/tasks/promote-batch", captured[2].Path);
        Assert.Contains("\"dryRun\":true", captured[2].Body.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);

        Assert.Equal("/api/v1/tasks/10/hard-reset", captured[3].Path);
        Assert.Equal(ControlPlaneActorValues.CliAgent, captured[3].Actor);
    }

    [Fact]
    public async Task EnvAndOpsCommands_InvokeExpectedHttpEndpoints()
    {
        var paths = new List<string>();
        var handler = new RecordingHandler(req =>
        {
            paths.Add(req.RequestUri!.PathAndQuery);
            return req.RequestUri.PathAndQuery switch
            {
                "/api/v1/remediation/purge-git-locks" => JsonResponse("""{"workspaceId":2,"taskId":9,"removedLockPaths":["/r/.git/index.lock"],"inspectedPaths":["/r"]}"""),
                "/api/v1/remediation/recreate-container" => JsonResponse("""{"scopeKind":"TaskWorktree","workspaceId":2,"taskId":9,"containerName":"ncf-9","containerImage":"img","isContainerRunning":true,"driftDescription":null}"""),
                "/api/v1/remediation/reset-router-affinity" => JsonResponse("""{"sessionId":"task-9-impl","released":true}"""),
                "/api/v1/operations/pause" => JsonResponse("""{"isPaused":true,"changed":true,"reclaimStatus":"Idle","actor":"cli:agent","message":"Operations paused."}"""),
                "/api/v1/operations/resume" => JsonResponse("""{"isPaused":false,"changed":true,"reclaimStatus":"Idle","actor":"cli:agent","message":"Operations resumed."}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        });

        var envCmd = new EnvCommand(
            (t, c) => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, handler, c.ActorHeader),
            n => n == "NCF_API_KEY" ? "k" : null,
            () => null,
            null,
            _tempRoot);
        var opsCmd = new OpsCommand(
            (t, c) => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, handler, c.ActorHeader),
            n => n == "NCF_API_KEY" ? "k" : null,
            () => null,
            null,
            _tempRoot);

        var stdout = new List<string>();
        var stderr = new List<string>();

        Assert.Equal(0, await envCmd.ExecuteAsync(EnvCommand.ParseOptions(["purge-locks", "--workspace", "2", "--task", "9", "--url", "http://127.0.0.1:5000"], out _)!, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal(0, await envCmd.ExecuteAsync(EnvCommand.ParseOptions(["recreate-container", "--workspace", "2", "--task", "9", "--readonly", "--url", "http://127.0.0.1:5000"], out _)!, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal(0, await envCmd.ExecuteAsync(EnvCommand.ParseOptions(["reset-affinity", "--task", "9", "--stage", "impl", "--url", "http://127.0.0.1:5000"], out _)!, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal(0, await opsCmd.ExecuteAsync(OpsCommand.ParseOptions(["pause", "--as", "agent", "--url", "http://127.0.0.1:5000"], out _)!, stdout.Add, stderr.Add, CancellationToken.None));
        Assert.Equal(0, await opsCmd.ExecuteAsync(OpsCommand.ParseOptions(["resume", "--as", "agent", "--url", "http://127.0.0.1:5000"], out _)!, stdout.Add, stderr.Add, CancellationToken.None));

        Assert.Equal(
        [
            "/api/v1/remediation/purge-git-locks",
            "/api/v1/remediation/recreate-container",
            "/api/v1/remediation/reset-router-affinity",
            "/api/v1/operations/pause",
            "/api/v1/operations/resume"
        ], paths);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    [Theory]
    [InlineData("demote")]
    [InlineData("suspend")]
    public async Task TaskCommand_DemoteAndSuspendAlias_SendSinglePost_NoPreflightGet_AndSupportJson(string subcommand)
    {
        var requests = new List<(HttpMethod Method, string Path, string? Actor, string Body)>();
        var handler = new RecordingHandler(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            var actor = req.Headers.TryGetValues(ControlPlaneHeaders.Actor, out var vals) ? string.Join(",", vals) : null;
            requests.Add((req.Method, req.RequestUri!.PathAndQuery, actor, body));

            return JsonResponse("""{"id":42,"status":"Suggested","hadExecutionRun":true,"discardedWork":true,"clearedPullRequestNumber":9,"skippedQuestionCount":2,"dependentTaskIds":[43,44]}""");
        });

        var cmd = new TaskCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            name => name == "NCF_API_KEY" ? "test-key" : null,
            () => null,
            null,
            _tempRoot);

        var stdout = new List<string>();
        var stderr = new List<string>();
        var opts = TaskCommand.ParseOptions(
            [subcommand, "42", "--reason", "Spec rework", "--confirm", "--as", "agent", "--json", "--url", "http://127.0.0.1:5000"],
            out var parseErr);

        Assert.Null(parseErr);
        Assert.NotNull(opts);

        var exitCode = await cmd.ExecuteAsync(opts!, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exitCode);
        Assert.Empty(stderr);

        // Strictly a single POST with NO pre-flight GET!
        var reqInfo = Assert.Single(requests);
        Assert.Equal(HttpMethod.Post, reqInfo.Method);
        Assert.Equal("/api/v1/tasks/42/demote", reqInfo.Path);
        Assert.Equal(ControlPlaneActorValues.CliAgent, reqInfo.Actor);

        using var reqDoc = JsonDocument.Parse(reqInfo.Body);
        Assert.Equal("Spec rework", reqDoc.RootElement.GetProperty("reason").GetString());
        Assert.True(reqDoc.RootElement.GetProperty("confirmDiscardWork").GetBoolean());

        using var outDoc = JsonDocument.Parse(stdout.Single());
        Assert.Equal("Suggested", outDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal(9, outDoc.RootElement.GetProperty("clearedPullRequestNumber").GetInt32());
    }

    [Fact]
    public async Task TaskCommand_Demote_On409ConfirmationRequired_Exits2WithClearWarning()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body)>();
        var handler = new RecordingHandler(req =>
        {
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            requests.Add((req.Method, req.RequestUri!.PathAndQuery, body));
            return new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(
                    """{"error":"Confirmation required for task #42.","code":"CONFIRMATION_REQUIRED","hasExecutionRun":true,"hasOpenPullRequest":true,"dependentTaskIds":[50,51]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var cmd = new TaskCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            name => name == "NCF_API_KEY" ? "test-key" : null,
            () => null,
            null,
            _tempRoot);

        var stdout = new List<string>();
        var stderr = new List<string>();
        var opts = TaskCommand.ParseOptions(["demote", "42", "--url", "http://127.0.0.1:5000"], out var parseErr);

        Assert.Null(parseErr);
        Assert.NotNull(opts);

        var exitCode = await cmd.ExecuteAsync(opts!, stdout.Add, stderr.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exitCode);
        Assert.Empty(stdout);

        var reqInfo = Assert.Single(requests);
        Assert.Equal(HttpMethod.Post, reqInfo.Method);
        using var reqDoc = JsonDocument.Parse(reqInfo.Body);
        Assert.False(reqDoc.RootElement.GetProperty("confirmDiscardWork").GetBoolean());

        var errText = string.Join("\n", stderr);
        Assert.Contains("Confirmation required", errText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Pull Request", errText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#50", errText, StringComparison.Ordinal);
        Assert.Contains("#51", errText, StringComparison.Ordinal);
        Assert.Contains("--confirm", errText, StringComparison.Ordinal);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
