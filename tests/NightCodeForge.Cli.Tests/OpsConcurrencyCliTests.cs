using System.Net;
using System.Text;
using System.Text.Json;
using NightCodeForge.Cli.Commands;
using NightCodeForge.Cli.ControlPlane;
using Xunit;

namespace NightCodeForge.Cli.Tests;

public sealed class OpsConcurrencyCliTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request);
        }
    }

    private static OpsCommand CreateCommand(StubHandler handler) =>
        new(
            (target, conn) => new ControlPlaneApiClient(target.BaseUrl!, target.ApiKey!, handler, conn.ActorHeader),
            key => key switch
            {
                "NCF_API_URL" => "http://127.0.0.1:5270",
                "NCF_API_KEY" => "test-key",
                _ => null
            },
            () => null,
            _ => null,
            null);

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("17")]
    [InlineData("99")]
    [InlineData("abc")]
    public void ParseOptions_InvalidWorkerCount_ReturnsNullWithError(string raw)
    {
        var parsed = OpsCommand.ParseOptions(["concurrency", raw], out var error);
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ParseOptions_ConflictingFlags_ReturnsNullWithError()
    {
        Assert.Null(OpsCommand.ParseOptions(["concurrency", "2", "--cancel-pending"], out _));
        Assert.Null(OpsCommand.ParseOptions(["concurrency", "--when-idle"], out _));
        Assert.Null(OpsCommand.ParseOptions(["concurrency", "--cancel-pending", "--when-idle"], out _));
    }

    [Fact]
    public async Task ConcurrencyStatus_WithJson_PrintsSnapshotAndReturnsZero()
    {
        var handler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.OK,
            """{"activeWorkerCount":2,"configuredWorkerCount":2,"pendingTargetWorkerCount":1,"processingJobCount":1,"enqueuedJobCount":4,"canApplyImmediately":false,"isStandby":false,"minWorkerCount":1,"maxWorkerCount":16,"pendingRequestedBy":"cli:user"}"""));
        var cmd = CreateCommand(handler);
        var opts = OpsCommand.ParseOptions(["concurrency", "--json"], out var err);
        Assert.NotNull(opts);
        Assert.Null(err);

        var stdout = new List<string>();
        var stderr = new List<string>();
        var exitCode = await cmd.ExecuteAsync(opts, stdout.Add, stderr.Add, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("/api/v1/ops/concurrency", handler.LastRequest.RequestUri!.AbsolutePath);
        using var doc = JsonDocument.Parse(string.Join('\n', stdout));
        Assert.Equal(2, doc.RootElement.GetProperty("activeWorkerCount").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("pendingTargetWorkerCount").GetInt32());
    }

    [Fact]
    public async Task ConcurrencySet_WithWhenIdleAndActor_SendsPutAndReturnsZero()
    {
        var handler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.Accepted,
            """{"status":"pending","previousWorkerCount":2,"targetWorkerCount":4,"mode":"applyWhenIdle","message":"Queued","snapshot":{"activeWorkerCount":2,"configuredWorkerCount":2,"pendingTargetWorkerCount":4,"processingJobCount":1,"enqueuedJobCount":3,"canApplyImmediately":false,"isStandby":false,"minWorkerCount":1,"maxWorkerCount":16}}"""));
        var cmd = CreateCommand(handler);
        var opts = OpsCommand.ParseOptions(["concurrency", "4", "--when-idle", "--as", "agent", "--json"], out var err);
        Assert.NotNull(opts);
        Assert.Null(err);

        var stdout = new List<string>();
        var exitCode = await cmd.ExecuteAsync(opts, stdout.Add, _ => { }, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(HttpMethod.Put, handler.LastRequest!.Method);
        Assert.Equal("/api/v1/ops/concurrency", handler.LastRequest.RequestUri!.AbsolutePath);
        Assert.Equal("cli:agent", handler.LastRequest.Headers.GetValues("X-Ncf-Actor").Single());
        using var bodyDoc = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal(4, bodyDoc.RootElement.GetProperty("workerCount").GetInt32());
        Assert.True(bodyDoc.RootElement.GetProperty("applyWhenIdle").GetBoolean());
    }

    [Fact]
    public async Task ConcurrencyCancelPending_SendsDelete_AndHandlesNotFoundWithExitOne()
    {
        var okHandler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.OK,
            """{"cancelled":true,"cancelledTargetWorkerCount":3,"message":"Cancelled","snapshot":{"activeWorkerCount":2,"configuredWorkerCount":2,"pendingTargetWorkerCount":null,"processingJobCount":1,"enqueuedJobCount":0,"canApplyImmediately":false,"isStandby":false,"minWorkerCount":1,"maxWorkerCount":16}}"""));
        var cmdOk = CreateCommand(okHandler);
        var opts = OpsCommand.ParseOptions(["concurrency", "--cancel-pending", "--as", "user"], out _)!;

        var exitOk = await cmdOk.ExecuteAsync(opts, _ => { }, _ => { }, CancellationToken.None);
        Assert.Equal(0, exitOk);
        Assert.Equal(HttpMethod.Delete, okHandler.LastRequest!.Method);
        Assert.Equal("/api/v1/ops/concurrency/pending", okHandler.LastRequest.RequestUri!.AbsolutePath);

        var conflictHandler = new StubHandler(_ => JsonResponse(
            HttpStatusCode.NotFound,
            """{"error":"No pending change.","code":"NO_PENDING_CHANGE"}"""));
        var cmdErr = CreateCommand(conflictHandler);
        var stderr = new List<string>();
        var exitErr = await cmdErr.ExecuteAsync(opts, _ => { }, stderr.Add, CancellationToken.None);
        Assert.Equal(1, exitErr);
        Assert.Contains("NO_PENDING_CHANGE", string.Join('\n', stderr));
    }
}
