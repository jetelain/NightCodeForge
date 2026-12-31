using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneCliTests : IDisposable
{
    private readonly string _tempDir;

    public ControlPlaneCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-cli-cp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of test temp folder.
            }
        }
    }

    [Theory]
    [InlineData("--api-key", "secret123")]
    [InlineData("--api-key=secret123")]
    public void SharedOptions_RejectRawApiKeyArgument(params string[] args)
    {
        var parsed = StatusCommand.ParseOptions(args, out var error);
        Assert.Null(parsed);
        Assert.NotNull(error);
        Assert.Contains("--api-key", error);
        Assert.Contains("NCF_API_KEY", error);
    }

    [Fact]
    public void CredentialResolver_Precedence_FileOverStdinOverEnvOverDefaultKey()
    {
        var keyFile = Path.Combine(_tempDir, "key.txt");
        File.WriteAllText(keyFile, "from-file\n");

        var optsFile = new ControlPlaneConnectionOptions
        {
            Url = "http://127.0.0.1:5270",
            ApiKeyFile = keyFile
        };
        var resFile = ControlPlaneCredentialResolver.Resolve(
            optsFile,
            _ => "from-env",
            () => "from-stdin",
            _ => "from-default");
        Assert.True(resFile.Success);
        Assert.Equal("from-file", resFile.ApiKey);
        Assert.Equal("api-key-file", resFile.CredentialSource);

        var optsStdin = new ControlPlaneConnectionOptions
        {
            Url = "http://127.0.0.1:5270",
            ApiKeyStdin = true
        };
        var resStdin = ControlPlaneCredentialResolver.Resolve(
            optsStdin,
            _ => "from-env",
            () => "from-stdin\r\n",
            _ => "from-default");
        Assert.True(resStdin.Success);
        Assert.Equal("from-stdin", resStdin.ApiKey);
        Assert.Equal("api-key-stdin", resStdin.CredentialSource);

        var optsEnv = new ControlPlaneConnectionOptions { Url = "http://127.0.0.1:5270" };
        var resEnv = ControlPlaneCredentialResolver.Resolve(
            optsEnv,
            key => key == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "from-env" : null,
            () => null,
            _ => "from-default");
        Assert.True(resEnv.Success);
        Assert.Equal("from-env", resEnv.ApiKey);
        Assert.Equal(ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable, resEnv.CredentialSource);

        var optsDefault = new ControlPlaneConnectionOptions
        {
            Url = "http://127.0.0.1:5270",
            InstallDir = _tempDir
        };
        var resDefault = ControlPlaneCredentialResolver.Resolve(
            optsDefault,
            _ => null,
            () => null,
            _ => "from-default");
        Assert.True(resDefault.Success);
        Assert.Equal("from-default", resDefault.ApiKey);
        Assert.Equal(ControlPlaneCredentialResolver.DefaultKeyFileName, resDefault.CredentialSource);
    }

    [Fact]
    public void CredentialResolver_NonLoopback_RefusesDefaultKeyAndRequiresHttpsUnlessFlagged()
    {
        var insecure = new ControlPlaneConnectionOptions { Url = "http://remote.example.com:5270" };
        var insecureResult = ControlPlaneCredentialResolver.Resolve(
            insecure,
            key => key == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "remote-key" : null,
            () => null,
            _ => "local-default-should-not-be-used");
        Assert.False(insecureResult.Success);
        Assert.Equal(ControlPlaneExitCodes.UsageError, insecureResult.ExitCode);
        Assert.Contains("https://", insecureResult.ErrorMessage);

        var allowedInsecure = new ControlPlaneConnectionOptions
        {
            Url = "http://remote.example.com:5270",
            AllowInsecureHttp = true
        };
        var allowedResult = ControlPlaneCredentialResolver.Resolve(
            allowedInsecure,
            key => key == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "remote-key" : null,
            () => null,
            _ => "local-default");
        Assert.True(allowedResult.Success);
        Assert.Equal("remote-key", allowedResult.ApiKey);

        bool defaultKeyRead = false;
        var httpsNoKey = new ControlPlaneConnectionOptions { Url = "https://remote.example.com:5270" };
        var noKeyResult = ControlPlaneCredentialResolver.Resolve(
            httpsNoKey,
            _ => null,
            () => null,
            _ =>
            {
                defaultKeyRead = true;
                return "local-default";
            });
        Assert.False(noKeyResult.Success);
        Assert.False(defaultKeyRead);
        Assert.Equal(ControlPlaneExitCodes.UsageError, noKeyResult.ExitCode);
        Assert.Contains("default-key.dat", noKeyResult.ErrorMessage);
    }

    [Fact]
    public void CredentialResolver_ExplicitInstallDirMissingDefaultKey_DoesNotFallBackToAnotherInstall()
    {
        var isolatedInstallDir = Path.Combine(_tempDir, "isolated-install");
        Directory.CreateDirectory(Path.Combine(isolatedInstallDir, "config"));

        // Exercise the real ReadDefaultKeyFromInstallDir path (readDefaultKey: null) with no env var key.
        var opts = new ControlPlaneConnectionOptions
        {
            Url = "http://127.0.0.1:5270",
            InstallDir = isolatedInstallDir
        };
        var result = ControlPlaneCredentialResolver.Resolve(
            opts,
            _ => null,
            () => null,
            readDefaultKey: null,
            currentDirectory: isolatedInstallDir);

        Assert.False(result.Success);
        Assert.Equal(ControlPlaneExitCodes.RuntimeError, result.ExitCode);
        Assert.Contains("default-key.dat", result.ErrorMessage);
    }

    [Fact]
    public void TaskCommand_ParseOptions_SupportsAllSubcommandsAndConversationAlias()
    {
        var listOpts = TaskCommand.ParseOptions(
            ["list", "--workspace", "my-repo", "--status", "Open,Failed", "--stage", "implement", "--waiting", "--search", "auth", "--kind", "Epic", "--limit", "10", "--json"],
            out var err);
        Assert.Null(err);
        Assert.NotNull(listOpts);
        Assert.Equal(TaskSubcommand.List, listOpts.Subcommand);
        Assert.Equal("my-repo", listOpts.WorkspaceSelector);
        Assert.Equal(["Open,Failed"], listOpts.Statuses);
        Assert.Equal("implement", listOpts.StageId);
        Assert.True(listOpts.WaitingOnly);
        Assert.Equal("auth", listOpts.Search);
        Assert.Equal("Epic", listOpts.Kind);
        Assert.Equal(10, listOpts.Limit);
        Assert.True(listOpts.Connection.Json);

        var aliasOpts = TaskCommand.ParseOptions(["conversation", "42", "--stage", "review", "--tail", "5"], out err);
        Assert.Null(err);
        Assert.NotNull(aliasOpts);
        Assert.Equal(TaskSubcommand.Conversations, aliasOpts.Subcommand);
        Assert.Equal(42, aliasOpts.TaskId);
        Assert.Equal("review", aliasOpts.StageId);
        Assert.Equal(5, aliasOpts.Tail);

        var diffOpts = TaskCommand.ParseOptions(["diff", "99", "--stat"], out err);
        Assert.Null(err);
        Assert.NotNull(diffOpts);
        Assert.Equal(TaskSubcommand.Diff, diffOpts.Subcommand);
        Assert.Equal(99, diffOpts.TaskId);
        Assert.True(diffOpts.StatOnly);

        var logsOpts = TaskCommand.ParseOptions(["logs", "7", "--level", "Warning", "--tail", "25", "--include-stage-output"], out err);
        Assert.Null(err);
        Assert.NotNull(logsOpts);
        Assert.True(logsOpts.IncludeStageOutput);
        Assert.Equal("Warning", logsOpts.Level);
        Assert.Equal(25, logsOpts.Tail);
    }

    [Fact]
    public async Task WorkspaceResolver_MatchesGitRepoRootViaApi_AndFailsOnAmbiguousNameWithExit2()
    {
        var repoRoot = Path.Combine(_tempDir, "my-repo");
        var subDir = Path.Combine(repoRoot, "src", "app");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));
        Directory.CreateDirectory(subDir);

        var payload = JsonSerializer.Serialize(new WorkspacesResponseDto(
        [
            new WorkspaceSummaryDto(1, "Alpha", null, null, repoRoot, "main", "Host", null, new Dictionary<string, int>(), 0, 0, 0),
            new WorkspaceSummaryDto(2, "Dup", null, null, Path.Combine(_tempDir, "dup-a"), "main", "Host", null, new Dictionary<string, int>(), 0, 0, 0),
            new WorkspaceSummaryDto(3, "Dup", null, null, Path.Combine(_tempDir, "dup-b"), "main", "Host", null, new Dictionary<string, int>(), 0, 0, 0)
        ]), ControlPlaneJsonContext.Default.WorkspacesResponseDto);

        using var handler = new StubHttpMessageHandler(_ => JsonResponse(HttpStatusCode.OK, payload));
        using var client = new ControlPlaneApiClient("http://127.0.0.1:5270", "test-key", handler);

        var matched = await ControlPlaneWorkspaceResolver.ResolveAsync(client, null, subDir, CancellationToken.None);
        Assert.True(matched.Success);
        Assert.Equal(1, matched.WorkspaceId);
        Assert.Equal("Alpha", matched.WorkspaceName);

        var ambiguous = await ControlPlaneWorkspaceResolver.ResolveAsync(client, "Dup", _tempDir, CancellationToken.None);
        Assert.False(ambiguous.Success);
        Assert.Equal(ControlPlaneExitCodes.UsageError, ambiguous.ExitCode);
        Assert.Equal("AMBIGUOUS_WORKSPACE_NAME", ambiguous.ErrorCode);
        Assert.Contains("#2", ambiguous.ErrorMessage);
        Assert.Contains("#3", ambiguous.ErrorMessage);

        var missing = await ControlPlaneWorkspaceResolver.ResolveAsync(client, null, _tempDir, CancellationToken.None);
        Assert.False(missing.Success);
        Assert.Equal(ControlPlaneExitCodes.UsageError, missing.ExitCode);
    }

    [Fact]
    public async Task StatusCommand_JsonOutputAndExitCodes()
    {
        var statusDto = new StatusResponseDto(
            Version: "1.2.3",
            ListeningUrl: "http://127.0.0.1:5270",
            OwnershipState: "Standby",
            OperationsPaused: true,
            AirGappedMode: false,
            ActiveWorkerCount: 2,
            HangfireAvailable: true,
            Queues: [new QueueTierDto("llm-urgent", 1, 0, 0)],
            StatusCounts: new Dictionary<string, int> { ["Open"] = 3 },
            InternalCounts: new Dictionary<string, int> { ["Draft"] = 1 },
            InFlightCount: 1,
            WaitingForHumanCount: 0,
            InFlightTasks: [],
            FailedTasks: [],
            WaitingForHumanTasks: []);
        var json = JsonSerializer.Serialize(statusDto, ControlPlaneJsonContext.Default.StatusResponseDto);

        using var handler = new StubHttpMessageHandler(req =>
        {
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("env-key", req.Headers.Authorization?.Parameter);
            return JsonResponse(HttpStatusCode.OK, json);
        });

        var cmd = new StatusCommand(
            target => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler),
            key => key == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "env-key" : null,
            () => null,
            null,
            _tempDir);

        var stdout = new List<string>();
        var stderr = new List<string>();
        var opts = StatusCommand.ParseOptions(["--url", "http://127.0.0.1:5270", "--json"], out _)!;
        var exitCode = await cmd.ExecuteAsync(opts, stdout.Add, stderr.Add, CancellationToken.None);

        Assert.Equal(ControlPlaneExitCodes.Success, exitCode);
        Assert.Empty(stderr);
        using var parsed = JsonDocument.Parse(string.Join("\n", stdout));
        Assert.Equal("Standby", parsed.RootElement.GetProperty("ownershipState").GetString());
        Assert.True(parsed.RootElement.GetProperty("operationsPaused").GetBoolean());
    }

    [Fact]
    public async Task DoctorCommand_ReturnsExitCode0WhenHealthy_And3WhenUnhealthy()
    {
        var healthyJson = JsonSerializer.Serialize(new DoctorResponseDto(
            "SystemNightwatch", null, null, true,
            [new DoctorCheckDto("Git", "version", "Passed", "ok", null, null)]),
            ControlPlaneJsonContext.Default.DoctorResponseDto);
        var unhealthyJson = JsonSerializer.Serialize(new DoctorResponseDto(
            "SystemNightwatch", null, null, false,
            [new DoctorCheckDto("Docker", "daemon", "Failed", "down", "err", "Start Docker")]),
            ControlPlaneJsonContext.Default.DoctorResponseDto);

        using var healthyHandler = new StubHttpMessageHandler(_ => JsonResponse(HttpStatusCode.OK, healthyJson));
        var healthyCmd = new DoctorCommand(
            t => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, healthyHandler),
            k => k == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "k" : null,
            () => null,
            null,
            _tempDir);

        var healthyExit = await healthyCmd.ExecuteAsync(
            DoctorCommand.ParseOptions(["--url", "http://127.0.0.1:5270"], out _)!,
            _ => { },
            _ => { },
            CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, healthyExit);

        using var unhealthyHandler = new StubHttpMessageHandler(_ => JsonResponse(HttpStatusCode.OK, unhealthyJson));
        var unhealthyCmd = new DoctorCommand(
            t => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, unhealthyHandler),
            k => k == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "k" : null,
            () => null,
            null,
            _tempDir);

        var unhealthyExit = await unhealthyCmd.ExecuteAsync(
            DoctorCommand.ParseOptions(["--url", "http://127.0.0.1:5270"], out _)!,
            _ => { },
            _ => { },
            CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UnhealthyDoctor, unhealthyExit);
    }

    [Fact]
    public async Task TaskDiff_409Or401_ReturnsExitCode1WithDiagnosticMessage()
    {
        using var conflictHandler = new StubHttpMessageHandler(_ =>
            JsonResponse(HttpStatusCode.Conflict, """{"error":"git branch missing","code":"DIFF_UNAVAILABLE"}"""));
        var cmd = new TaskCommand(
            t => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, conflictHandler),
            k => k == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "k" : null,
            () => null,
            null,
            _tempDir);

        var stderr = new List<string>();
        var exitCode = await cmd.ExecuteAsync(
            TaskCommand.ParseOptions(["diff", "12", "--url", "http://127.0.0.1:5270"], out _)!,
            _ => { },
            stderr.Add,
            CancellationToken.None);

        Assert.Equal(ControlPlaneExitCodes.RuntimeError, exitCode);
        Assert.Contains(stderr, line => line.Contains("DIFF_UNAVAILABLE") && line.Contains("git branch missing"));

        using var unauthHandler = new StubHttpMessageHandler(_ =>
            JsonResponse(HttpStatusCode.Unauthorized, """{"error":"Unauthorized","code":"UNAUTHORIZED"}"""));
        var unauthCmd = new TaskCommand(
            t => new ControlPlaneApiClient(t.BaseUrl!, t.ApiKey!, unauthHandler),
            k => k == ControlPlaneCredentialResolver.ApiKeyEnvironmentVariable ? "bad" : null,
            () => null,
            null,
            _tempDir);

        stderr.Clear();
        var unauthExit = await unauthCmd.ExecuteAsync(
            TaskCommand.ParseOptions(["show", "12", "--url", "http://127.0.0.1:5270"], out _)!,
            _ => { },
            stderr.Add,
            CancellationToken.None);

        Assert.Equal(ControlPlaneExitCodes.RuntimeError, unauthExit);
        Assert.Contains(stderr, line => line.Contains("401") && line.Contains("UNAUTHORIZED"));
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
