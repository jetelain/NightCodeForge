using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests.Components;

public sealed class GlobalSandboxCustomizationTabTests : BunitContext
{
    public GlobalSandboxCustomizationTabTests()
    {
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<GlobalSandboxCustomizationTab>.Instance);
    }

    [Fact]
    public void RendersMaskedSecretIndicator_NeverRawSecret_AndSupportsUpdateAndClear()
    {
        const string secretSentinel = "DO-NOT-RENDER-THIS-SECRET-999";
        var mountUid = Guid.NewGuid();
        var snapshot = new GlobalSandboxCustomizationSnapshot(
            IsKeyringAvailable: true,
            EnvVars:
            [
                new GlobalSandboxEnvVarRow(
                    Id: 10,
                    Uid: Guid.NewGuid(),
                    Name: "GLOBAL_SECRET_KEY",
                    IsSecret: true,
                    PlainValue: null,
                    IsSecretSet: true,
                    ExposurePolicy: SandboxEnvExposurePolicy.OptIn,
                    AllowInReadOnlyIdeation: false,
                    Description: "Secret key",
                    UpdatedAt: DateTime.UtcNow)
            ],
            ReferenceMounts:
            [
                new GlobalSandboxRefMountRow(
                    Id: 20,
                    Uid: mountUid,
                    Alias: "api-specs",
                    VirtualMountPath: "/workspace/refs/api-specs",
                    SourceKind: SandboxReferenceSourceKind.HostDirectory,
                    TargetWorkspaceUid: null,
                    TargetWorkspaceName: null,
                    HostDirectoryPath: "/missing/specs",
                    MachineBindingOverridePath: null,
                    EffectiveHostDirectoryPath: "/missing/specs",
                    TargetExists: false,
                    TargetStatusLabel: "Directory missing on this machine",
                    Description: "OpenAPI specs",
                    UpdatedAt: DateTime.UtcNow)
            ],
            Workspaces: []);

        var uiMock = new Mock<ISandboxCustomizationUiService>();
        uiMock.Setup(u => u.GetGlobalSnapshotAsync(It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        uiMock.Setup(u => u.SetGlobalSecretAsync(10, "rotated-value", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Rotated."));
        uiMock.Setup(u => u.ClearGlobalSecretAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Cleared."));
        uiMock.Setup(u => u.UpsertMachineBindingOverrideAsync(mountUid, "/local/specs", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Override saved."));

        Services.AddSingleton(uiMock.Object);

        var cut = Render<GlobalSandboxCustomizationTab>();
        Assert.Contains(SandboxCustomizationUiConstants.MaskedSecretDisplay, cut.Markup);
        Assert.DoesNotContain(secretSentinel, cut.Markup);
        Assert.Contains(SandboxCustomizationUiConstants.ReadOnlyBadgeLabel, cut.Markup);
        Assert.Empty(cut.FindAll("#global-keyring-unavailable-banner"));

        // Update secret
        cut.Find("#global-secret-update-btn-10").Click();
        cut.Find("#global-secret-update-input-10").Change("rotated-value");
        cut.Find("#global-secret-save-btn-10").Click();
        uiMock.Verify(u => u.SetGlobalSecretAsync(10, "rotated-value", It.IsAny<CancellationToken>()), Times.Once);

        // Clear secret
        cut.Find("#global-secret-clear-btn-10").Click();
        uiMock.Verify(u => u.ClearGlobalSecretAsync(10, It.IsAny<CancellationToken>()), Times.Once);

        // Machine binding override
        cut.Find("#global-override-edit-btn-20").Click();
        cut.Find("#global-override-path-input-20").Change("/local/specs");
        cut.Find("#global-override-save-btn-20").Click();
        uiMock.Verify(u => u.UpsertMachineBindingOverrideAsync(mountUid, "/local/specs", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ShowsKeyringUnavailableBanner_WhenHostKeyringIsUnavailable()
    {
        var uiMock = new Mock<ISandboxCustomizationUiService>();
        uiMock.Setup(u => u.GetGlobalSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlobalSandboxCustomizationSnapshot(false, [], [], []));

        Services.AddSingleton(uiMock.Object);

        var cut = Render<GlobalSandboxCustomizationTab>();
        var banner = cut.Find("#global-keyring-unavailable-banner");
        Assert.Contains("OS Keyring Unavailable", banner.TextContent);
    }

    [Fact]
    public void SupportsGlobalRefInlineEdit_AutoAliasUpdatesOnWorkspaceChange_AndClearsSecretInputOnFailure()
    {
        var ws1 = new SiblingWorkspacePickerItem(1, Guid.NewGuid(), "Alpha", "alpha", true, "/a");
        var ws2 = new SiblingWorkspacePickerItem(2, Guid.NewGuid(), "Beta", "beta", true, "/b");
        var snapshot = new GlobalSandboxCustomizationSnapshot(
            IsKeyringAvailable: true,
            EnvVars:
            [
                new GlobalSandboxEnvVarRow(11, Guid.NewGuid(), "SEC_FAIL", true, null, true, SandboxEnvExposurePolicy.OptIn, false, "Desc", DateTime.UtcNow)
            ],
            ReferenceMounts:
            [
                new GlobalSandboxRefMountRow(22, Guid.NewGuid(), "api-specs", "/workspace/refs/api-specs", SandboxReferenceSourceKind.HostDirectory, null, null, "/old/specs", null, "/old/specs", false, "Missing", "Old desc", DateTime.UtcNow)
            ],
            Workspaces: [ws1, ws2]);

        var uiMock = new Mock<ISandboxCustomizationUiService>();
        uiMock.Setup(u => u.GetGlobalSnapshotAsync(It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        uiMock.Setup(u => u.UpdateGlobalReferenceMountAsync(It.IsAny<UpdateSandboxRefMountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Updated."));
        uiMock.Setup(u => u.SetGlobalSecretAsync(11, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Fail("Keyring write error"));

        Services.AddSingleton(uiMock.Object);

        var cut = Render<GlobalSandboxCustomizationTab>();

        // Global reference mount inline edit
        cut.Find("#global-ref-edit-btn-22").Click();
        cut.Find("#global-ref-edit-alias-22").Change("api-specs-v2");
        cut.Find("#global-ref-edit-path-22").Change("/new/specs");
        cut.Find("#global-ref-edit-desc-22").Change("New desc");
        cut.Find("#global-ref-edit-save-btn-22").Click();
        uiMock.Verify(u => u.UpdateGlobalReferenceMountAsync(
            It.Is<UpdateSandboxRefMountRequest>(r => r.Id == 22 && r.Alias == "api-specs-v2" && r.HostDirectoryPath == "/new/specs" && r.Description == "New desc"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Auto-suggested alias updates when switching dropdown unless manually edited
        cut.Find("#global-ref-kind-select").Change(SandboxReferenceSourceKind.WorkspaceClone.ToString());
        cut.Find("#global-ref-ws-select").Change(ws1.WorkspaceUid.ToString());
        Assert.Equal("alpha", cut.Find("#global-ref-alias-input").GetAttribute("value"));
        cut.Find("#global-ref-ws-select").Change(ws2.WorkspaceUid.ToString());
        Assert.Equal("beta", cut.Find("#global-ref-alias-input").GetAttribute("value"));

        // Secret input is cleared even when save fails
        cut.Find("#global-secret-update-btn-11").Click();
        cut.Find("#global-secret-update-input-11").Change("sensitive-failed-value");
        cut.Find("#global-secret-save-btn-11").Click();
        Assert.Equal(string.Empty, cut.Find("#global-secret-update-input-11").GetAttribute("value"));
    }
}
