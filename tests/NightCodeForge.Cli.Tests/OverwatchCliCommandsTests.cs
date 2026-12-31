using System.Net;
using System.Text;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;
using Xunit;

namespace NightCodeForge.Cli.Tests;

public sealed class OverwatchCliCommandsTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            return responder(request);
        }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public void ConfigSandboxEnvSet_RejectsRawSecretArgsAndInvalidCombinations()
    {
        Assert.Null(ConfigCommand.ParseOptions(["sandbox", "env-set", "API_TOKEN=rawvalue", "--secret", "--value-env", "HOST_VAR"], out var err1));
        Assert.Contains("Refusing KEY=VALUE", err1);

        Assert.Null(ConfigCommand.ParseOptions(["sandbox", "env-set", "API_TOKEN", "--secret"], out var err2));
        Assert.Contains("exactly one value source", err2);

        Assert.Null(ConfigCommand.ParseOptions(["sandbox", "env-set", "API_TOKEN", "--secret", "--value-env", "A", "--stdin"], out var err3));
        Assert.Contains("exactly one value source", err3);
    }

    [Fact]
    public async Task ConfigSandboxEnvSet_RefusesSecretOverNonLoopbackHttp()
    {
        var handler = new FakeHandler(_ => JsonResponse("""{"succeeded":true,"target":"TOK","workspaceId":null,"message":"ok"}"""));
        var cmd = new ConfigCommand(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler),
            name => name switch
            {
                "HOST_TOK" => "secret-value",
                "NCF_API_KEY" => "test-key",
                _ => null
            },
            () => null,
            null,
            null);

        var opts = ConfigCommand.ParseOptions(
            ["sandbox", "env-set", "TOK", "--secret", "--value-env", "HOST_TOK", "--url", "http://10.0.0.5:5000", "--allow-insecure-http"],
            out var parseErr);
        Assert.Null(parseErr);
        Assert.NotNull(opts);

        var errors = new List<string>();
        var exit = await cmd.ExecuteAsync(opts!, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exit);
        Assert.Empty(handler.Requests);
        Assert.Contains(errors, e => e.Contains("non-loopback plaintext http://", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ConfigProfileSet_ValidatesCatalogAndRespectsSkipFlag()
    {
        var handler = new FakeHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/llm/models" => JsonResponse("""{"providerType":"Ollama","search":null,"totalCount":1,"models":[{"modelId":"qwen3:32b","displayName":"Qwen 3","providerType":"Ollama","group":"Other","contextWindowTokens":32768,"sizeBytes":null,"supportsVision":false,"supportsReasoning":true,"supportsTools":true,"isAgentCompatible":true,"promptCostPerMillion":null,"completionCostPerMillion":null,"cachedInputCostPerMillion":null}]}"""),
            "/api/v1/settings/profiles" when req.Method == HttpMethod.Get => JsonResponse("""{"section":"profiles","settings":{"hasWorkspaceOverrides":false,"profiles":[]}}"""),
            "/api/v1/settings/profiles" when req.Method == HttpMethod.Patch => JsonResponse("""{"section":"profiles","settings":{"hasWorkspaceOverrides":false,"profiles":[{"id":"implementation","modelName":"custom:offline"}]}}"""),
            _ => JsonResponse("""{"error":"not found","code":"NOT_FOUND"}""", HttpStatusCode.NotFound)
        });

        var cmd = new ConfigCommand(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler),
            name => name == "NCF_API_KEY" ? "test-key" : null,
            () => null,
            null,
            null);

        // Rejects unknown model when catalog check enabled
        var missingModelOpts = ConfigCommand.ParseOptions(
            ["profile", "set", "--role", "implementation", "--model", "custom:offline", "--url", "http://127.0.0.1:5000", "--json"],
            out var err1);
        Assert.Null(err1);
        var exit1 = await cmd.ExecuteAsync(missingModelOpts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exit1);

        // Succeeds with --skip-catalog-check
        var skipOpts = ConfigCommand.ParseOptions(
            ["profile", "set", "--role", "implementation", "--model", "custom:offline", "--skip-catalog-check", "--url", "http://127.0.0.1:5000", "--json"],
            out var err2);
        Assert.Null(err2);
        var exit2 = await cmd.ExecuteAsync(skipOpts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exit2);
    }

    [Fact]
    public async Task OverwatchCommands_QueueLlmEgressWorkflowMetricsLogsAndWatchNdjson()
    {
        var handler = new FakeHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/queue" => JsonResponse("""{"capturedAtUtc":"2026-12-31T12:00:00Z","urgent":[],"codeReview":[],"implementation":[],"taskReview":[],"legacy":[],"utility":[],"processing":[],"failed":[]}"""),
            "/api/v1/llm/status" => JsonResponse("""{"isConnected":true,"providerType":"Ollama","endpoint":"http://localhost:11434","version":"0.6","isRouterProxy":false,"residentModels":[],"nodes":[],"diagnosticWarning":null}"""),
            "/api/v1/egress/blocked" => JsonResponse("""{"egressEnabled":false,"profile":"Unrestricted","workspaceId":null,"taskId":null,"tail":50,"entries":[]}"""),
            "/api/v1/workflows" => JsonResponse("""{"workspaceId":null,"workflows":[]}"""),
            "/api/v1/metrics/summary" => JsonResponse("""{"workspaceId":null,"days":7,"windowStartUtc":"2026-12-24T12:00:00Z","windowEndUtc":"2026-12-31T12:00:00Z","totalTasksInWindow":0,"taskCountsByOutcome":{},"promptTokens":0,"cachedInputTokens":0,"completionTokens":0,"costsByCurrency":[],"stageFailures":[],"retryHotspots":[]}"""),
            "/api/v1/logs" => JsonResponse("""{"source":"hangfire","level":null,"tail":100,"logFileName":null,"totalMatchedCount":0,"entries":[]}"""),
            "/api/v1/tasks/7/friction" => JsonResponse("""{"taskId":7,"workspaceId":1,"taskTitle":"T7","transcriptCount":0,"totalBashErrors":0,"totalEditFailures":0,"totalToolErrors":0,"totalCompilerErrors":0,"totalTestFailures":0,"totalRepeatedLoops":0,"totalMalformedOrTruncatedToolCalls":0,"totalCompactionEvents":0,"topFrictionCategories":[],"affectedStages":[],"transcripts":[]}"""),
            "/api/v1/events/stream" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(": keepalive\n\nevent: egress_blocked\ndata: {\"eventType\":\"egress_blocked\",\"summary\":\"blocked host\"}\n\n", Encoding.UTF8, "text/event-stream")
            },
            _ => JsonResponse("""{"error":"not found","code":"NOT_FOUND"}""", HttpStatusCode.NotFound)
        });

        Func<string, string?> env = name => name == "NCF_API_KEY" ? "test-key" : null;
        Func<ResolvedControlPlaneTarget, ControlPlaneConnectionOptions, ControlPlaneApiClient> factory =
            (t, c) => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, handler, c.ActorHeader);

        var outLines = new List<string>();
        var qOpts = QueueCommand.ParseOptions(["list", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new QueueCommand(factory, env, () => null, null, null).ExecuteAsync(qOpts, outLines.Add, _ => { }, CancellationToken.None));

        var lOpts = LlmCommand.ParseOptions(["status", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new LlmCommand(factory, env, () => null, null, null).ExecuteAsync(lOpts, outLines.Add, _ => { }, CancellationToken.None));

        var eOpts = EgressCommand.ParseOptions(["blocked", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new EgressCommand(factory, env, () => null, null, null).ExecuteAsync(eOpts, outLines.Add, _ => { }, CancellationToken.None));

        var wOpts = WorkflowCommand.ParseOptions(["list", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new WorkflowCommand(factory, env, () => null, null, null).ExecuteAsync(wOpts, outLines.Add, _ => { }, CancellationToken.None));

        var mOpts = MetricsCommand.ParseOptions(["--days", "7", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new MetricsCommand(factory, env, () => null, null, null).ExecuteAsync(mOpts, outLines.Add, _ => { }, CancellationToken.None));

        Assert.Null(LogsCommand.ParseOptions(["--source", "../etc/passwd"], out _));
        var logOpts = LogsCommand.ParseOptions(["--source", "hangfire", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new LogsCommand(factory, env, () => null, null, null).ExecuteAsync(logOpts, outLines.Add, _ => { }, CancellationToken.None));

        var fOpts = TaskCommand.ParseOptions(["friction", "7", "--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new TaskCommand(factory, env, () => null, null, null).ExecuteAsync(fOpts, outLines.Add, _ => { }, CancellationToken.None));

        var watchOut = new List<string>();
        var watchOpts = WatchCommand.ParseOptions(["--url", "http://127.0.0.1:5000", "--json"], out _)!;
        Assert.Equal(0, await new WatchCommand(factory, env, () => null, null, null).ExecuteAsync(watchOpts, watchOut.Add, _ => { }, CancellationToken.None));
        Assert.Single(watchOut);
        Assert.DoesNotContain("\n", watchOut[0]);
        Assert.Contains("\"eventType\":\"egress_blocked\"", watchOut[0]);
    }

    [Fact]
    public async Task ConfigProfileSet_WithDifficulty_UpdatesDifficultyOverridesWithoutOverwritingBaseModel()
    {
        string? capturedPatch = null;
        var handler = new FakeHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v1/settings/profiles" && req.Method == HttpMethod.Get)
            {
                return JsonResponse("""{"section":"profiles","settings":{"hasWorkspaceOverrides":false,"profiles":[{"id":"implementation","name":"Implementation","harnessId":"crucible","modelName":"base-model","thinkingEffort":"Medium","mode":"Full","securityTier":"Standard","allowNoTests":false,"routingTarget":"Auto","difficultyOverrides":{}}]}}""");
            }
            if (req.RequestUri!.AbsolutePath == "/api/v1/settings/profiles" && req.Method == HttpMethod.Patch)
            {
                capturedPatch = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonResponse("""{"section":"profiles","settings":{"hasWorkspaceOverrides":false,"profiles":[]}}""");
            }
            return JsonResponse("""{"error":"not found","code":"NOT_FOUND"}""", HttpStatusCode.NotFound);
        });

        var cmd = new ConfigCommand(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler),
            name => name == "NCF_API_KEY" ? "test-key" : null,
            () => null,
            null,
            null);

        var opts = ConfigCommand.ParseOptions(
            ["profile", "set", "--role", "implementation", "--difficulty", "Expert", "--model", "expert-model", "--thinking", "High", "--skip-catalog-check", "--url", "http://127.0.0.1:5000", "--json"],
            out var err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None));
        Assert.NotNull(capturedPatch);
        Assert.Contains("\"modelName\":\"base-model\"", capturedPatch);
        Assert.Contains("\"difficultyOverrides\":{\"Expert\"", capturedPatch);
        Assert.Contains("\"modelName\":\"expert-model\"", capturedPatch);
        Assert.DoesNotContain("stageDirectives", capturedPatch);
    }

    [Fact]
    public async Task ConfigSandboxEnv_EmptyWorkspaceSelector_ReturnsUsageErrorExit2()
    {
        var handler = new FakeHandler(_ => JsonResponse("""{"succeeded":true,"target":"FOO","workspaceId":null,"message":"ok"}"""));
        var cmd = new ConfigCommand(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler),
            name => name == "NCF_API_KEY" ? "test-key" : null,
            () => null,
            null,
            null);

        var opts = new ConfigCommandOptions
        {
            Subcommand = ConfigSubcommand.SandboxEnvUnset,
            SandboxKey = "FOO",
            WorkspaceSelector = "",
            Connection = { Url = "http://127.0.0.1:5000" }
        };

        var errors = new List<string>();
        var exit = await cmd.ExecuteAsync(opts, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exit);
        Assert.Empty(handler.Requests);
        Assert.Contains(errors, e => e.Contains("--workspace", StringComparison.OrdinalIgnoreCase));
    }
}
