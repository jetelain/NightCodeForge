using System.Net;
using System.Text.Json;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Security;
using NightCodeForge.Web.Endpoints;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public sealed class ControlPlaneSettingsEndpointsTests
{
    [Fact]
    public async Task GetGlobalSettings_AllSixSupportedSections_Return200WithRedactedSecrets()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);

        var readKey = await ctx.MintKeyAsync("read-key", ControlPlaneScopes.ApiRead);
        using var client = ctx.CreateAuthorizedClient(readKey);

        foreach (var section in ControlPlaneSettingsSections.GlobalSections)
        {
            var resp = await client.GetAsync($"/api/v1/settings/{section}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("sk-TOPSECRET", body, StringComparison.Ordinal);
            Assert.DoesNotContain("ollama-TOPSECRET", body, StringComparison.Ordinal);
        }

        var llmBody = await client.GetStringAsync("/api/v1/settings/llm");
        using var llmDoc = JsonDocument.Parse(llmBody);
        var llmSettings = llmDoc.RootElement.GetProperty("settings");
        Assert.True(llmSettings.GetProperty("hasApiKey").GetBoolean());
        Assert.False(llmSettings.TryGetProperty("apiKey", out _));
    }

    [Theory]
    [InlineData("nightwatch")]
    [InlineData("nonexistent")]
    public async Task UnknownAndDeferredSections_Return404UnknownSettingsSection(string section)
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var globalResp = await client.GetAsync($"/api/v1/settings/{section}");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(globalResp, HttpStatusCode.NotFound, ControlPlaneErrorCodes.UnknownSettingsSection);

        var wsResp = await client.GetAsync($"/api/v1/workspaces/1/settings/{section}");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(wsResp, HttpStatusCode.NotFound, ControlPlaneErrorCodes.UnknownSettingsSection);
    }

    [Theory]
    [InlineData("egress")]
    [InlineData("mdfetch-safety")]
    public async Task GlobalOnlyWave4Sections_Return404ForWorkspaceOverride(string section)
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var wsResp = await client.GetAsync($"/api/v1/workspaces/1/settings/{section}");
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(wsResp, HttpStatusCode.NotFound, ControlPlaneErrorCodes.UnknownSettingsSection);
    }

    [Fact]
    public async Task GetWorkspaceSettings_AllThreeSupportedSections_Return200()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "ws1", RepositoryPath = ctx.TempRoot });

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        foreach (var section in ControlPlaneSettingsSections.WorkspaceSections)
        {
            var resp = await client.GetAsync($"/api/v1/workspaces/1/settings/{section}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    [Fact]
    public async Task PatchLlmSettings_PersistsApiKeyViaSecretStore_ReturnsRestartRequired()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var resp = await client.PatchAsync(
            "/api/v1/settings/llm",
            ControlPlaneStep1268CTestHost.JsonBody("""{"endpoint":"http://gpu-host:11434","apiKey":"sk-WRITEONLY-12345"}"""));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sk-WRITEONLY-12345", body, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.GetProperty("restartRequired").GetBoolean());

        ctx.ApiKeySecretStore.Verify(s => s.SetOpenAiApiKey("http://gpu-host:11434", "sk-WRITEONLY-12345"), Times.Once);
        ctx.LlmConfigWriter.Verify(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PatchSettings_RejectsInvalidValues_EnforcesRbacAndStandby()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);

        // Read/Tasks keys rejected with 403
        var tasksKey = await ctx.MintKeyAsync("tasks-key", ControlPlaneScopes.ApiTasks);
        using var tasksClient = ctx.CreateAuthorizedClient(tasksKey);
        var forbidden = await tasksClient.PatchAsync("/api/v1/settings/optimization", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // Out-of-range value rejected with 400 INVALID_WORKER_COUNT before mutating
        using var adminClient = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var badConcurrency = await adminClient.PatchAsync(
            "/api/v1/settings/llm",
            ControlPlaneStep1268CTestHost.JsonBody("""{"maxConcurrentInferenceTasks":99}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(badConcurrency, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.InvalidWorkerCount);
        ctx.LlmConfigWriter.Verify(w => w.SaveProviderConfigurationAsync(It.IsAny<Action<LlmProviderOptions>>(), It.IsAny<CancellationToken>()), Times.Never);

        // Standby rejects PATCH with 409
        await using var standbyCtx = await ControlPlaneStep1268CTestHost.CreateAsync(isStandby: true);
        using var standbyClient = standbyCtx.CreateAuthorizedClient(standbyCtx.GetDefaultKey());
        var standbyResp = await standbyClient.PatchAsync("/api/v1/settings/optimization", ControlPlaneStep1268CTestHost.JsonBody("{}"));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(standbyResp, HttpStatusCode.Conflict, ControlPlaneErrorCodes.InstanceStandby);
    }

    [Fact]
    public async Task PatchSecuritySettings_PartialUpdate_PreservesUntouchedFields_AcceptsStringEnum_RejectsInvalidJson()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);

        var current = new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                Enabled = true,
                FailSeverity = SecurityFindingSeverity.Critical,
                TimeoutSeconds = 240,
                IgnoreRules = ["DS100001"]
            },
            Guardrail = new SecurityGuardrailOptions
            {
                Enabled = true,
                MaxChangedFiles = 42,
                TimeoutSeconds = 300
            }
        };
        SecuritySettings? captured = null;
        ctx.SecuritySettingsService.Setup(s => s.GetSettings(null)).Returns(() => captured ?? current);
        ctx.SecuritySettingsService
            .Setup(s => s.UpdateSettingsAsync(It.IsAny<SecuritySettings>(), null, It.IsAny<CancellationToken>()))
            .Callback<SecuritySettings, int?, CancellationToken>((s, _, _) => captured = s)
            .Returns(Task.CompletedTask);

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var resp = await client.PatchAsync(
            "/api/v1/settings/security",
            ControlPlaneStep1268CTestHost.JsonBody("""{"sast":{"failSeverity":"Medium"},"guardrail":{"maxChangedFiles":15}}"""));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal(SecurityFindingSeverity.Medium, captured!.Sast.FailSeverity);
        Assert.Equal(240, captured.Sast.TimeoutSeconds);
        Assert.Contains("DS100001", captured.Sast.IgnoreRules);
        Assert.Equal(15, captured.Guardrail.MaxChangedFiles);
        Assert.Equal(300, captured.Guardrail.TimeoutSeconds);

        // Numeric enum string or malformed enum rejected with 400
        var badEnum = await client.PatchAsync(
            "/api/v1/settings/security",
            ControlPlaneStep1268CTestHost.JsonBody("""{"sast":{"failSeverity":999}}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(badEnum, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.BadRequest);
    }

    [Fact]
    public async Task PatchGlobalSandbox_SecretRotationPreservesExposurePolicyAndIdeationFlag_AndRejectsNumericEnum()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);

        ctx.SandboxUiService.Setup(s => s.GetGlobalSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalSandboxCustomizationSnapshot(
                true,
                [new GlobalSandboxEnvVarRow(7, Guid.NewGuid(), "SCOPED_TOKEN", true, null, true, SandboxEnvExposurePolicy.OptIn, true, "keep me", DateTime.UtcNow)],
                [],
                []));

        UpdateSandboxEnvVarRequest? capturedUpdate = null;
        ctx.SandboxUiService
            .Setup(s => s.UpdateGlobalEnvVarAsync(It.IsAny<UpdateSandboxEnvVarRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateSandboxEnvVarRequest, CancellationToken>((r, _) => capturedUpdate = r)
            .ReturnsAsync(SandboxCustomizationActionResult.Ok());
        ctx.SandboxUiService
            .Setup(s => s.SetGlobalSecretAsync(7, "rotated-value", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok());

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        var resp = await client.PatchAsync(
            "/api/v1/settings/sandbox",
            ControlPlaneStep1268CTestHost.JsonBody("""{"envVars":[{"name":"SCOPED_TOKEN","value":"rotated-value"}]}"""));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.NotNull(capturedUpdate);
        Assert.Equal(SandboxEnvExposurePolicy.OptIn, capturedUpdate!.ExposurePolicy);
        Assert.True(capturedUpdate.AllowInReadOnlyIdeation);
        Assert.Equal("keep me", capturedUpdate.Description);
        ctx.SandboxUiService.Verify(s => s.SetGlobalSecretAsync(7, "rotated-value", It.IsAny<CancellationToken>()), Times.Once);

        // Numeric undefined enum value "999" MUST be rejected with 400
        var badPolicy = await client.PatchAsync(
            "/api/v1/settings/sandbox",
            ControlPlaneStep1268CTestHost.JsonBody("""{"envVars":[{"name":"NEW_VAR","value":"x","exposurePolicy":"999"}]}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(badPolicy, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.BadRequest);
    }

    [Fact]
    public async Task PatchWorkspaceSandbox_AcceptsWorkspaceEnvVarsRoundTripProperty()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);
        ctx.WorkspaceRepo.Setup(r => r.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Workspace { Id = 1, Name = "ws1", RepositoryPath = ctx.TempRoot });
        ctx.SandboxUiService
            .Setup(s => s.CreateWorkspaceEnvVarAsync(1, It.IsAny<CreateSandboxEnvVarRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok());

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var resp = await client.PatchAsync(
            "/api/v1/workspaces/1/settings/sandbox",
            ControlPlaneStep1268CTestHost.JsonBody("""{"workspaceEnvVars":[{"name":"WS_FLAG","isSecret":false,"value":"enabled"}]}"""));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        ctx.SandboxUiService.Verify(
            s => s.CreateWorkspaceEnvVarAsync(
                1,
                It.Is<CreateSandboxEnvVarRequest>(r => r.Name == "WS_FLAG" && r.Value == "enabled"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task PatchWebSearch_WhenKeyringThrows_Returns503WithoutMutatingSettings()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);
        ctx.ApiKeySecretStore.Setup(s => s.SetOllamaWebSearchApiKey(It.IsAny<string>()))
            .Throws(new NightCodeForge.Core.Exceptions.SecretStoreException("keyring offline"));

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var resp = await client.PatchAsync(
            "/api/v1/settings/web-search",
            ControlPlaneStep1268CTestHost.JsonBody("""{"defaultMaxResults":8,"apiKey":"ollama-NEW"}"""));

        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(resp, HttpStatusCode.ServiceUnavailable, ControlPlaneErrorCodes.KeyringUnavailable);
        ctx.WebSearchSettingsService.Verify(w => w.UpdateSettingsAsync(It.IsAny<WebSearchSettings>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PatchProfiles_PreservesDifficultyOverrides_AndValidatesKeys()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);

        IReadOnlyList<AgentProfile>? saved = null;
        ctx.ProfileSettingsService
            .Setup(p => p.ReplaceGlobalProfilesAsync(It.IsAny<IReadOnlyList<AgentProfile>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<AgentProfile>, CancellationToken>((list, _) => saved = list)
            .ReturnsAsync((IReadOnlyList<AgentProfile> list, CancellationToken _) => list);

        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());
        var patchJson = """
        {
          "profiles": [
            {
              "id": "implementation",
              "name": "Implementation Agent",
              "harnessId": "crucible",
              "modelName": "base-model",
              "thinkingEffort": "Medium",
              "mode": "Full",
              "securityTier": "Standard",
              "allowNoTests": false,
              "routingTarget": "Auto",
              "difficultyOverrides": {
                "Expert": {
                  "harnessId": "crucible",
                  "modelName": "expert-model",
                  "thinkingEffort": "High",
                  "routingTarget": "Local"
                }
              }
            }
          ]
        }
        """;

        var resp = await client.PatchAsync("/api/v1/settings/profiles", ControlPlaneStep1268CTestHost.JsonBody(patchJson));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.NotNull(saved);
        var impl = Assert.Single(saved!);
        Assert.Equal("base-model", impl.ModelName);
        Assert.NotNull(impl.DifficultyOverrides);
        Assert.Equal("expert-model", impl.DifficultyOverrides![TaskDifficulty.Expert].ModelName);
        Assert.Equal(ThinkingEffort.High, impl.DifficultyOverrides[TaskDifficulty.Expert].ThinkingEffort);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"expert-model\"", body);
    }

    [Fact]
    public async Task PatchMarkdownFetchSafety_AllowsExactHardcodedMetadataDenyRoundTrip_AndRejectsInvalidPayloads()
    {
        await using var ctx = await ControlPlaneStep1268CTestHost.CreateAsync();
        SetupDefaultSettingsMocks(ctx);
        using var client = ctx.CreateAuthorizedClient(ctx.GetDefaultKey());

        // Exact set (reordered) round-trips cleanly
        var okResp = await client.PatchAsync(
            "/api/v1/settings/mdfetch-safety",
            ControlPlaneStep1268CTestHost.JsonBody("""{"blockedCidrRanges":["169.254.169.254/32","127.0.0.0/8"],"hardcodedMetadataDeny":["fd00:ec2::254","169.254.169.254","100.100.100.200"]}"""));
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // Mutating hardcodedMetadataDeny fails with 400 METADATA_DENY_IMMUTABLE
        var mutatedResp = await client.PatchAsync(
            "/api/v1/settings/mdfetch-safety",
            ControlPlaneStep1268CTestHost.JsonBody("""{"hardcodedMetadataDeny":["169.254.169.254"]}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(mutatedResp, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.MetadataDenyImmutable);

        // Non-boolean disableMetadataDeny fails fast with 400
        var nonBoolResp = await client.PatchAsync(
            "/api/v1/settings/mdfetch-safety",
            ControlPlaneStep1268CTestHost.JsonBody("""{"disableMetadataDeny":"true"}"""));
        await ControlPlaneStep1268CTestHost.AssertErrorEnvelopeAsync(nonBoolResp, HttpStatusCode.BadRequest, ControlPlaneErrorCodes.BadRequest);
    }

    private static void SetupDefaultSettingsMocks(ControlPlaneStep1268CTestHost ctx)
    {
        ctx.ApiKeySecretStore.Setup(s => s.HasOpenAiApiKey(It.IsAny<string>())).Returns(true);
        ctx.ApiKeySecretStore.Setup(s => s.HasOllamaWebSearchApiKey()).Returns(true);
        ctx.ProfileSettingsService.Setup(p => p.GetGlobalProfilesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        ctx.ProfileSettingsService.Setup(p => p.HasWorkspaceOverridesAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        ctx.SecuritySettingsService.Setup(s => s.GetSettings(It.IsAny<int?>())).Returns(new SecuritySettings());
        ctx.WebSearchSettingsService.Setup(w => w.GetSettings()).Returns(new WebSearchSettings());
        ctx.OptimizationSettingsService.Setup(o => o.GetFlags()).Returns(new LocalOptimizationFlags());
        ctx.EgressSettingsService.Setup(s => s.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerEgressOptions { Enabled = false, Profile = EgressProfile.Unrestricted });
        ctx.MarkdownFetchSafetyService.Setup(s => s.GetConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NightCodeForge.Core.Services.Security.MarkdownFetchSafetyConfig());
        ctx.SandboxUiService.Setup(s => s.GetGlobalSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalSandboxCustomizationSnapshot(
                true,
                [new GlobalSandboxEnvVarRow(1, Guid.NewGuid(), "API_TOKEN", true, "sk-TOPSECRET", true, SandboxEnvExposurePolicy.AllWorkspaces, false, "desc", DateTime.UtcNow)],
                [],
                []));
        ctx.SandboxUiService.Setup(s => s.GetWorkspaceSnapshotAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceSandboxCustomizationSnapshot(
                1, Guid.NewGuid(), "ws1", ExecutionMode.ContainerSandbox, true, [], [], [], [], [],
                new EffectiveSandboxPreview([], [], [])));
    }
}
