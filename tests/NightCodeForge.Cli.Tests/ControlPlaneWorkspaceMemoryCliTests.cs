using System.Net;
using System.Text;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneWorkspaceMemoryCliTests
{
    [Fact]
    public async Task WorkspaceProbeAddUpdateRemove_ExecuteStrictlyOverHttp()
    {
        var requests = new List<(HttpMethod Method, string Path)>();
        var handler = new RecordingHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requests.Add((req.Method, path));

            if (path == "/api/v1/workspaces/probe")
            {
                return Task.FromResult(JsonResponse("""{"exists":true,"isGitRepository":true,"canonicalPath":"/repos/demo","suggestedName":"demo","availableBranches":["main"],"detectedBaseBranch":"main","detectedTechStack":".NET","remoteUrls":[],"hasAgentsMarkdown":true,"hasUnbornHead":false,"warningMessage":null,"lineEndingRecommendation":null}"""));
            }
            if (path == "/api/v1/workspaces" && req.Method == HttpMethod.Get)
            {
                return Task.FromResult(JsonResponse("""{"workspaces":[{"id":3,"name":"demo","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/demo","defaultBaseBranch":"main","executionMode":"ContainerSandbox","defaultWorkflowId":null,"statusCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0}]}"""));
            }
            if (req.Method == HttpMethod.Delete)
            {
                return Task.FromResult(JsonResponse("""{"workspaceId":3,"removed":true,"message":"Workspace #3 removed."}"""));
            }
            return Task.FromResult(JsonResponse("""{"id":3,"uid":"00000000-0000-0000-0000-000000000001","name":"demo","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/demo","defaultBaseBranch":"main","executionMode":"ContainerSandbox","containerImage":null,"containerName":null,"ext4MirrorPath":null,"wslDistribution":null,"buildTimeoutSeconds":180,"testTimeoutSeconds":180,"defaultWorkflowId":null,"globalSkillsInjectionMode":"Inherit","gitHub":{"enabled":false,"repositoryOwner":null,"repositoryName":null,"issueTriageEnabled":false,"pullRequestDeliveryEnabled":false,"taskMirroringEnabled":false,"pollingIntervalMinutes":5},"statusCounts":{},"internalCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0,"createdAt":"2026-01-01T00:00:00Z"}"""));
        });

        var cmd = new WorkspaceCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            _ => null,
            () => "test-key",
            null,
            null);

        var outLines = new List<string>();
        var errLines = new List<string>();

        var probeOpts = WorkspaceCommand.ParseOptions(["probe", "/repos/demo", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e1);
        Assert.Null(e1);
        Assert.Equal(0, await cmd.ExecuteAsync(probeOpts!, outLines.Add, errLines.Add, CancellationToken.None));

        var addOpts = WorkspaceCommand.ParseOptions(["add", "/repos/demo", "--name", "demo", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e2);
        Assert.Null(e2);
        Assert.Equal(0, await cmd.ExecuteAsync(addOpts!, outLines.Add, errLines.Add, CancellationToken.None));

        var updateOpts = WorkspaceCommand.ParseOptions(["update", "3", "--branch", "develop", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e3);
        Assert.Null(e3);
        Assert.Equal(0, await cmd.ExecuteAsync(updateOpts!, outLines.Add, errLines.Add, CancellationToken.None));

        // Remove requires --confirm
        Assert.Null(WorkspaceCommand.ParseOptions(["remove", "3", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var missingConfirmErr));
        Assert.Contains("--confirm", missingConfirmErr, StringComparison.OrdinalIgnoreCase);

        var removeOpts = WorkspaceCommand.ParseOptions(["remove", "3", "--confirm", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e4);
        Assert.Null(e4);
        Assert.Equal(0, await cmd.ExecuteAsync(removeOpts!, outLines.Add, errLines.Add, CancellationToken.None));

        Assert.Contains(requests, r => r.Method == HttpMethod.Post && r.Path == "/api/v1/workspaces/probe");
        Assert.Contains(requests, r => r.Method == HttpMethod.Post && r.Path == "/api/v1/workspaces");
        Assert.Contains(requests, r => r.Method == HttpMethod.Patch && r.Path == "/api/v1/workspaces/3");
        Assert.Contains(requests, r => r.Method == HttpMethod.Delete && r.Path == "/api/v1/workspaces/3");
    }

    [Fact]
    public async Task MemoryListShowSetDelete_UseDisambiguatedSharedAndLocalRoutes()
    {
        var requests = new List<(HttpMethod Method, string Path)>();
        var handler = new RecordingHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            requests.Add((req.Method, path));

            if (path == "/api/v1/workspaces")
            {
                return Task.FromResult(JsonResponse("""{"workspaces":[{"id":5,"name":"demo","emoji":null,"colorCode":null,"repositoryPath":"/repos/demo","defaultBaseBranch":"main","executionMode":"BareHost","defaultWorkflowId":null,"statusCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0}]}"""));
            }
            if (path == "/api/v1/workspaces/5/memory")
            {
                return Task.FromResult(JsonResponse("""{"workspaceId":5,"shared":[],"local":[],"pinnedBudget":null}"""));
            }
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(JsonResponse("""{"workspaceId":5,"entry":{"scope":"shared","relativePath":"AGENTS.md","sizeBytes":10,"lineCount":1,"modifiedAtUtc":"2026-01-01T00:00:00Z","summary":"hi","isPinned":false},"content":"# hi"}"""));
            }
            if (req.Method == HttpMethod.Put)
            {
                return Task.FromResult(JsonResponse("""{"workspaceId":5,"fileName":"notes.md","changeKind":"Created","sizeBytes":5}"""));
            }
            return Task.FromResult(JsonResponse("""{"workspaceId":5,"fileName":"notes.md","deleted":true}"""));
        });

        var cmd = new MemoryCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            _ => null,
            () => "test-key",
            null,
            null);

        var outLines = new List<string>();
        var errLines = new List<string>();

        var listOpts = MemoryCommand.ParseOptions(["list", "--workspace", "5", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e1);
        Assert.Null(e1);
        Assert.Equal(0, await cmd.ExecuteAsync(listOpts!, outLines.Add, errLines.Add, CancellationToken.None));

        var showShared = MemoryCommand.ParseOptions(["show", "--scope", "shared", "AGENTS.md", "--workspace", "5", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e2);
        Assert.Null(e2);
        Assert.Equal(0, await cmd.ExecuteAsync(showShared!, outLines.Add, errLines.Add, CancellationToken.None));

        var setLocal = MemoryCommand.ParseOptions(["set", "notes.md", "--body", "hello", "--workspace", "5", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e3);
        Assert.Null(e3);
        Assert.Equal(0, await cmd.ExecuteAsync(setLocal!, outLines.Add, errLines.Add, CancellationToken.None));

        var delLocal = MemoryCommand.ParseOptions(["delete", "notes.md", "--workspace", "5", "--confirm", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e4);
        Assert.Null(e4);
        Assert.Equal(0, await cmd.ExecuteAsync(delLocal!, outLines.Add, errLines.Add, CancellationToken.None));

        // Shared scope rejects set/delete client-side
        Assert.Null(MemoryCommand.ParseOptions(["set", "AGENTS.md", "--scope", "shared", "--body", "x", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out _));
        Assert.Null(MemoryCommand.ParseOptions(["delete", "AGENTS.md", "--scope", "shared", "--confirm", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out _));

        Assert.Contains(requests, r => r.Method == HttpMethod.Get && r.Path == "/api/v1/workspaces/5/memory");
        Assert.Contains(requests, r => r.Method == HttpMethod.Get && r.Path == "/api/v1/workspaces/5/memory/shared/AGENTS.md");
        Assert.Contains(requests, r => r.Method == HttpMethod.Put && r.Path == "/api/v1/workspaces/5/memory/local/notes.md");
        Assert.Contains(requests, r => r.Method == HttpMethod.Delete && r.Path == "/api/v1/workspaces/5/memory/local/notes.md");
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
