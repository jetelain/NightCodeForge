using System.Net;
using System.Text;
using System.Text.Json;
using Moq;
using NightCodeForge.Cli;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Services;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneWorkspaceGitHubCliTests : IDisposable
{
    private readonly string _tempDir;

    public ControlPlaneWorkspaceGitHubCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-cli-gh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData("https://github.com/octo/demo.git", "octo", "demo")]
    [InlineData("https://github.com/octo/demo", "octo", "demo")]
    [InlineData("git@github.com:octo/demo.git", "octo", "demo")]
    [InlineData("git@github.com:octo/demo", "octo", "demo")]
    [InlineData("ssh://git@github.com/octo/demo.git", "octo", "demo")]
    [InlineData("ssh://git@github.com/octo/demo", "octo", "demo")]
    public void TryParseGitHubRemote_SupportsHttpsAndSshFormats(string url, string expectedOwner, string expectedRepo)
    {
        Assert.True(WorkspaceCommand.TryParseGitHubRemote(url, out var owner, out var repo));
        Assert.Equal(expectedOwner, owner);
        Assert.Equal(expectedRepo, repo);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://gitlab.com/octo/demo.git")]
    [InlineData("git@bitbucket.org:octo/demo.git")]
    [InlineData("https://github.com/octo")]
    [InlineData("https://github.com/octo/demo/extra")]
    [InlineData("http://github.com/octo/demo.git")]
    public void TryParseGitHubRemote_RejectsNonGitHubOrMalformedRemotes(string url)
    {
        Assert.False(WorkspaceCommand.TryParseGitHubRemote(url, out _, out _));
    }

    [Theory]
    [InlineData("assigned-or-unassigned", "AssignedToMeOrUnassigned")]
    [InlineData("assigned-only", "AssignedToMeOnly")]
    [InlineData("all", "AllOpenIssues")]
    public void WorkspaceAdd_MapsIssueScopeExplicitly(string cliValue, string expectedEnum)
    {
        var opts = WorkspaceCommand.ParseOptions(
            ["add", "/repos/demo", "--github", "octo/demo", "--issue-scope", cliValue, "--url", "http://127.0.0.1:5000", "--api-key-stdin"],
            out var error);
        Assert.Null(error);
        Assert.NotNull(opts);
        Assert.Equal(expectedEnum, opts!.IssueScope);
    }

    [Fact]
    public void WorkspaceAdd_RejectsInvalidIssueScopeAndOrphanGitHubFlags()
    {
        Assert.Null(WorkspaceCommand.ParseOptions(
            ["add", "/repos/demo", "--github", "octo/demo", "--issue-scope", "bogus"],
            out var badScope));
        Assert.NotNull(badScope);

        Assert.Null(WorkspaceCommand.ParseOptions(
            ["add", "/repos/demo", "--pr-delivery"],
            out var orphanFlag));
        Assert.Contains("--github", orphanFlag, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkspaceAdd_GitHubAuto_UsesOriginRemoteAndSendsAllFlags()
    {
        string? createBody = null;
        var handler = new RecordingHandler(async req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/v1/workspaces/probe")
            {
                return JsonResponse("""
                    {
                      "exists": true,
                      "isGitRepository": true,
                      "canonicalPath": "/repos/demo",
                      "suggestedName": "demo",
                      "availableBranches": ["main"],
                      "detectedBaseBranch": "main",
                      "detectedTechStack": ".NET",
                      "remoteUrls": ["https://github.com/upstream/other.git", "git@github.com:octo/demo.git"],
                      "originRemoteUrl": "git@github.com:octo/demo.git",
                      "hasAgentsMarkdown": true,
                      "hasUnbornHead": false,
                      "warningMessage": null,
                      "lineEndingRecommendation": null
                    }
                    """);
            }

            createBody = await req.Content!.ReadAsStringAsync();
            return JsonResponse("""{"id":9,"uid":"00000000-0000-0000-0000-000000000009","name":"demo","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/demo","defaultBaseBranch":"main","executionMode":"ContainerSandbox","containerImage":null,"containerName":null,"ext4MirrorPath":null,"wslDistribution":null,"buildTimeoutSeconds":180,"testTimeoutSeconds":180,"defaultWorkflowId":null,"globalSkillsInjectionMode":"Inherit","gitHub":{"enabled":true,"repositoryOwner":"octo","repositoryName":"demo","issueTriageEnabled":true,"pullRequestDeliveryEnabled":true,"taskMirroringEnabled":true,"pollingIntervalMinutes":15},"statusCounts":{},"internalCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0,"createdAt":"2026-01-01T00:00:00Z"}""");
        });

        var cmd = CreateWorkspaceCommand(handler);
        var opts = WorkspaceCommand.ParseOptions([
            "add", "/repos/demo",
            "--github", "auto",
            "--pr-delivery", "--pr-draft",
            "--issue-triage", "--issue-scope", "assigned-only", "--issue-label", "ncf",
            "--task-mirroring",
            "--configure-hygiene", "--playwright-deps",
            "--url", "http://127.0.0.1:5000", "--api-key-stdin"
        ], out var err);
        Assert.Null(err);

        var exit = await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, exit);
        Assert.NotNull(createBody);

        using var doc = JsonDocument.Parse(createBody!);
        Assert.True(doc.RootElement.GetProperty("configureCrossPlatformHygiene").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("includePlaywrightDeps").GetBoolean());
        var gh = doc.RootElement.GetProperty("gitHub");
        Assert.True(gh.GetProperty("enabled").GetBoolean());
        Assert.Equal("octo", gh.GetProperty("repositoryOwner").GetString());
        Assert.Equal("demo", gh.GetProperty("repositoryName").GetString());
        Assert.True(gh.GetProperty("pullRequestDeliveryEnabled").GetBoolean());
        Assert.True(gh.GetProperty("createAsDraft").GetBoolean());
        Assert.True(gh.GetProperty("issueTriageEnabled").GetBoolean());
        Assert.Equal("AssignedToMeOnly", gh.GetProperty("issueTriageScope").GetString());
        Assert.Equal("ncf", gh.GetProperty("issueFilterLabel").GetString());
        Assert.True(gh.GetProperty("taskMirroringEnabled").GetBoolean());
    }

    [Fact]
    public async Task WorkspaceAdd_GitHubAuto_Exits2WhenOriginUnparseable()
    {
        var handler = new RecordingHandler(_ => Task.FromResult(JsonResponse("""
            {
              "exists": true,
              "isGitRepository": true,
              "canonicalPath": "/repos/demo",
              "suggestedName": "demo",
              "availableBranches": ["main"],
              "detectedBaseBranch": "main",
              "detectedTechStack": ".NET",
              "remoteUrls": ["https://github.com/upstream/other.git"],
              "originRemoteUrl": "https://gitlab.com/octo/demo.git",
              "hasAgentsMarkdown": true,
              "hasUnbornHead": false,
              "warningMessage": null,
              "lineEndingRecommendation": null
            }
            """)));

        var cmd = CreateWorkspaceCommand(handler);
        var opts = WorkspaceCommand.ParseOptions(["add", "/repos/demo", "--github", "auto", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);

        var exit = await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.UsageError, exit);
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 3)]
    [InlineData(false, false, 3)]
    public async Task WorkspaceGitHubTest_MapsProbeResultToExpectedExitCodes(bool success, bool push, int expectedExit)
    {
        var handler = new RecordingHandler(req =>
        {
            if (req.RequestUri!.PathAndQuery == "/api/v1/workspaces/4/github/test")
            {
                return Task.FromResult(JsonResponse($$"""{"success":{{success.ToString().ToLowerInvariant()}},"repositoryFullName":"octo/demo","hasPushAccess":{{push.ToString().ToLowerInvariant()}},"hasAdminAccess":false,"errorMessage":null}"""));
            }
            return Task.FromResult(JsonResponse("""{"workspaces":[]}"""));
        });

        var cmd = CreateWorkspaceCommand(handler);
        var opts = WorkspaceCommand.ParseOptions(["github-test", "4", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);

        var exit = await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(expectedExit, exit);
    }

    [Fact]
    public async Task WorkspaceGitHubTest_ReturnsExit1OnApiError_AndExit2OnMissingSelector()
    {
        var handler = new RecordingHandler(req =>
        {
            if (req.RequestUri!.PathAndQuery == "/api/v1/workspaces")
            {
                return Task.FromResult(JsonResponse("""{"workspaces":[]}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":"boom","code":"INTERNAL"}""", Encoding.UTF8, "application/json")
            });
        });

        var cmd = CreateWorkspaceCommand(handler);
        var opts = WorkspaceCommand.ParseOptions(["github-test", "4", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.RuntimeError, await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None));

        var noSelOpts = WorkspaceCommand.ParseOptions(["github-test", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err2);
        Assert.Null(err2);
        Assert.Equal(ControlPlaneExitCodes.UsageError, await cmd.ExecuteAsync(noSelOpts!, _ => { }, _ => { }, CancellationToken.None));
    }

    [Fact]
    public async Task ConfigExport_OmitsTriagedWatermarks_AndSkipsDefaultDisabledGitHubBlocks()
    {
        var handler = new RecordingHandler(req =>
        {
            var path = req.RequestUri!.PathAndQuery;
            if (path == "/api/v1/workspaces")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "workspaces": [
                        {"id":1,"name":"configured","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/a","defaultBaseBranch":"main","executionMode":"ContainerSandbox","defaultWorkflowId":null,"statusCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0},
                        {"id":2,"name":"unconfigured","emoji":"📦","colorCode":"#6366f1","repositoryPath":"/repos/b","defaultBaseBranch":"main","executionMode":"ContainerSandbox","defaultWorkflowId":null,"statusCounts":{},"inFlightCount":0,"pendingReviewTaskCount":0,"waitingForHumanTaskCount":0}
                      ]
                    }
                    """));
            }
            if (path == "/api/v1/workspaces/1/settings/github")
            {
                return Task.FromResult(JsonResponse("""{"section":"github","workspaceId":1,"settings":{"enabled":true,"repositoryOwner":"octo","repositoryName":"a","issueTriageEnabled":true,"triagedIssueNumbers":[1,2,3],"pullRequestDeliveryEnabled":false,"taskMirroringEnabled":false}}"""));
            }
            if (path == "/api/v1/workspaces/2/settings/github")
            {
                return Task.FromResult(JsonResponse("""{"section":"github","workspaceId":2,"settings":{"enabled":false,"repositoryOwner":null,"repositoryName":null,"issueTriageEnabled":false,"triagedIssueNumbers":[],"pullRequestDeliveryEnabled":false,"taskMirroringEnabled":false}}"""));
            }
            return Task.FromResult(JsonResponse("""{"section":"other","settings":{}}"""));
        });

        var outFile = Path.Combine(_tempDir, "gh-export.yaml");
        var cmd = new ConfigCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            _ => null,
            () => "test-key",
            null,
            null);

        var opts = ConfigCommand.ParseOptions(["export", "-o", outFile, "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var err);
        Assert.Null(err);
        Assert.Equal(ControlPlaneExitCodes.Success, await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None));

        var yaml = await File.ReadAllTextAsync(outFile);
        Assert.Contains("repositoryOwner: octo", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("triagedIssueNumbers", yaml, StringComparison.OrdinalIgnoreCase);

        var manifest = ConfigManifestProcessor.DeserializeFromYaml(yaml);
        Assert.True(manifest.Workspaces.Single(w => w.Name == "configured").Settings.ContainsKey("github"));
        Assert.False(manifest.Workspaces.Single(w => w.Name == "unconfigured").Settings.ContainsKey("github"));
    }

    [Fact]
    public async Task InitCommand_ExplicitSolutionAndAllowNoTests_ValidatesPathsAndOverwritesExistingConfig()
    {
        var repoDir = Path.Combine(_tempDir, "multi-sln");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        Directory.CreateDirectory(Path.Combine(repoDir, ".nightcodeforge"));
        File.WriteAllText(Path.Combine(repoDir, "Linux.sln"), "");
        File.WriteAllText(Path.Combine(repoDir, "Windows.sln"), "");
        File.WriteAllText(Path.Combine(repoDir, ".nightcodeforge", "config.json"), """
            {
              "codeStack": "dotnet",
              "buildCommand": "dotnet build Windows.sln",
              "testCommand": "dotnet test Windows.sln",
              "formatCommand": "dotnet format Windows.sln",
              "coverageCommand": "dotnet test Windows.sln --collect:\"XPlat Code Coverage\""
            }
            """);

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "main", string.Empty));
        var init = new InitCommand(runner.Object);

        // Traversal, rooted, unsupported extension, and missing file all exit 2.
        foreach (var bad in new[] { "../evil.sln", Path.GetFullPath(Path.Combine(repoDir, "Linux.sln")), "README.md", "Missing.sln" })
        {
            var opts = Program.ParseInitOptions([repoDir, "--solution", bad, "--skip-format"], out var parseErr);
            Assert.Null(parseErr);
            Assert.Equal(2, await init.ExecuteAsync(opts!, _ => { }, CancellationToken.None));
        }

        // Alias --target and --allow-no-tests succeed, suppress multi-solution warning, and overwrite all 4 commands + allowNoTests.
        var logs = new List<string>();
        var okOpts = Program.ParseInitOptions([repoDir, "--target", "Linux.sln", "--allow-no-tests", "--skip-format"], out var okErr);
        Assert.Null(okErr);
        Assert.Equal(0, await init.ExecuteAsync(okOpts!, logs.Add, CancellationToken.None));
        Assert.DoesNotContain(logs, l => l.Contains("Multiple root .NET solutions found", StringComparison.OrdinalIgnoreCase));

        var configJson = await File.ReadAllTextAsync(Path.Combine(repoDir, ".nightcodeforge", "config.json"));
        using var doc = JsonDocument.Parse(configJson);
        Assert.Equal("dotnet build Linux.sln --no-incremental", doc.RootElement.GetProperty("buildCommand").GetString());
        Assert.Equal("dotnet test Linux.sln --no-build", doc.RootElement.GetProperty("testCommand").GetString());
        Assert.Equal("dotnet format Linux.sln", doc.RootElement.GetProperty("formatCommand").GetString());
        Assert.Contains("Linux.sln", doc.RootElement.GetProperty("coverageCommand").GetString());
        Assert.True(doc.RootElement.GetProperty("allowNoTests").GetBoolean());
    }

    [Fact]
    public async Task AuditCommand_MultiSolutionWithWindowsOnlyTfm_SuggestsInitSolution()
    {
        var repoDir = Path.Combine(_tempDir, "audit-win");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        File.WriteAllText(Path.Combine(repoDir, "Linux.sln"), "");
        File.WriteAllText(Path.Combine(repoDir, "Windows.sln"), "");
        File.WriteAllText(Path.Combine(repoDir, "WinApp.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0-windows</TargetFramework>
                <UseWPF>true</UseWPF>
              </PropertyGroup>
            </Project>
            """);

        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<ProcessStartSpec>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "main", string.Empty));

        var logs = new List<string>();
        var audit = new AuditCommand(runner.Object);
        await audit.ExecuteAsync(new AuditOptions { TargetPath = repoDir }, logs.Add, CancellationToken.None);

        Assert.Contains(logs, l => l.Contains("ncf init --solution <linux-solution>", StringComparison.Ordinal));
    }

    private static WorkspaceCommand CreateWorkspaceCommand(HttpMessageHandler handler) =>
        new(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            _ => null,
            () => "test-key",
            null,
            null);

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class RecordingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
