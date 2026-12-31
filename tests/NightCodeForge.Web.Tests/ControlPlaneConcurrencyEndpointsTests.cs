using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Concurrency;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Tests.Fixtures;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneConcurrencyEndpointsTests
{
    [Fact]
    public async Task GetConcurrency_WithReadScope_ReturnsLiveSnapshot()
    {
        var fake = new FakeLlmWorkerConcurrencyManager(initialWorkerCount: 2);
        fake.SetState(processing: 1, enqueued: 5, pendingTarget: 4);

        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(configure: builder =>
        {
            builder.Services.AddSingleton<ILlmWorkerConcurrencyManager>(fake);
        });

        var readKey = await ctx.MintKeyAsync("read-key", ControlPlaneScopes.ApiRead);
        using var client = ctx.CreateAuthorizedClient(readKey);

        var resp = await client.GetAsync("/api/v1/ops/concurrency");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("activeWorkerCount").GetInt32());
        Assert.Equal(2, root.GetProperty("configuredWorkerCount").GetInt32());
        Assert.Equal(4, root.GetProperty("pendingTargetWorkerCount").GetInt32());
        Assert.Equal(1, root.GetProperty("processingJobCount").GetInt32());
        Assert.Equal(5, root.GetProperty("enqueuedJobCount").GetInt32());
        Assert.False(root.GetProperty("canApplyImmediately").GetBoolean());
        Assert.Equal(1, root.GetProperty("minWorkerCount").GetInt32());
        Assert.Equal(16, root.GetProperty("maxWorkerCount").GetInt32());
    }

    [Fact]
    public async Task PutAndDeleteConcurrency_EnforceRbac_StatusCodes_AndErrorEnvelopes()
    {
        var fake = new FakeLlmWorkerConcurrencyManager(initialWorkerCount: 1);

        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(configure: builder =>
        {
            builder.Services.AddSingleton<ILlmWorkerConcurrencyManager>(fake);
        });

        // Unauthenticated -> 401
        using var anonClient = new HttpClient { BaseAddress = new Uri(ctx.Host.Urls.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/api/v1/ops/concurrency")).StatusCode);

        // api:read and api:tasks -> 403 on PUT/DELETE
        var readKey = await ctx.MintKeyAsync("read-key", ControlPlaneScopes.ApiRead);
        using var readClient = ctx.CreateAuthorizedClient(readKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.PutAsync("/api/v1/ops/concurrency", ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":2,"applyWhenIdle":false}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readClient.DeleteAsync("/api/v1/ops/concurrency/pending")).StatusCode);

        var tasksKey = await ctx.MintKeyAsync("tasks-key", ControlPlaneScopes.ApiTasks);
        using var tasksClient = ctx.CreateAuthorizedClient(tasksKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await tasksClient.PutAsync("/api/v1/ops/concurrency", ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":2,"applyWhenIdle":false}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tasksClient.DeleteAsync("/api/v1/ops/concurrency/pending")).StatusCode);

        // Admin immediate apply when idle -> 200 OK applied
        using var adminClient = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var applyResp = await adminClient.PutAsync(
            "/api/v1/ops/concurrency",
            ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":3,"applyWhenIdle":false}"""));
        Assert.Equal(HttpStatusCode.OK, applyResp.StatusCode);
        using (var doc = JsonDocument.Parse(await applyResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("applied", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("targetWorkerCount").GetInt32());
        }

        // Out of range -> 400 INVALID_WORKER_COUNT
        var invalidResp = await adminClient.PutAsync(
            "/api/v1/ops/concurrency",
            ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":17,"applyWhenIdle":false}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(invalidResp, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.InvalidWorkerCount);

        // Immediate when processing > 0 -> 409 INFERENCE_ACTIVE
        fake.SetState(processing: 2, enqueued: 3);
        var blockedResp = await adminClient.PutAsync(
            "/api/v1/ops/concurrency",
            ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":1,"applyWhenIdle":false}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(blockedResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InferenceActive);

        // Deferred when processing > 0 -> 202 Accepted pending
        var pendingResp = await adminClient.PutAsync(
            "/api/v1/ops/concurrency",
            ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":1,"applyWhenIdle":true}"""));
        Assert.Equal(HttpStatusCode.Accepted, pendingResp.StatusCode);
        using (var doc = JsonDocument.Parse(await pendingResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("pending", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("snapshot").GetProperty("pendingTargetWorkerCount").GetInt32());
        }

        // Delete pending -> 200 OK
        var cancelResp = await adminClient.DeleteAsync("/api/v1/ops/concurrency/pending");
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        // Delete again with none pending -> 404 NO_PENDING_CHANGE
        var noPendingResp = await adminClient.DeleteAsync("/api/v1/ops/concurrency/pending");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(noPendingResp, HttpStatusCode.NotFound, ControlPlaneErrorCodes.NoPendingChange);
    }

    [Fact]
    public async Task PutAndDeleteConcurrency_WhenStandby_Returns409InstanceStandby()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        using var adminClient = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var putResp = await adminClient.PutAsync(
            "/api/v1/ops/concurrency",
            ControlPlaneStep1268CTestHost.JsonBody("""{"workerCount":2,"applyWhenIdle":false}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(putResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);

        var deleteResp = await adminClient.DeleteAsync("/api/v1/ops/concurrency/pending");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(deleteResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
    }

    [Fact]
    public async Task PatchSettingsLlm_ConcurrencyOnly_RoutesLiveWithRestartRequiredFalse_WhileMixedReturnsTrue()
    {
        var fake = new FakeLlmWorkerConcurrencyManager(initialWorkerCount: 2);

        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync(configure: builder =>
        {
            builder.Services.AddSingleton<ILlmWorkerConcurrencyManager>(fake);
        });

        using var adminClient = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        // Concurrency-only PATCH -> live applied, restartRequired=false
        var liveResp = await adminClient.PatchAsync(
            "/api/v1/settings/llm",
            ControlPlaneStep1268CTestHost.JsonBody("""{"maxConcurrentInferenceTasks":4}"""));
        Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);
        using (var doc = JsonDocument.Parse(await liveResp.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("restartRequired").GetBoolean());
            Assert.Equal(4, doc.RootElement.GetProperty("settings").GetProperty("maxConcurrentInferenceTasks").GetInt32());
        }
        Assert.Equal(1, fake.RequestCallCount);
        Assert.Equal(4, fake.GetSnapshot().ActiveWorkerCount);
        ctx.LlmConfigWriter.Verify(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()), Times.Never);

        // Mixed endpoint + concurrency PATCH -> persists config with restartRequired=true and does NOT live-recycle
        var mixedResp = await adminClient.PatchAsync(
            "/api/v1/settings/llm",
            ControlPlaneStep1268CTestHost.JsonBody("""{"endpoint":"http://other:11434","maxConcurrentInferenceTasks":5}"""));
        Assert.Equal(HttpStatusCode.OK, mixedResp.StatusCode);
        using (var doc = JsonDocument.Parse(await mixedResp.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("restartRequired").GetBoolean());
        }
        Assert.Equal(1, fake.RequestCallCount);
        ctx.LlmConfigWriter.Verify(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
