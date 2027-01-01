using System.Net;
using System.Text;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Tests;

public sealed class ControlPlaneWorkspaceVerifyCliTests
{
    [Theory]
    [InlineData("Passed", 0)]
    [InlineData("PassedWithWarnings", 0)]
    [InlineData("Failed", 3)]
    public async Task WorkspaceVerify_ReturnsDocumentedExitCodesAndUsesHttp(string status, int expectedExitCode)
    {
        var capturedBody = string.Empty;
        var capturedPath = string.Empty;

        var handler = new DelegateHandler(async req =>
        {
            capturedPath = req.RequestUri!.PathAndQuery;
            if (req.Content != null)
            {
                capturedBody = await req.Content.ReadAsStringAsync();
            }

            var json = $$"""
            {
              "workspaceId": 4,
              "workspaceName": "demo",
              "status": "{{status}}",
              "verifiedAtUtc": "2027-01-01T10:00:00Z",
              "baseBranch": "main",
              "verifiedCommitSha": "0123456789abcdef",
              "containerImage": "ncf-agent-dotnet:v7",
              "containerName": "ncf-sandbox-4-verify",
              "executionMode": "ContainerSandbox",
              "skipTests": true,
              "totalDurationMs": 950,
              "summary": "Verification {{status}}",
              "phases": [
                {
                  "phase": "Build",
                  "name": "Build Gate",
                  "status": "{{(status == "Failed" ? "Failed" : "Passed")}}",
                  "exitCode": {{(status == "Failed" ? 1 : 0)}},
                  "durationMs": 900,
                  "command": "dotnet build",
                  "summary": "Done",
                  "stdoutTail": null,
                  "stderrTail": null
                }
              ],
              "testSummary": null,
              "remediationHints": ["Check config.json"]
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var cmd = new WorkspaceCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            _ => null,
            () => "test-key",
            null,
            null);

        var opts = WorkspaceCommand.ParseOptions(
            ["verify", "4", "--skip-tests", "--timeout", "180", "--json", "--url", "http://127.0.0.1:5000", "--api-key-stdin"],
            out var error);
        Assert.Null(error);

        var outLines = new List<string>();
        var errLines = new List<string>();
        var exitCode = await cmd.ExecuteAsync(opts!, outLines.Add, errLines.Add, CancellationToken.None);

        Assert.Equal(expectedExitCode, exitCode);
        Assert.Equal("/api/v1/workspaces/4/verify", capturedPath);
        Assert.Contains("\"skipTests\": true", capturedBody);
        Assert.Contains("\"timeoutSeconds\": 180", capturedBody);
        Assert.Contains($"\"status\": \"{status}\"", string.Join('\n', outLines));
    }

    [Fact]
    public void WorkspaceVerify_RejectsInvalidTimeoutWithUsageError()
    {
        var opts = WorkspaceCommand.ParseOptions(["verify", "4", "--timeout", "3"], out var error);
        Assert.Null(opts);
        Assert.NotNull(error);
        Assert.Contains("timeout", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkspaceVerify_HttpFailure_ReturnsExitCode1()
    {
        var handler = new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("""{"error":"Standby","code":"INSTANCE_STANDBY"}""", Encoding.UTF8, "application/json")
        }));

        var cmd = new WorkspaceCommand(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            _ => null,
            () => "test-key",
            null,
            null);

        var opts = WorkspaceCommand.ParseOptions(["verify", "4", "--url", "http://127.0.0.1:5000", "--api-key-stdin"], out var error);
        Assert.Null(error);

        var exitCode = await cmd.ExecuteAsync(opts!, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.RuntimeError, exitCode);
    }

    [Fact]
    public void FormatWorkspaceVerification_FailedPhaseWithoutStderr_FallsBackToStdout()
    {
        var dto = new VerifyWorkspaceResponseDto(
            WorkspaceId: 4,
            WorkspaceName: "demo",
            Status: "Failed",
            VerifiedAtUtc: new DateTime(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc),
            BaseBranch: "main",
            VerifiedCommitSha: "0123456789abcdef",
            ContainerImage: "ncf-agent-dotnet:v7",
            ContainerName: "ncf-sandbox-4-verify",
            ExecutionMode: "ContainerSandbox",
            SkipTests: false,
            TotalDurationMs: 1200,
            Summary: "Build failed",
            Phases:
            [
                new VerificationPhaseDto(
                    Phase: "Build",
                    Name: "Build Gate",
                    Status: "Failed",
                    ExitCode: 1,
                    DurationMs: 1100,
                    Command: "dotnet build",
                    Summary: "Build failed with exit code 1.",
                    StdoutTail: "error CS0103: The name 'Foo' does not exist",
                    StderrTail: null)
            ],
            TestSummary: null,
            RemediationHints: []);

        var text = ControlPlaneOutputFormatter.FormatWorkspaceVerification(dto);
        Assert.Contains("stdout: error CS0103", text);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fn(request);
    }
}
