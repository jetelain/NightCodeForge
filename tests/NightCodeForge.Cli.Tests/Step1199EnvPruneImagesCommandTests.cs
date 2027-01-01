using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;

namespace NightCodeForge.Cli.Tests;

public sealed class Step1199EnvPruneImagesCommandTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            return handler(request, body);
        }
    }

    [Fact]
    public void ParseOptions_ParsesPruneImagesWithAndWithoutDryRun()
    {
        var dry = EnvCommand.ParseOptions(["prune-images", "--dry-run", "--json"], out var dryErr);
        Assert.Null(dryErr);
        Assert.NotNull(dry);
        Assert.Equal(EnvSubcommand.PruneImages, dry!.Subcommand);
        Assert.True(dry.DryRun);
        Assert.True(dry.Connection.Json);

        var apply = EnvCommand.ParseOptions(["prune-images"], out var applyErr);
        Assert.Null(applyErr);
        Assert.NotNull(apply);
        Assert.Equal(EnvSubcommand.PruneImages, apply!.Subcommand);
        Assert.False(apply.DryRun);
    }

    [Fact]
    public async Task ExecuteAsync_SendsDryRunExplicitly_SkipsWorkspaceResolution_AndFormatsJsonAndHuman()
    {
        var requests = new List<(string Path, string? Body)>();
        var handler = new StubHttpMessageHandler((req, body) =>
        {
            requests.Add((req.RequestUri!.AbsolutePath, body));
            var responseJson = """
            {
              "dryRun": true,
              "totalStackImages": 2,
              "keptCount": 1,
              "candidateCount": 1,
              "removedCount": 0,
              "reclaimableBytes": 8790000000,
              "reclaimedBytes": 0,
              "candidates": [
                {
                  "imageTag": "ncf-stack-fed40b018131:v7",
                  "imageId": "111111111111",
                  "sizeBytes": 8790000000,
                  "createdAt": "2026-01-01",
                  "isReferencedByContainer": false,
                  "isProtectedTarget": false,
                  "protectionReason": null
                }
              ],
              "kept": [
                {
                  "imageTag": "ncf-stack-335528a94b7d:v7",
                  "imageId": "333333333333",
                  "sizeBytes": 8780000000,
                  "createdAt": "2026-01-02",
                  "isReferencedByContainer": true,
                  "isProtectedTarget": true,
                  "protectionReason": "Referenced by container"
                }
              ],
              "removedImageTags": []
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var cmd = new EnvCommand(
            (_, conn) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler, conn.ActorHeader),
            name => name switch
            {
                "NCF_URL" => "http://127.0.0.1:5000",
                "NCF_API_KEY" => "test-key",
                _ => null
            },
            () => null,
            null,
            null);

        // 1. --dry-run --json
        var dryLines = new List<string>();
        var errors = new List<string>();
        var dryOpts = EnvCommand.ParseOptions(["prune-images", "--dry-run", "--json"], out var err1);
        Assert.Null(err1);
        var dryExit = await cmd.ExecuteAsync(dryOpts!, dryLines.Add, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, dryExit);
        Assert.Empty(errors);
        Assert.Single(requests);
        Assert.Equal("/api/v1/remediation/prune-stack-images", requests[0].Path);
        using (var reqDoc = JsonDocument.Parse(requests[0].Body!))
        {
            Assert.True(reqDoc.RootElement.GetProperty("dryRun").GetBoolean());
        }
        using (var outDoc = JsonDocument.Parse(string.Join('\n', dryLines)))
        {
            Assert.True(outDoc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, outDoc.RootElement.GetProperty("candidateCount").GetInt32());
        }

        // 2. Without --dry-run (human output) -> explicitly sends dryRun: false
        requests.Clear();
        var humanLines = new List<string>();
        var applyOpts = EnvCommand.ParseOptions(["prune-images"], out var err2);
        Assert.Null(err2);
        var applyExit = await cmd.ExecuteAsync(applyOpts!, humanLines.Add, errors.Add, CancellationToken.None);
        Assert.Equal(ControlPlaneExitCodes.Success, applyExit);
        Assert.Single(requests);
        Assert.Equal("/api/v1/remediation/prune-stack-images", requests[0].Path);
        using (var reqDoc = JsonDocument.Parse(requests[0].Body!))
        {
            Assert.False(reqDoc.RootElement.GetProperty("dryRun").GetBoolean());
        }
        var humanOutput = string.Join('\n', humanLines);
        Assert.Contains("ncf-stack-fed40b018131:v7", humanOutput, StringComparison.Ordinal);
        Assert.Contains("ncf-stack-335528a94b7d:v7", humanOutput, StringComparison.Ordinal);
        Assert.Contains("GiB", humanOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WhenServerReturnsStandby409_ReturnsRuntimeErrorAndWritesMessage()
    {
        var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                """{"error":"This NightCodeForge instance is in Standby mode.","code":"INSTANCE_STANDBY"}""",
                Encoding.UTF8,
                "application/json")
        });

        var cmd = new EnvCommand(
            (_, conn) => new ControlPlaneApiClient("http://127.0.0.1:5000", "test-key", handler, conn.ActorHeader),
            name => name switch
            {
                "NCF_URL" => "http://127.0.0.1:5000",
                "NCF_API_KEY" => "test-key",
                _ => null
            },
            () => null,
            null,
            null);

        var output = new List<string>();
        var errors = new List<string>();
        var opts = EnvCommand.ParseOptions(["prune-images"], out var parseErr);
        Assert.Null(parseErr);

        var exitCode = await cmd.ExecuteAsync(opts!, output.Add, errors.Add, CancellationToken.None);

        Assert.Equal(ControlPlaneExitCodes.RuntimeError, exitCode);
        Assert.Empty(output);
        var errorText = string.Join('\n', errors);
        Assert.Contains("Standby", errorText, StringComparison.OrdinalIgnoreCase);
    }
}
