using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Components.Settings;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests.Components;

public sealed class WorkspaceSandboxCustomizationTabTests : BunitContext
{
    public WorkspaceSandboxCustomizationTabTests()
    {
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<WorkspaceSandboxCustomizationTab>.Instance);
    }

    [Fact]
    public void RendersGlobalBindings_SiblingPickerWithoutRwOption_EffectivePreview_AndRecreateButton()
    {
        var siblingUid = Guid.NewGuid();
        var snapshot = new WorkspaceSandboxCustomizationSnapshot(
            WorkspaceId: 5,
            WorkspaceUid: Guid.NewGuid(),
            WorkspaceName: "PrimaryApp",
            ExecutionMode: ExecutionMode.ContainerSandbox,
            IsKeyringAvailable: true,
            GlobalEnvBindings:
            [
                new WorkspaceGlobalEnvBindingRow(
                    new GlobalSandboxEnvVarRow(1, Guid.NewGuid(), "GLOBAL_OPT_IN", true, null, true, SandboxEnvExposurePolicy.OptIn, false, "Token", DateTime.UtcNow),
                    SandboxEnvVarBindingStatus.OptedOut,
                    IsEnabledForWorkspace: false,
                    HasExplicitBinding: false,
                    IsOverriddenByWorkspaceLocal: false,
                    WorkspaceOverrideId: null)
            ],
            LocalEnvVars:
            [
                new WorkspaceLocalEnvVarRow(2, Guid.NewGuid(), "LOCAL_URL", false, "https://localhost", false, true, false, "URL", DateTime.UtcNow)
            ],
            ReferenceMounts:
            [
                new WorkspaceRefMountRow(null, 3, Guid.NewGuid(), "shared-lib", null, "/workspace/refs/shared-lib", SandboxReferenceSourceKind.WorkspaceClone, false, siblingUid, "SharedLib", null, null, "/home/user/clone", true, "Working clone ready", null, DateTime.UtcNow)
            ],
            SiblingWorkspaces:
            [
                new SiblingWorkspacePickerItem(9, siblingUid, "SharedLib", "shared-lib", true, "/home/user/clone")
            ],
            AvailableGlobalReferences: [],
            Preview: new EffectiveSandboxPreview(
                StandardEnvVars:
                [
                    new EffectiveEnvVarPreviewItem("GLOBAL_OPT_IN", true, true, false),
                    new EffectiveEnvVarPreviewItem("LOCAL_URL", false, false, false)
                ],
                IdeationEnvVars:
                [
                    new EffectiveEnvVarPreviewItem("LOCAL_URL", false, false, false)
                ],
                ActiveMounts:
                [
                    new EffectiveRefMountPreviewItem("shared-lib", "/workspace/refs/shared-lib", SandboxReferenceSourceKind.WorkspaceClone, false, true)
                ]));

        var uiMock = new Mock<ISandboxCustomizationUiService>();
        uiMock.Setup(u => u.GetWorkspaceSnapshotAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        uiMock.Setup(u => u.SetWorkspaceGlobalEnvBindingAsync(5, 1, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Opted in."));
        uiMock.Setup(u => u.RecreateWorkspaceSandboxAsync(5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Recreated."));

        Services.AddSingleton(uiMock.Object);

        var cut = Render<WorkspaceSandboxCustomizationTab>(p => p.Add(x => x.WorkspaceId, 5));

        // Sibling picker includes SharedLib, excludes PrimaryApp, and exposes NO :rw option
        var siblingOptions = cut.Find("#ws-sibling-select").TextContent;
        Assert.Contains("SharedLib", siblingOptions);
        Assert.DoesNotContain("PrimaryApp", siblingOptions);
        Assert.DoesNotContain(":rw", cut.Markup, StringComparison.OrdinalIgnoreCase);

        // Effective preview distinguishes Standard vs Ideation (-ro) and notes Triage/Nightwatch
        var stdCard = cut.Find("#ws-preview-standard-card").TextContent;
        var ideaCard = cut.Find("#ws-preview-ideation-card").TextContent;
        Assert.Contains("GLOBAL_OPT_IN", stdCard);
        Assert.Contains("LOCAL_URL", stdCard);
        Assert.DoesNotContain("GLOBAL_OPT_IN", ideaCard);
        Assert.Contains("LOCAL_URL", ideaCard);
        Assert.Contains("-triage-ro", cut.Find("#ws-effective-preview-section").TextContent);
        Assert.Contains("SystemNightwatch", cut.Find("#ws-effective-preview-section").TextContent);

        // Opt-in toggle and Apply & Recreate button call UI service
        cut.Find("#ws-global-toggle-btn-1").Click();
        uiMock.Verify(u => u.SetWorkspaceGlobalEnvBindingAsync(5, 1, true, It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("#ws-sandbox-recreate-btn").Click();
        uiMock.Verify(u => u.RecreateWorkspaceSandboxAsync(5, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void DisplaysInlineValidationError_WhenAddingReservedEnvVar()
    {
        var snapshot = new WorkspaceSandboxCustomizationSnapshot(
            WorkspaceId: 8,
            WorkspaceUid: Guid.NewGuid(),
            WorkspaceName: "Repo8",
            ExecutionMode: ExecutionMode.BareHost,
            IsKeyringAvailable: true,
            GlobalEnvBindings: [],
            LocalEnvVars: [],
            ReferenceMounts: [],
            SiblingWorkspaces: [],
            AvailableGlobalReferences: [],
            Preview: new EffectiveSandboxPreview([], [], []));

        var uiMock = new Mock<ISandboxCustomizationUiService>();
        uiMock.Setup(u => u.GetWorkspaceSnapshotAsync(8, It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        uiMock.Setup(u => u.CreateWorkspaceEnvVarAsync(8, It.IsAny<CreateSandboxEnvVarRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Fail("Environment variable 'PATH' is reserved and cannot be overridden."));

        Services.AddSingleton(uiMock.Object);

        var cut = Render<WorkspaceSandboxCustomizationTab>(p => p.Add(x => x.WorkspaceId, 8));
        Assert.True(cut.Find("#ws-sandbox-recreate-btn").HasAttribute("disabled"));

        cut.Find("#ws-env-name-input").Input("PATH");
        cut.Find("#ws-env-value-input").Input("/bad");
        cut.Find("#ws-env-add-btn").Click();

        var err = cut.Find("#ws-env-form-error");
        Assert.Contains("reserved", err.TextContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkspaceSwitch_ResetsTransientFormsAndSecretBuffers_AndSupportsInlineEdits()
    {
        var sibling1 = new SiblingWorkspacePickerItem(11, Guid.NewGuid(), "LibA", "lib-a", true, "/liba");
        var sibling2 = new SiblingWorkspacePickerItem(12, Guid.NewGuid(), "LibB", "lib-b", true, "/libb");

        var ws1Snapshot = new WorkspaceSandboxCustomizationSnapshot(
            WorkspaceId: 1,
            WorkspaceUid: Guid.NewGuid(),
            WorkspaceName: "WsOne",
            ExecutionMode: ExecutionMode.BareHost,
            IsKeyringAvailable: true,
            GlobalEnvBindings:
            [
                new WorkspaceGlobalEnvBindingRow(
                    new GlobalSandboxEnvVarRow(101, Guid.NewGuid(), "GLOBAL_SEC", true, null, true, SandboxEnvExposurePolicy.OptIn, false, "Global secret", DateTime.UtcNow),
                    SandboxEnvVarBindingStatus.OptedOut,
                    false, false, false, null)
            ],
            LocalEnvVars:
            [
                new WorkspaceLocalEnvVarRow(201, Guid.NewGuid(), "LOCAL_CFG", false, "v1", false, true, false, "desc", DateTime.UtcNow)
            ],
            ReferenceMounts:
            [
                new WorkspaceRefMountRow(null, 301, Guid.NewGuid(), "docs-local", null, "/workspace/refs/docs-local", SandboxReferenceSourceKind.HostDirectory, false, null, null, "/docs/v1", null, "/docs/v1", false, "Missing", "old", DateTime.UtcNow),
                new WorkspaceRefMountRow(401, 302, Guid.NewGuid(), "shared-alias", "shared", "/workspace/refs/shared-alias", SandboxReferenceSourceKind.HostDirectory, true, null, null, "/shared", null, "/shared", true, "Found", "gdesc", DateTime.UtcNow)
            ],
            SiblingWorkspaces: [sibling1, sibling2],
            AvailableGlobalReferences: [],
            Preview: new EffectiveSandboxPreview([], [], []));

        var ws2Snapshot = ws1Snapshot with { WorkspaceId = 2, WorkspaceUid = Guid.NewGuid(), WorkspaceName = "WsTwo" };

        var uiMock = new Mock<ISandboxCustomizationUiService>();
        uiMock.Setup(u => u.GetWorkspaceSnapshotAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(ws1Snapshot);
        uiMock.Setup(u => u.GetWorkspaceSnapshotAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(ws2Snapshot);
        uiMock.Setup(u => u.UpdateWorkspaceEnvVarAsync(1, It.IsAny<UpdateSandboxEnvVarRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Updated."));
        uiMock.Setup(u => u.UpdateWorkspaceReferenceMountAsync(1, It.IsAny<UpdateSandboxRefMountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Updated."));
        uiMock.Setup(u => u.UpdateGlobalReferenceBindingAsync(1, 302, "shared-v2", "new gdesc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Updated."));
        uiMock.Setup(u => u.CreateWorkspaceEnvVarAsync(1, It.Is<CreateSandboxEnvVarRequest>(r => r.Name == "GLOBAL_SEC"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Fail("Override failed"));

        Services.AddSingleton(uiMock.Object);

        var cut = Render<WorkspaceSandboxCustomizationTab>(p => p.Add(x => x.WorkspaceId, 1));

        // 1. Inline edit workspace-local env var
        cut.Find("#ws-env-edit-btn-201").Click();
        cut.Find("#ws-env-edit-name-201").Change("LOCAL_CFG_V2");
        cut.Find("#ws-env-edit-value-201").Change("v2");
        cut.Find("#ws-env-edit-save-btn-201").Click();
        uiMock.Verify(u => u.UpdateWorkspaceEnvVarAsync(1, It.Is<UpdateSandboxEnvVarRequest>(r => r.Id == 201 && r.Name == "LOCAL_CFG_V2" && r.PlainValue == "v2"), It.IsAny<CancellationToken>()), Times.Once);

        // 2. Inline edit local ref mount
        cut.Find("#ws-ref-edit-btn-301").Click();
        cut.Find("#ws-ref-edit-alias-301").Change("docs-v2");
        cut.Find("#ws-ref-edit-path-301").Change("/docs/v2");
        cut.Find("#ws-ref-edit-save-btn-301").Click();
        uiMock.Verify(u => u.UpdateWorkspaceReferenceMountAsync(1, It.Is<UpdateSandboxRefMountRequest>(r => r.Id == 301 && r.Alias == "docs-v2" && r.HostDirectoryPath == "/docs/v2"), It.IsAny<CancellationToken>()), Times.Once);

        // 3. Inline edit attached global ref binding
        cut.Find("#ws-ref-edit-btn-302").Click();
        cut.Find("#ws-ref-edit-alias-302").Change("shared-v2");
        cut.Find("#ws-ref-edit-desc-302").Change("new gdesc");
        cut.Find("#ws-ref-edit-save-btn-302").Click();
        uiMock.Verify(u => u.UpdateGlobalReferenceBindingAsync(1, 302, "shared-v2", "new gdesc", It.IsAny<CancellationToken>()), Times.Once);

        // 4. Global secret override supports AllowInReadOnlyIdeation, shows inline error, and clears password input on failure
        cut.Find("#ws-global-override-btn-101").Click();
        cut.Find("#ws-global-override-value-101").Change("override-secret");
        cut.Find("#ws-global-override-ideation-101").Change(true);
        cut.Find("#ws-global-override-save-btn-101").Click();
        Assert.Contains("Override failed", cut.Find("#ws-global-override-error-101").TextContent);
        Assert.Equal(string.Empty, cut.Find("#ws-global-override-value-101").GetAttribute("value"));

        // 5. Dirty secret input & auto-suggested alias reset cleanly on WorkspaceId switch
        cut.Find("#ws-env-is-secret-toggle").Change(true);
        cut.Find("#ws-env-name-input").Input("TEMP_SECRET");
        cut.Find("#ws-env-value-input").Input("lingering-secret");
        cut.Find("#ws-sibling-select").Change(sibling1.WorkspaceUid.ToString());
        Assert.Equal("lib-a", cut.Find("#ws-sibling-alias-input").GetAttribute("value"));
        cut.Find("#ws-sibling-select").Change(sibling2.WorkspaceUid.ToString());
        Assert.Equal("lib-b", cut.Find("#ws-sibling-alias-input").GetAttribute("value"));

        cut.Render(p => p.Add(x => x.WorkspaceId, 2));
        Assert.Equal(string.Empty, cut.Find("#ws-env-name-input").GetAttribute("value"));
        Assert.Equal(string.Empty, cut.Find("#ws-env-value-input").GetAttribute("value"));
        Assert.Empty(cut.FindAll("#ws-global-override-error-101"));
    }
}
