using System.Net;
using System.Text;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneConfigCliTests : IDisposable
{
    private readonly string _tempDir;

    public ControlPlaneConfigCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-cli-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ConfigShowAndSet_ExecuteStrictlyOverHttp()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body)>();
        var handler = new RecordingHandler(async req =>
        {
            var body = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.Method, req.RequestUri!.PathAndQuery, body));
            return JsonResponse("""{"section":"optimization","workspaceId":null,"settings":{"guidedGrammarDecoding":true},"restartRequired":false}""");
        });

        var cmd = CreateCommand(handler, _ => null);

        var showOpts = ConfigCommand.ParseOptions(["show", "optimization", "--url", "http://127.0.0.1:5000", "--api-key-stdin", "--json"], out var showErr);
        Assert.Null(showErr);
        var outLines = new List<string>();
        var errLines = new List<string>();
        var exitShow = await cmd.ExecuteAsync(showOpts!, outLines.Add, errLines.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exitShow);

        var setOpts = ConfigCommand.ParseOptions(["set", "optimization", "guidedGrammarDecoding=false", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var setErr);
        Assert.Null(setErr);
        var exitSet = await cmd.ExecuteAsync(setOpts!, outLines.Add, errLines.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exitSet);

        Assert.Contains(requests, r => r.Method == HttpMethod.Get && r.Path == "/api/v1/settings/optimization");
        Assert.Contains(requests, r => r.Method == HttpMethod.Patch && r.Path == "/api/v1/settings/optimization" && r.Body.Contains("false"));
    }

    [Fact]
    public async Task ConfigExport_WritesNonSecretYamlManifest()
    {
        var handler = new RecordingHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/v1/workspaces")
            {
                return Task.FromResult(JsonResponse("""{"workspaces":[]}"""));
            }
            if (path.EndsWith("/llm"))
            {
                return Task.FromResult(JsonResponse("""{"section":"llm","settings":{"providerType":"OllamaRouter","endpoint":"http://localhost:11434","hasApiKey":true,"apiKey":"MUST-NOT-LEAK"}}"""));
            }
            return Task.FromResult(JsonResponse("""{"section":"other","settings":{}}"""));
        });

        var outFile = Path.Combine(_tempDir, "exported.yaml");
        var cmd = CreateCommand(handler, _ => null);
        var opts = ConfigCommand.ParseOptions(["export", "-o", outFile, "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);

        var exit = await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exit);
        var yaml = await File.ReadAllTextAsync(outFile);
        Assert.DoesNotContain("MUST-NOT-LEAK", yaml, StringComparison.Ordinal);
        Assert.Contains("providerType: OllamaRouter", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfigApply_DryRun_PrintsDiffWithoutCallingMutatingEndpoints()
    {
        var manifestPath = Path.Combine(_tempDir, "manifest.yaml");
        await File.WriteAllTextAsync(manifestPath, """
version: 1
settings:
  optimization:
    jitModelPreload: false
workspaces:
  - name: new-repo
    path: C:\repos\new-repo
""");

        var requests = new List<(HttpMethod Method, string Path)>();
        var handler = new RecordingHandler(req =>
        {
            requests.Add((req.Method, req.RequestUri!.PathAndQuery));
            if (req.RequestUri!.PathAndQuery == "/api/v1/settings/optimization")
            {
                return Task.FromResult(JsonResponse("""{"section":"optimization","settings":{"jitModelPreload":true}}"""));
            }
            return Task.FromResult(JsonResponse("""{"workspaces":[]}"""));
        });

        var cmd = CreateCommand(handler, _ => null);
        var opts = ConfigCommand.ParseOptions(["apply", "-f", manifestPath, "--dry-run", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);

        var outLines = new List<string>();
        var exit = await cmd.ExecuteAsync(opts!, outLines.Add, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exit);
        Assert.All(requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Contains(outLines, l => l.Contains("update-settings", StringComparison.Ordinal));
        Assert.Contains(outLines, l => l.Contains("add-workspace", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigApply_MissingEnvVarSecret_ExitsWithCode2()
    {
        var manifestPath = Path.Combine(_tempDir, "secret.yaml");
        await File.WriteAllTextAsync(manifestPath, """
version: 1
settings:
  llm:
    apiKey: ${MISSING_LLM_KEY}
""");

        var handler = new RecordingHandler(_ => Task.FromResult(JsonResponse("{}")));
        var cmd = CreateCommand(handler, _ => null);
        var opts = ConfigCommand.ParseOptions(["apply", "-f", manifestPath, "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);

        var errors = new List<string>();
        var exit = await cmd.ExecuteAsync(opts!, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exit);
        Assert.Contains(errors, e => e.Contains("MISSING_LLM_KEY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigApply_RefusesResolvedSecretOverNonLoopbackHttp_EvenWithAllowInsecureHttp()
    {
        var manifestPath = Path.Combine(_tempDir, "secret-remote.yaml");
        await File.WriteAllTextAsync(manifestPath, """
version: 1
settings:
  llm:
    apiKey: ${REMOTE_LLM_KEY}
""");

        var called = false;
        var handler = new RecordingHandler(_ =>
        {
            called = true;
            return Task.FromResult(JsonResponse("{}"));
        });

        var cmd = CreateCommand(handler, key => key == "REMOTE_LLM_KEY" ? "sk-REALKEY-999" : null);
        var opts = ConfigCommand.ParseOptions(
            ["apply", "-f", manifestPath, "--url", "http://192.168.1.50:5000", "--allow-insecure-http", "--api-key-stdin"],
            out var err);
        Assert.Null(err);

        var errors = new List<string>();
        var exit = await cmd.ExecuteAsync(opts!, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exit);
        Assert.False(called);
        Assert.Contains(errors, e => e.Contains("non-loopback plaintext HTTP", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ConfigExportAndApply_RoundTripsWorkspaceSandboxEnvVarsLosslessly()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body)>();
        var handler = new RecordingHandler(async req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            var body = req.Content != null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.Method, path, body));

            if (path == "/api/v1/workspaces")
            {
                return JsonResponse("""{"workspaces":[{"id":1,"name":"alpha","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/alpha","defaultBaseBranch":"main","executionMode":"BareHost","defaultWorkflowId":null,"statusCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0}]}""");
            }
            if (path == "/api/v1/workspaces/1" && req.Method == HttpMethod.Patch)
            {
                return JsonResponse("""{"id":1,"uid":"00000000-0000-0000-0000-000000000001","name":"alpha","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/alpha","defaultBaseBranch":"main","executionMode":"BareHost","containerImage":null,"containerName":null,"ext4MirrorPath":null,"wslDistribution":null,"buildTimeoutSeconds":180,"testTimeoutSeconds":180,"defaultWorkflowId":null,"globalSkillsInjectionMode":"Inherit","gitHub":{"enabled":false,"repositoryOwner":null,"repositoryName":null,"issueTriageEnabled":false,"pullRequestDeliveryEnabled":false,"taskMirroringEnabled":false,"pollingIntervalMinutes":5},"statusCounts":{},"internalCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0,"createdAt":"2026-01-01T00:00:00Z"}""");
            }
            if (path == "/api/v1/workspaces/1/settings/sandbox" && req.Method == HttpMethod.Get)
            {
                return JsonResponse("""{"section":"sandbox","workspaceId":1,"settings":{"workspaceId":1,"isKeyringAvailable":true,"globalEnvVars":[{"id":1,"name":"GLOBAL_VAR","isSecret":false,"value":"g","isSecretSet":false}],"workspaceEnvVars":[{"id":2,"name":"WS_ONLY","isSecret":false,"value":"w","isSecretSet":false,"description":"ws var"}],"referenceMounts":[]}}""");
            }
            if (path == "/api/v1/workspaces/1/settings/profiles" && req.Method == HttpMethod.Get)
            {
                return JsonResponse("""{"section":"profiles","workspaceId":1,"settings":{"hasWorkspaceOverrides":false,"profiles":[]}}""");
            }
            if (path == "/api/v1/workspaces/1/settings/security" && req.Method == HttpMethod.Get)
            {
                return JsonResponse("""{"section":"security","workspaceId":1,"settings":{"hasOverride":false,"sast":{},"guardrail":{}}}""");
            }
            return JsonResponse("""{"section":"generic","settings":{}}""");
        });

        var manifestPath = Path.Combine(_tempDir, "roundtrip.yaml");
        var cmd = CreateCommand(handler, _ => null);

        var exportOpts = ConfigCommand.ParseOptions(["export", "-o", manifestPath, "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e1);
        Assert.Null(e1);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(exportOpts!, _ => { }, _ => { }, CancellationToken.None));

        var yaml = await File.ReadAllTextAsync(manifestPath);
        Assert.Contains("WS_ONLY", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("GLOBAL_VAR", yaml, StringComparison.Ordinal);

        var applyOpts = ConfigCommand.ParseOptions(["apply", "-f", manifestPath, "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var e2);
        Assert.Null(e2);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(applyOpts!, _ => { }, _ => { }, CancellationToken.None));

        Assert.Contains(requests, r =>
            r.Method == HttpMethod.Patch &&
            r.Path == "/api/v1/workspaces/1/settings/sandbox" &&
            r.Body.Contains("\"envVars\"", StringComparison.Ordinal) &&
            r.Body.Contains("WS_ONLY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfigApply_FailsFast_WhenCurrentSettingsGetFails()
    {
        var manifestPath = Path.Combine(_tempDir, "failfast.yaml");
        await File.WriteAllTextAsync(manifestPath, """
version: 1
settings:
  optimization:
    jitModelPreload: false
""");

        var handler = new RecordingHandler(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.PathAndQuery == "/api/v1/settings/optimization")
            {
                return Task.FromResult(JsonResponse("""{"error":"forbidden","code":"FORBIDDEN"}""", HttpStatusCode.Forbidden));
            }
            return Task.FromResult(JsonResponse("""{"workspaces":[]}"""));
        });

        var cmd = CreateCommand(handler, _ => null);
        var opts = ConfigCommand.ParseOptions(["apply", "-f", manifestPath, "--dry-run", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);

        var errors = new List<string>();
        var exit = await cmd.ExecuteAsync(opts!, _ => { }, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.RuntimeError, exit);
        Assert.Contains(errors, e => e.Contains("optimization", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ConfigApply_TypedYamlBooleansAndNumbers_ZeroDiffDryRun_AndNativeJsonPatchBody()
    {
        var manifestPath = Path.Combine(_tempDir, "typed.yaml");
        await File.WriteAllTextAsync(manifestPath, """
version: 1
settings:
  optimization:
    jitModelPreload: true
    guidedGrammarDecoding: false
  web-search:
    defaultMaxResults: 7
  sandbox:
    envVars:
      - name: MY_SECRET
        isSecret: true
        value: ${TYPED_SECRET}
      - name: QUOTED_NUM
        isSecret: false
        value: "12345"
""");

        var patchedBodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var handler = new RecordingHandler(async req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (req.Method == HttpMethod.Patch && req.Content != null)
            {
                patchedBodies[path] = await req.Content.ReadAsStringAsync();
            }

            if (path == "/api/v1/settings/optimization")
            {
                return JsonResponse("""{"section":"optimization","settings":{"jitModelPreload":true,"guidedGrammarDecoding":false}}""");
            }
            if (path == "/api/v1/settings/web-search")
            {
                return JsonResponse("""{"section":"web-search","settings":{"defaultMaxResults":7}}""");
            }
            if (path == "/api/v1/settings/sandbox")
            {
                return JsonResponse("""{"section":"sandbox","settings":{"envVars":[{"name":"MY_SECRET","isSecret":true,"value":"${TYPED_SECRET}"},{"name":"QUOTED_NUM","isSecret":false,"value":"12345"}]}}""");
            }
            return JsonResponse("""{"workspaces":[]}""");
        });

        var cmd = CreateCommand(handler, key => key == "TYPED_SECRET" ? "000123" : null);

        // (a) Zero-diff dry-run when YAML booleans/numbers match server JSON booleans/numbers
        var dryOpts = ConfigCommand.ParseOptions(["apply", "-f", manifestPath, "--dry-run", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var dryErr);
        Assert.Null(dryErr);
        var dryLines = new List<string>();
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(dryOpts!, dryLines.Add, _ => { }, CancellationToken.None));
        Assert.Contains(dryLines, l => l.Contains("no changes detected", StringComparison.OrdinalIgnoreCase));

        // (b) Real PATCH emits native JSON booleans/numbers, while quoted strings & resolved secret remain strings
        var applyOpts = ConfigCommand.ParseOptions(["apply", "-f", manifestPath, "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var applyErr);
        Assert.Null(applyErr);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(applyOpts!, _ => { }, _ => { }, CancellationToken.None));

        using var optDoc = System.Text.Json.JsonDocument.Parse(patchedBodies["/api/v1/settings/optimization"]);
        Assert.Equal(System.Text.Json.JsonValueKind.True, optDoc.RootElement.GetProperty("jitModelPreload").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.False, optDoc.RootElement.GetProperty("guidedGrammarDecoding").ValueKind);

        using var wsDoc = System.Text.Json.JsonDocument.Parse(patchedBodies["/api/v1/settings/web-search"]);
        Assert.Equal(System.Text.Json.JsonValueKind.Number, wsDoc.RootElement.GetProperty("defaultMaxResults").ValueKind);
        Assert.Equal(7, wsDoc.RootElement.GetProperty("defaultMaxResults").GetInt32());

        using var sbDoc = System.Text.Json.JsonDocument.Parse(patchedBodies["/api/v1/settings/sandbox"]);
        var envVars = sbDoc.RootElement.GetProperty("envVars");
        Assert.Equal(System.Text.Json.JsonValueKind.True, envVars[0].GetProperty("isSecret").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.String, envVars[0].GetProperty("value").ValueKind);
        Assert.Equal("000123", envVars[0].GetProperty("value").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.False, envVars[1].GetProperty("isSecret").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.String, envVars[1].GetProperty("value").ValueKind);
        Assert.Equal("12345", envVars[1].GetProperty("value").GetString());
    }

    [Fact]
    public async Task ConfigExport_WithJsonFlag_EmitsStructuredJson()
    {
        var handler = new RecordingHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/v1/workspaces")
            {
                return Task.FromResult(JsonResponse("""{"workspaces":[]}"""));
            }
            return Task.FromResult(JsonResponse("""{"section":"other","settings":{}}"""));
        });

        var outFile = Path.Combine(_tempDir, "exported-json.yaml");
        var cmd = CreateCommand(handler, _ => null);
        var opts = ConfigCommand.ParseOptions(["export", "-o", outFile, "--url", "http://127.0.0.1:5000", "--api-key-stdin", "--json"], out var err);
        Assert.Null(err);

        var outLines = new List<string>();
        var exit = await cmd.ExecuteAsync(opts!, outLines.Add, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exit);
        Assert.Single(outLines);

        using var doc = System.Text.Json.JsonDocument.Parse(outLines[0]);
        Assert.True(doc.RootElement.GetProperty("exported").GetBoolean());
        Assert.Equal(Path.GetFullPath(outFile), doc.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void ComputeDiff_RedactsNestedApiKeyAndSecretEnvVarValues()
    {
        var manifest = new ConfigManifest
        {
            Settings = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase)
            {
                ["llm"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["openAiCompatible"] = new Dictionary<object, object>
                    {
                        ["endpoint"] = "https://api.example.com",
                        ["apiKey"] = "sk-super-secret-new"
                    }
                },
                ["sandbox"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["envVars"] = new List<object>
                    {
                        new Dictionary<object, object>
                        {
                            ["key"] = "SECRET_TOKEN",
                            ["isSecret"] = true,
                            ["value"] = "top-secret-val"
                        },
                        new Dictionary<object, object>
                        {
                            ["key"] = "PUBLIC_FLAG",
                            ["isSecret"] = false,
                            ["value"] = "visible-val"
                        }
                    }
                }
            }
        };

        using var llmDoc = System.Text.Json.JsonDocument.Parse("""{"openAiCompatible":{"endpoint":"https://old.example.com","apiKey":"sk-old-secret"}}""");
        using var sandboxDoc = System.Text.Json.JsonDocument.Parse("""{"envVars":[{"key":"SECRET_TOKEN","isSecret":true,"value":"old-secret-val"},{"key":"PUBLIC_FLAG","isSecret":false,"value":"old-visible"}]}""");

        var currentGlobal = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["llm"] = llmDoc.RootElement.Clone(),
            ["sandbox"] = sandboxDoc.RootElement.Clone()
        };

        var diff = ConfigManifestProcessor.ComputeDiff(manifest, currentGlobal, [], containsResolvedSecrets: true);
        var joined = string.Join("\n", diff.Select(d => d.Detail));

        Assert.DoesNotContain("sk-super-secret-new", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-old-secret", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("top-secret-val", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("old-secret-val", joined, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", joined, StringComparison.Ordinal);
        Assert.Contains("visible-val", joined, StringComparison.Ordinal);
    }

    private static ConfigCommand CreateCommand(HttpMessageHandler handler, Func<string, string?> getEnv) =>
        new(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            getEnv,
            () => "test-api-key",
            null,
            null);

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
