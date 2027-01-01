using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Auth;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;
using Pmad.LocalApi.AspNetCore;
using Pmad.LocalApi.Security;

namespace NightCodeForge.Web.Tests;

public sealed class Step1199PruneStackImagesEndpointTests : IDisposable
{
    private const string FakeSecret = "ghp_STEP1199SECRETTOKENVALUE1234567890";
    private readonly string _tempRoot;

    public Step1199PruneStackImagesEndpointTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf-prune-web-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    private async Task<(WebApplication App, HttpClient Client, string AdminKey, string ReadOnlyKey, Mock<IContainerStackImageMaintenanceService> Maintenance)> StartHostAsync(bool isStandby)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _tempRoot,
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var ownershipMock = new Mock<IInstanceOwnershipStore>();
        ownershipMock.Setup(o => o.IsStandby).Returns(isStandby);
        ownershipMock.Setup(o => o.GetCurrent()).Returns(new InstanceOwnershipRecord
        {
            State = isStandby ? InstanceOwnershipState.Standby : InstanceOwnershipState.Active
        });

        var maintenanceMock = new Mock<IContainerStackImageMaintenanceService>();
        maintenanceMock
            .Setup(m => m.PruneStackImagesAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((bool dryRun, CancellationToken _) => new StackImagePruneResult(
                DryRun: dryRun,
                TotalStackImages: 2,
                KeptCount: 1,
                CandidateCount: 1,
                RemovedCount: dryRun ? 0 : 1,
                ReclaimableBytes: 8_790_000_000L,
                ReclaimedBytes: dryRun ? 0L : 8_790_000_000L,
                Candidates: [new StackImageEntry("ncf-stack-old:v7", "111111111111", 8_790_000_000L, "2026-01-01", false, false, null)],
                Kept: [new StackImageEntry("ncf-stack-cur:v7", "222222222222", 8_780_000_000L, "2026-01-02", true, true, "Referenced by container")],
                RemovedImageTags: dryRun ? [] : ["ncf-stack-old:v7"]));

        var ghTokenStore = new Mock<IGitHubTokenStore>();
        ghTokenStore.Setup(s => s.GetKnownActiveSecrets()).Returns([FakeSecret]);
        var redactor = new SecretRedactor(
            Mock.Of<IApiKeySecretStore>(s => s.GetKnownActiveSecrets() == Array.Empty<string>()),
            ghTokenStore.Object,
            Mock.Of<ISandboxSecretStore>(s => s.GetKnownActiveSecrets() == Array.Empty<string>()));

        builder.Services.AddNightCodeForgeWebAuth(_tempRoot, isShowcaseMode: false, bootstrapLogger: null);
        builder.Services.AddSingleton<IInstanceOwnershipStore>(ownershipMock.Object);
        builder.Services.AddSingleton<IContainerStackImageMaintenanceService>(maintenanceMock.Object);
        builder.Services.AddSingleton<ISecretRedactor>(redactor);
        builder.Services.AddSingleton<IControlPlaneQueryService>(Mock.Of<IControlPlaneQueryService>());
        builder.Services.AddSingleton<IControlPlaneMutationService>(Mock.Of<IControlPlaneMutationService>());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControlPlaneEndpoints();

        await app.StartAsync();

        var keyStore = app.Services.GetRequiredService<IApiKeyStore>();
        var adminKey = (await keyStore.CreateUserKeyAsync("test-admin", new ApiKeyCreateOptions
        {
            Scopes = [ControlPlaneScopes.ApiAdmin],
            ValidFor = TimeSpan.FromHours(1)
        })).Created!.Key;
        var readOnlyKey = (await keyStore.CreateUserKeyAsync("test-read", new ApiKeyCreateOptions
        {
            Scopes = [ControlPlaneScopes.ApiRead],
            ValidFor = TimeSpan.FromHours(1)
        })).Created!.Key;

        var baseAddress = new Uri(app.Urls.First());
        var client = new HttpClient { BaseAddress = baseAddress };

        return (app, client, adminKey, readOnlyKey, maintenanceMock);
    }

