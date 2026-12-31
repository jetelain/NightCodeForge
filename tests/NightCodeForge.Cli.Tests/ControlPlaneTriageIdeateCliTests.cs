using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Tests;

public class ControlPlaneTriageIdeateCliTests
{
    [Fact]
    public async Task SseReader_IgnoresKeepaliveComments_AndParsesMultiLineData()
    {
        const string payload = """
            : keepalive

            event: delta
            data: {"text":"hello"}

            : keepalive
            event: custom
            data: line1
            data: line2

            """;
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        var events = new List<SseEvent>();
        await foreach (var evt in ControlPlaneSseReader.ReadEventsAsync(ms, CancellationToken.None))
        {
            events.Add(evt);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("delta", events[0].EventType);
        Assert.Equal("""{"text":"hello"}""", events[0].Data);
        Assert.Equal("custom", events[1].EventType);
        Assert.Equal("line1\nline2", events[1].Data);
    }

    [Fact]
    public async Task TriageCommand_StreamDetachesByDefault_AndCancelsOnlyWithFlag()
    {
        var cancelCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path == "/api/v1/workspaces/3/triage")
            {
                return StubHttpHandler.Json(HttpStatusCode.Accepted,
                    """{"runId":42,"workspaceId":3,"title":"Bug","status":"Running","statusUrl":"/api/v1/triage/42","streamUrl":"/api/v1/triage/42/stream"}""");
            }
            if (req.Method == HttpMethod.Get && path == "/api/v1/triage/42/stream")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingSseStream())
                };
            }
            if (req.Method == HttpMethod.Post && path == "/api/v1/triage/42/cancel")
            {
                Interlocked.Increment(ref cancelCalls);
                return StubHttpHandler.Json(HttpStatusCode.OK,
                    """{"runId":42,"workspaceId":3,"title":"Bug","baseBranch":"main","status":"Cancelled","startedAt":"2026-01-01T00:00:00Z","createdTaskIds":[],"modifiedTaskIds":[],"removedTaskIds":[]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler);
        Assert.Equal(Timeout.InfiniteTimeSpan, client.StreamingTimeout);

        // Passive detach (default)
        var passiveOptions = TriageCommand.ParseOptions(
            ["--url", "http://127.0.0.1:5000", "--workspace", "3", "--stdin", "--stream"],
            out var err);
        Assert.Null(err);
        Assert.NotNull(passiveOptions);

        var output = new List<string>();
        var cmd = new TriageCommand(
            (_, _) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler),
            _ => "test-key",
            () => "# Bug report",
            null,
            null);

        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
        {
            var code = await cmd.ExecuteAsync(passiveOptions!, output.Add, _ => { }, cts.Token);
            Assert.Equal(ControlPlaneExitCodes.Success, code);
        }
        Assert.Equal(0, cancelCalls);
        Assert.Contains(output, l => l.Contains("Detached from triage run #42"));

        // Opt-in cancel on interrupt
        var cancelOptions = TriageCommand.ParseOptions(
            ["--url", "http://127.0.0.1:5000", "--workspace", "3", "--stdin", "--stream", "--cancel-on-interrupt"],
            out err);
        Assert.Null(err);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
        {
            var code = await cmd.ExecuteAsync(cancelOptions!, output.Add, _ => { }, cts.Token);
            Assert.Equal(ControlPlaneExitCodes.Success, code);
        }
        Assert.Equal(1, cancelCalls);
    }

    [Fact]
    public async Task TriageCommand_CancelSubcommand_CallsCancelEndpoint()
    {
        var handler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.PathAndQuery == "/api/v1/triage/55/cancel")
            {
                return StubHttpHandler.Json(HttpStatusCode.OK,
                    """{"runId":55,"workspaceId":1,"title":"T","baseBranch":"main","status":"Cancelled","startedAt":"2026-01-01T00:00:00Z","createdTaskIds":[],"modifiedTaskIds":[],"removedTaskIds":[]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = TriageCommand.ParseOptions(["cancel", "55", "--url", "http://127.0.0.1:5000", "--json"], out var err);
        Assert.Null(err);
        var cmd = new TriageCommand(
            (_, _) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler),
            _ => "test-key",
            () => null,
            null,
            null);

        var outLines = new List<string>();
        var exitCode = await cmd.ExecuteAsync(options!, outLines.Add, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exitCode);
        using var doc = JsonDocument.Parse(string.Join('\n', outLines));
        Assert.Equal("Cancelled", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task TriageCommand_WaitExits1OnTriageFailure()
    {
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path == "/api/v1/workspaces/1/triage")
            {
                return StubHttpHandler.Json(HttpStatusCode.Accepted,
                    """{"runId":77,"workspaceId":1,"title":"Fail","status":"Running","statusUrl":"/api/v1/triage/77","streamUrl":"/api/v1/triage/77/stream"}""");
            }
            if (req.Method == HttpMethod.Get && path == "/api/v1/triage/77/stream")
            {
                const string sse = "event: started\ndata: {\"runId\":77}\n\nevent: error\ndata: {\"runId\":77,\"status\":\"Failed\",\"error\":\"Sandbox crashed\"}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = TriageCommand.ParseOptions(
            ["--url", "http://127.0.0.1:5000", "--workspace", "1", "--stdin", "--wait"],
            out var err);
        Assert.Null(err);
        var cmd = new TriageCommand(
            (_, _) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler),
            _ => "test-key",
            () => "# Bug",
            null,
            null);

        var errors = new List<string>();
        var exitCode = await cmd.ExecuteAsync(options!, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.RuntimeError, exitCode);
        Assert.Contains(errors, e => e.Contains("Sandbox crashed"));
    }

    [Fact]
    public async Task IdeateCommand_HeadlessJson_ReturnsWaitingForQuestionPayload()
    {
        var groupId = Guid.NewGuid();
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Post && path == "/api/v1/workspaces/2/ideation/sessions")
            {
                return StubHttpHandler.Json(HttpStatusCode.Created,
                    """{"sessionId":12,"workspaceId":2,"title":"Discovery","hasActiveTurn":false,"updatedAt":"2026-01-01T00:00:00Z","messages":[],"toolCalls":[],"proposals":[],"pendingQuestions":[]}""");
            }
            if (req.Method == HttpMethod.Post && path == "/api/v1/ideation/sessions/12/messages")
            {
                Assert.Contains(req.Headers.Accept, a => a.MediaType == "application/json");
                return StubHttpHandler.Json(HttpStatusCode.Accepted,
                    $$"""{"status":"waiting_for_question","sessionId":12,"questionGroupId":"{{groupId}}","questions":[{"index":0,"prompt":"Pick DB","options":["SQLite","Postgres"]}]}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = IdeateCommand.ParseOptions(
            ["--url", "http://127.0.0.1:5000", "--workspace", "2", "--prompt", "Plan storage", "--json"],
            out var err);
        Assert.Null(err);
        var cmd = new IdeateCommand(
            (_, _) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler),
            _ => "test-key",
            () => null,
            () => null,
            () => true,
            null,
            null);

        var outLines = new List<string>();
        var exitCode = await cmd.ExecuteAsync(options!, outLines.Add, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exitCode);
        using var doc = JsonDocument.Parse(string.Join('\n', outLines));
        Assert.Equal("waiting_for_question", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(12, doc.RootElement.GetProperty("sessionId").GetInt32());
        Assert.Equal(groupId, doc.RootElement.GetProperty("questionGroupId").GetGuid());
    }

    [Fact]
    public async Task IdeateCommand_NonInteractiveWithoutPrompt_ReturnsExit2()
    {
        var options = IdeateCommand.ParseOptions(["--url", "http://127.0.0.1:5000", "--workspace", "2"], out var err);
        Assert.Null(err);

        var cmd = new IdeateCommand(
            (_, _) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))),
            _ => "test-key",
            () => null,
            () => null,
            () => true,
            null,
            null);

        var errors = new List<string>();
        var code = await cmd.ExecuteAsync(options!, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, code);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public async Task IdeateCommand_List_DeleteConfirm_AndReplSlashCommands()
    {
        var acceptedPromote = false;
        var deletedSession = false;
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Get && path == "/api/v1/workspaces/2/ideation/sessions")
            {
                return StubHttpHandler.Json(HttpStatusCode.OK,
                    """{"workspaceId":2,"sessions":[{"sessionId":12,"workspaceId":2,"title":"Discovery","hasActiveTurn":false,"proposalCount":1,"updatedAt":"2026-01-01T00:00:00Z"}]}""");
            }
            if (req.Method == HttpMethod.Get && path == "/api/v1/ideation/sessions/12")
            {
                return StubHttpHandler.Json(HttpStatusCode.OK,
                    """{"sessionId":12,"workspaceId":2,"title":"Discovery","hasActiveTurn":false,"updatedAt":"2026-01-01T00:00:00Z","messages":[],"toolCalls":[],"proposals":[{"proposalId":99,"title":"Add CLI","description":"d","priority":3,"status":"Draft"}],"pendingQuestions":[]}""");
            }
            if (req.Method == HttpMethod.Post && path == "/api/v1/ideation/sessions/12/proposals/99/accept")
            {
                acceptedPromote = req.Content!.ReadAsStringAsync().Result.Contains("\"promote\": true") ||
                                  req.Content!.ReadAsStringAsync().Result.Contains("\"promote\":true");
                return StubHttpHandler.Json(HttpStatusCode.OK,
                    """{"sessionId":12,"proposalId":99,"taskId":99,"status":"Open","wasScheduled":true}""");
            }
            if (req.Method == HttpMethod.Delete && path == "/api/v1/ideation/sessions/12")
            {
                deletedSession = true;
                return StubHttpHandler.Json(HttpStatusCode.OK, """{"sessionId":12,"deleted":true}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cmd = new IdeateCommand(
            (_, _) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler),
            _ => "test-key",
            () => null,
            () => null,
            () => true,
            null,
            null);

        // Delete requires --confirm
        Assert.Null(IdeateCommand.ParseOptions(["delete", "12"], out var confirmErr));
        Assert.NotNull(confirmErr);

        var listOpt = IdeateCommand.ParseOptions(["list", "--url", "http://127.0.0.1:5000", "--workspace", "2", "--json"], out var err);
        Assert.Null(err);
        var listOut = new List<string>();
        Assert.Equal(0, await cmd.ExecuteAsync(listOpt!, listOut.Add, _ => { }, CancellationToken.None));
        Assert.Contains("Discovery", string.Join('\n', listOut));

        using var apiClient = new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler);
        var replOut = new List<string>();
        var (handled, shouldExit, _) = await cmd.HandleReplSlashCommandAsync(apiClient, 2, 12, "/accept 1 --promote", replOut.Add, _ => { }, CancellationToken.None);
        Assert.True(handled);
        Assert.False(shouldExit);
        Assert.True(acceptedPromote);

        var (exitHandled, exitFlag, _) = await cmd.HandleReplSlashCommandAsync(apiClient, 2, 12, "/exit", replOut.Add, _ => { }, CancellationToken.None);
        Assert.True(exitHandled);
        Assert.True(exitFlag);

        var delOpt = IdeateCommand.ParseOptions(["delete", "12", "--confirm", "--url", "http://127.0.0.1:5000"], out err);
        Assert.Null(err);
        Assert.Equal(0, await cmd.ExecuteAsync(delOpt!, _ => { }, _ => { }, CancellationToken.None));
        Assert.True(deletedSession);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));

        public static HttpResponseMessage Json(HttpStatusCode statusCode, string json) => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class BlockingSseStream : Stream
    {
        private bool _sentHeader;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentHeader)
            {
                _sentHeader = true;
                var bytes = Encoding.UTF8.GetBytes("event: started\ndata: {\"runId\":42}\n\n");
                bytes.CopyTo(buffer);
                return bytes.Length;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