    private static HttpRequestMessage BuildPost(string? apiKey, string jsonBody, string? actor = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/remediation/prune-stack-images")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        if (apiKey != null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        if (actor != null)
        {
            req.Headers.TryAddWithoutValidation(ControlPlaneHeaders.Actor, actor);
        }
        return req;
    }

    [Fact]
    public async Task PruneStackImages_EnforcesAuthAndActorValidation()
    {
        var (app, client, adminKey, readOnlyKey, maintenance) = await StartHostAsync(isStandby: false);
        await using var _ = app;
        using var __ = client;

        using var unauthResp = await client.SendAsync(BuildPost(null, "{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        using var forbiddenResp = await client.SendAsync(BuildPost(readOnlyKey, "{}"));
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);

        using var badActorResp = await client.SendAsync(BuildPost(adminKey, "{}", actor: "invalid-actor"));
        Assert.Equal(HttpStatusCode.BadRequest, badActorResp.StatusCode);
        var badActorBody = await badActorResp.Content.ReadAsStringAsync();
        Assert.Contains(ControlPlaneErrorCodes.InvalidActorHeader, badActorBody, StringComparison.Ordinal);

        maintenance.Verify(m => m.PruneStackImagesAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PruneStackImages_OnStandby_AllowsDryRunPreview_AndBlocksDeletionWith409()
    {
        var (app, client, adminKey, _, maintenance) = await StartHostAsync(isStandby: true);
        await using var _ = app;
        using var __ = client;

        // Omitted dryRun defaults to true -> allowed on Standby
        using var defaultDryRunResp = await client.SendAsync(BuildPost(adminKey, "{}", ControlPlaneActorValues.CliUser));
        Assert.Equal(HttpStatusCode.OK, defaultDryRunResp.StatusCode);
        using var dryDoc = JsonDocument.Parse(await defaultDryRunResp.Content.ReadAsStringAsync());
        Assert.True(dryDoc.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.Equal(0, dryDoc.RootElement.GetProperty("removedCount").GetInt32());

        // Explicit dryRun: false -> 409 INSTANCE_STANDBY
        using var applyResp = await client.SendAsync(BuildPost(adminKey, "{\"dryRun\":false}", ControlPlaneActorValues.CliUser));
        Assert.Equal(HttpStatusCode.Conflict, applyResp.StatusCode);
        var applyBody = await applyResp.Content.ReadAsStringAsync();
        Assert.Contains(ControlPlaneErrorCodes.InstanceStandby, applyBody, StringComparison.Ordinal);

        maintenance.Verify(m => m.PruneStackImagesAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        maintenance.Verify(m => m.PruneStackImagesAsync(false, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PruneStackImages_OnActive_ExecutesApplyAndRedactsErrorSecrets()
    {
        var (app, client, adminKey, _, maintenance) = await StartHostAsync(isStandby: false);
        await using var _ = app;
        using var __ = client;

        using var applyResp = await client.SendAsync(BuildPost(adminKey, "{\"dryRun\":false}", ControlPlaneActorValues.CliAgent));
        Assert.Equal(HttpStatusCode.OK, applyResp.StatusCode);
        using var doc = JsonDocument.Parse(await applyResp.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.Equal(1, doc.RootElement.GetProperty("removedCount").GetInt32());
        Assert.Equal("ncf-stack-old:v7", doc.RootElement.GetProperty("removedImageTags")[0].GetString());

        maintenance
            .Setup(m => m.PruneStackImagesAsync(false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"docker rmi failed with token {FakeSecret}"));

        using var errorResp = await client.SendAsync(BuildPost(adminKey, "{\"dryRun\":false}", ControlPlaneActorValues.CliAgent));
        Assert.Equal(HttpStatusCode.Conflict, errorResp.StatusCode);
        var errorBody = await errorResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeSecret, errorBody, StringComparison.Ordinal);
    }
}
