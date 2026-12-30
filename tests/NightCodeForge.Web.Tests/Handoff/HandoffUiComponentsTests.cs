using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Core.Tailscale;
using NightCodeForge.Web.Components.Handoff;
using NightCodeForge.Web.Components.Layout;
using NightCodeForge.Web.Components.Pages;
using NightCodeForge.Web.Components.Workspaces;
using NightCodeForge.Web.Services;
using NightCodeForge.Web.Tailscale;

namespace NightCodeForge.Web.Tests.Handoff;

public class HandoffUiComponentsTests : BunitContext
{
    public HandoffUiComponentsTests()
    {
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(NullLogger<PostImportReadinessPanel>.Instance);
        Services.AddSingleton(NullLogger<StandbyModeBanner>.Instance);
    }

    [Fact]
    public void WorkspaceUrlHelper_TreatsHandoffAsNonWorkspaceRoute()
    {
        Assert.True(WorkspaceUrlHelper.IsNonWorkspaceRoute("handoff"));
        Assert.True(WorkspaceUrlHelper.IsNonWorkspaceRoute("/handoff?tab=import"));
        Assert.Equal("/handoff?tab=import", WorkspaceUrlHelper.BuildPath(workspaceId: 42, "/handoff?tab=import"));
        Assert.Equal("Handoff Mode", WorkspaceUrlHelper.GetSectionDisplayName("/handoff?tab=import"));
    }

    [Fact]
    public void WorkspaceEmptyStateHero_RendersImportHandoffCta()
    {
        Services.AddScoped(_ => new WorkspaceStateService());

        var cut = Render<WorkspaceEmptyStateHero>();
        var link = cut.Find("#empty-hero-import-handoff-btn");
        Assert.Equal("/handoff?tab=import", link.GetAttribute("href"));
        Assert.Contains("Import Handoff Bundle", link.TextContent);
    }

    [Fact]
    public void StandbyModeBanner_RendersWhenStandby_AndRequiresConfirmationBeforeReclaim()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf_bunit_standby_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var ownershipStore = new NightCodeForge.Infrastructure.Handoff.FileInstanceOwnershipStore(tempDir);
            ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "my-laptop", "my-desktop");

            var handoffWeb = new Mock<IHandoffWebService>();
            handoffWeb.Setup(h => h.ReclaimOwnership()).Returns(() => ownershipStore.ReclaimOwnership());

            Services.AddSingleton<IInstanceOwnershipStore>(ownershipStore);
            Services.AddSingleton(handoffWeb.Object);

            var cut = Render<StandbyModeBanner>();

            var banner = cut.Find("#global-standby-banner");
            Assert.Contains("my-laptop", banner.TextContent);
            Assert.Equal("/handoff?tab=import", cut.Find("#standby-import-return-link").GetAttribute("href"));

            // Open reclaim modal -> confirm button starts disabled until checkbox is ticked
            cut.Find("#standby-reclaim-open-btn").Click();
            var confirmBtn = cut.Find("#standby-reclaim-confirm-btn");
            Assert.True(confirmBtn.HasAttribute("disabled"));

            cut.Find("#standby-reclaim-confirm-checkbox").Change(true);
            cut.Find("#standby-reclaim-confirm-btn").Click();

            handoffWeb.Verify(h => h.ReclaimOwnership(), Times.Once);
            Assert.Empty(cut.FindAll("#global-standby-banner"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TopNavBar_DisablesResumeButtonWhileInStandby()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf_bunit_topnav_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var ownershipStore = new NightCodeForge.Infrastructure.Handoff.FileInstanceOwnershipStore(tempDir);
            ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "laptop", "desktop");

            var wsRepo = new Mock<IWorkspaceRepository>();
            wsRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
            var ops = new Mock<IOperationsControlService>();
            ops.SetupGet(o => o.IsPaused).Returns(true);
            ops.Setup(o => o.GetDeferredTaskCountAsync(It.IsAny<CancellationToken>())).ReturnsAsync(0);
            var gateway = new Mock<ILlmGatewayService>();
            gateway.SetupGet(g => g.ProviderType).Returns(LlmProviderType.Ollama);

            Services.AddSingleton(wsRepo.Object);
            Services.AddScoped(_ => new WorkspaceStateService());
            Services.AddSingleton(WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
            Services.AddSingleton(ops.Object);
            Services.AddSingleton<IInstanceOwnershipStore>(ownershipStore);
            Services.AddSingleton(gateway.Object);
            Services.AddSingleton(new Mock<IIdeationBacklogService>().Object);
            Services.AddSingleton(NullLogger<TopNavBar>.Instance);

            var cut = Render<TopNavBar>();
            var resumeBtn = cut.Find("#nav-btn-resume-operations");
            Assert.True(resumeBtn.HasAttribute("disabled"));
            Assert.Contains("Standby", resumeBtn.TextContent);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PostImportReadinessPanel_RendersChecksAndDismisses()
    {
        var bannerState = new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP-MAIN",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 2,
            HasLocalRoutingProfiles = false,
            KeptPaused = true
        };
        var checklist = new Mock<IHandoffReadinessChecklistService>();
        checklist.Setup(c => c.GetActiveBannerState()).Returns(bannerState);
        checklist.Setup(c => c.EvaluateChecklistAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffReadinessReport(
                bannerState,
                [
                    new HandoffReadinessCheckItem("Workspaces & WSL2 Mirrors", ReadinessCheckSeverity.Pass, "All 2 verified"),
                    new HandoffReadinessCheckItem("LLM Provider Reachability", ReadinessCheckSeverity.Warning, "Checking endpoint")
                ],
                IsOperationsPaused: true));

        var ops = new Mock<IOperationsControlService>();
        ops.SetupGet(o => o.IsPaused).Returns(true);

        Services.AddSingleton(checklist.Object);
        Services.AddSingleton(Mock.Of<ISandboxCustomizationUiService>());
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(ops.Object);

        var cut = Render<PostImportReadinessPanel>();
        var panel = cut.Find("#post-import-readiness-panel");
        Assert.Contains("DESKTOP-MAIN", panel.TextContent);
        Assert.Contains("Workspaces & WSL2 Mirrors", panel.TextContent);

        cut.Find("#readiness-dismiss-btn").Click();
        checklist.Verify(c => c.DismissBanner(), Times.Once);
        Assert.Empty(cut.FindAll("#post-import-readiness-panel"));
    }

    [Fact]
    public void PostImportReadinessPanel_RendersMissingSecretDeepLinks_AndSavesHostRefBinding()
    {
        var bannerState = new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP-MAIN",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1,
            HasLocalRoutingProfiles = false,
            KeptPaused = true
        };
        var mountUid = Guid.NewGuid();
        var details = new HandoffSandboxReadinessDetails(
            MissingSecrets:
            [
                new HandoffMissingSandboxSecretItem(
                    Guid.NewGuid(),
                    "NUGET_FEED_TOKEN",
                    NightCodeForge.Core.Security.SandboxSecretScope.Workspace,
                    Guid.NewGuid(),
                    WorkspaceId: 7,
                    WorkspaceName: "CoreApp",
                    Description: null,
                    SettingsDeepLink: SandboxCustomizationUiConstants.BuildWorkspaceSettingsDeepLink(7))
            ],
            UnboundHostReferenceMounts:
            [
                new UnboundHostReferenceMountReadinessItem(
                    mountUid,
                    "api-docs",
                    NightCodeForge.Core.Security.SandboxSecretScope.Global,
                    null,
                    null,
                    "/old/path",
                    null,
                    "Directory missing")
            ]);

        var checklist = new Mock<IHandoffReadinessChecklistService>();
        checklist.Setup(c => c.GetActiveBannerState()).Returns(bannerState);
        checklist.Setup(c => c.EvaluateChecklistAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffReadinessReport(
                bannerState,
                [new HandoffReadinessCheckItem(HandoffReadinessChecklistService.SandboxCheckTitle, ReadinessCheckSeverity.Warning, "Action needed")],
                IsOperationsPaused: true,
                SandboxDetails: details));

        var uiSvc = new Mock<ISandboxCustomizationUiService>();
        uiSvc.Setup(u => u.UpsertMachineBindingOverrideAsync(mountUid, "/new/local/docs", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SandboxCustomizationActionResult.Ok("Saved."));

        var ops = new Mock<IOperationsControlService>();
        ops.SetupGet(o => o.IsPaused).Returns(true);

        Services.AddSingleton(checklist.Object);
        Services.AddSingleton(uiSvc.Object);
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(ops.Object);

        var cut = Render<PostImportReadinessPanel>();

        var secretRow = cut.Find("[data-missing-secret='NUGET_FEED_TOKEN']");
        var link = secretRow.QuerySelector("a");
        Assert.NotNull(link);
        Assert.Equal("/w/7/settings?scope=workspace&tab=sandbox-env", link!.GetAttribute("href"));

        var pathInput = cut.Find($"#readiness-ref-path-{mountUid:N}");
        pathInput.Input("/new/local/docs");
        cut.Find($"#readiness-ref-save-{mountUid:N}").Click();

        uiSvc.Verify(u => u.UpsertMachineBindingOverrideAsync(mountUid, "/new/local/docs", null, It.IsAny<CancellationToken>()), Times.Once);
        checklist.Verify(c => c.EvaluateChecklistAsync(It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    [Fact]
    public void HandoffExportTab_ShowsReadinessGateAndTriggersPauseAndDrain()
    {
        var unpausedSnapshot = new HandoffExportPageSnapshot(
            InstanceOwnershipRecord.CreateActive(),
            new HandoffPreflightReport(
                IsReady: false,
                IsPaused: false,
                ActiveWorkerTaskIds: [],
                ProcessingInferenceJobIds: [],
                HasActiveIdeationTurn: false,
                DirtyTaskWorktrees: [],
                Blockers: [new HandoffBlocker(HandoffBlockerCode.OperationsNotPaused, "OperationsControl", "Not paused")]),
            Workspaces:
            [
                new HandoffExportWorkspaceItem(1, Guid.NewGuid(), "CoreRepo", @"C:\repos\core", HandoffWorkspaceGitHealth.Clean, 0, 2, null)
            ],
            Taildrop: new TaildropAvailability(false, false, null, "Offline", []));

        var pausedSnapshot = unpausedSnapshot with
        {
            Preflight = new HandoffPreflightReport(true, true, [], [], false, [], [])
        };

        var handoffWeb = new Mock<IHandoffWebService>();
        var callCount = 0;
        handoffWeb.Setup(h => h.GetExportPageSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => callCount++ == 0 ? unpausedSnapshot : pausedSnapshot);
        handoffWeb.Setup(h => h.PauseAndDrainAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(pausedSnapshot.Preflight);

        Services.AddSingleton(handoffWeb.Object);
        Services.AddSingleton(TestServices.CreateOperationsControlService(isPaused: false));
        Services.AddSingleton(WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);

        var cut = Render<HandoffExportTab>();
        Assert.True(cut.Find("#export-execute-btn").HasAttribute("disabled"));
        cut.Find("#export-pause-drain-btn").Click();

        handoffWeb.Verify(h => h.PauseAndDrainAsync(It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(cut.Find("#export-execute-btn").HasAttribute("disabled"));
    }

    [Fact]
    public void HandoffImportTab_ShowsTargetClassificationSchemaGuidanceAndAutoBind()
    {
        var wsUid = Guid.NewGuid();
        var bundlePath = Path.Combine(Path.GetTempPath(), "sample.ncf-handoff");
        var manifest = new HandoffManifest
        {
            BundleId = Guid.NewGuid(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            SourceMachineName = "DESKTOP-DEV",
            ApplicationVersion = "0.1.0",
            LatestEfMigrationId = "20261210_Future",
            SourcePaused = true,
            HasLocalRoutingProfiles = true,
            Workspaces =
            [
                new HandoffWorkspaceManifest { Uid = wsUid, Name = "App", SourceRepoFolderName = "app" }
            ]
        };

        var incompatiblePlan = new HandoffImportPlanSnapshot(
            bundlePath,
            new HandoffImportPlan(
                manifest,
                new TargetDatabaseClassification(TargetDatabaseState.NoDatabase, "db", 0, 0, InstanceOwnershipState.Active, false),
                [new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.Unresolved, null)],
                IsSchemaCompatible: false,
                SchemaCompatibilityError: "Schema mismatch"),
            [
                new HandoffImportWorkspaceRow(manifest.Workspaces[0], new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.Unresolved, null), "", false, null, false, false, false, 0)
            ],
            new MachineBindingsDocument(),
            DefaultWslDistribution: "Ubuntu");

        var compatiblePlan = new HandoffImportPlanSnapshot(
            bundlePath,
            new HandoffImportPlan(
                manifest,
                new TargetDatabaseClassification(TargetDatabaseState.NonEmptyDatabase, "db", 2, 5, InstanceOwnershipState.Active, true),
                [new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.CreateAndCloneFromBundle, new WorkspaceMachineBinding { RepositoryPath = @"D:\Repos\app" })],
                IsSchemaCompatible: true,
                SchemaCompatibilityError: null),
            [
                new HandoffImportWorkspaceRow(manifest.Workspaces[0], new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.CreateAndCloneFromBundle, new WorkspaceMachineBinding { RepositoryPath = @"D:\Repos\app" }), @"D:\Repos\app", true, "Ubuntu", false, false, false, 0)
            ],
            new MachineBindingsDocument(),
            DefaultWslDistribution: "Ubuntu");

        var handoffWeb = new Mock<IHandoffWebService>();
        handoffWeb.SetupGet(h => h.IsSupervisedByLauncher).Returns(true);
        handoffWeb.Setup(h => h.PlanImportAsync(bundlePath, It.IsAny<string?>(), false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(incompatiblePlan);
        handoffWeb.Setup(h => h.PlanImportAsync(bundlePath, @"D:\Repos", true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(compatiblePlan);

        Services.AddSingleton(handoffWeb.Object);

        var cut = Render<HandoffImportTab>();
        cut.Find("#import-bundle-path-input").Input(bundlePath);
        cut.Find("#import-inspect-path-btn").Click();

        // Schema mismatch displays Maintenance Hub upgrade guidance
        Assert.Contains("Upgrade All Components", cut.Find("#import-schema-mismatch-guidance").TextContent);
        Assert.Contains("Fresh / Empty Instance", cut.Find("#import-classification-banner").TextContent);

        // Auto-Bind All resolves path and shows Active Non-Empty overwrite warning + Local Routing notice
        cut.Find("#import-default-repo-root").Change(@"D:\Repos");
        cut.Find("#import-autobind-all-btn").Click();

        Assert.Contains("Active Non-Empty Instance Warning", cut.Find("#import-classification-banner").TextContent);
        Assert.NotNull(cut.Find("#import-routing-override-notice"));
        Assert.True(cut.Find("#import-execute-btn").HasAttribute("disabled"));

        cut.Find("#import-confirm-overwrite-checkbox").Change(true);
        Assert.False(cut.Find("#import-execute-btn").HasAttribute("disabled"));
    }

    [Fact]
    public void HandoffPage_SyncsQueryTab_AndResetsToExportWhenQueryOmitted()
    {
        var handoffWeb = new Mock<IHandoffWebService>();
        handoffWeb.Setup(h => h.GetExportPageSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffExportPageSnapshot(
                InstanceOwnershipRecord.CreateActive(),
                new HandoffPreflightReport(true, true, [], [], false, [], []),
                [],
                new TaildropAvailability(false, false, null, "Offline", [])));

        Services.AddSingleton(handoffWeb.Object);
        Services.AddSingleton(TestServices.CreateOperationsControlService(isPaused: true));
        Services.AddSingleton(WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object));
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/handoff?tab=import");

        var cut = Render<NightCodeForge.Web.Components.Pages.Handoff>();
        Assert.NotNull(cut.Find("#handoff-import-tab"));

        // Navigating to /handoff with null Tab must switch back to Export
        nav.NavigateTo("http://localhost/handoff");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("#handoff-export-tab")));

        // Clicking Import tab button updates Navigation URI
        cut.Find("#handoff-tab-import-btn").Click();
        Assert.EndsWith("/handoff?tab=import", nav.Uri, StringComparison.Ordinal);
        Assert.NotNull(cut.Find("#handoff-import-tab"));
    }

    [Fact]
    public void HandoffExportTab_HandlesLoadError_TaildropAvailability_LiveRefresh_AndConfirmationCard()
    {
        var wsUid = Guid.NewGuid();
        var opsMock = new Mock<IOperationsControlService>();
        opsMock.SetupGet(o => o.IsPaused).Returns(true);
        var workerState = WorkerStateTestHelper.Create(new Mock<IOperationsTelemetryService>().Object);

        var handoffWeb = new Mock<IHandoffWebService>();
        var attempt = 0;
        handoffWeb.Setup(h => h.GetExportPageSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (attempt++ == 0)
                {
                    throw new InvalidOperationException("Initial preflight probe failed");
                }

                return new HandoffExportPageSnapshot(
                    InstanceOwnershipRecord.CreateActive(),
                    new HandoffPreflightReport(true, true, [], [], false, [], []),
                    [
                        new HandoffExportWorkspaceItem(1, wsUid, "BrokenRepo", @"C:\missing", HandoffWorkspaceGitHealth.MissingOrInvalid, 0, 0, "Missing dir")
                    ],
                    new TaildropAvailability(false, false, null, "Tailscale offline", []));
            });

        handoffWeb.Setup(h => h.ExportAsync(It.IsAny<HandoffWebExportRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffWebExportResult(
                new HandoffExportResult(
                    @"C:\exports\bundle.ncf-handoff",
                    Guid.NewGuid(),
                    "deadbeef",
                    2_147_483_648,
                    new HandoffManifest(),
                    EnteredStandby: true),
                "/api/handoff/bundles/123",
                TaildropTargetPeer: null,
                TailscaleRouteReleased: false));

        Services.AddSingleton(handoffWeb.Object);
        Services.AddSingleton(opsMock.Object);
        Services.AddSingleton(workerState);
        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);

        var cut = Render<HandoffExportTab>();
        // Initial load error renders #export-error-banner and Retry button
        Assert.Contains("Initial preflight probe failed", cut.Find("#export-error-banner").TextContent);
        cut.Find("#export-retry-load-btn").Click();

        // Unavailable workspace uses badge-crimson
        var badge = cut.Find(".forge-badge.badge-crimson");
        Assert.Contains("Unavailable", badge.TextContent);

        // Switching to Taildrop when unavailable disables export button
        cut.Find("#delivery-mode-taildrop").Change(true);
        Assert.True(cut.Find("#export-execute-btn").HasAttribute("disabled"));

        // Switch back to LocalDownload and execute export -> confirmation card stays visible with GB formatting
        cut.Find("#delivery-mode-local").Change(true);
        cut.Find("#export-execute-btn").Click();
        var confirmCard = cut.Find("#export-confirmation-card");
        Assert.Contains($"{2.0:F2} GB", confirmCard.TextContent);
        Assert.DoesNotContain("released Tailscale svc:ncf route", confirmCard.TextContent);

        // External operations change triggers live refresh
        opsMock.Raise(o => o.OnOperationsStateChanged += null, true);
        handoffWeb.Verify(h => h.GetExportPageSnapshotAsync(It.IsAny<CancellationToken>()), Times.AtLeast(4));
    }

    [Fact]
    public void HandoffImportTab_ToleratesJsDisconnectOnRestart_RevalidatesDirtyManualPath_AndHandlesManualRestart()
    {
        var wsUid = Guid.NewGuid();
        var bundlePath = Path.Combine(Path.GetTempPath(), "ui-import.ncf-handoff");
        var manifest = new HandoffManifest
        {
            BundleId = Guid.NewGuid(),
            CreatedAtUtc = DateTimeOffset.UtcNow,
            SourceMachineName = "DESKTOP-UI",
            ApplicationVersion = "0.1.0",
            LatestEfMigrationId = "20261210_Init",
            SourcePaused = true,
            Workspaces = [new HandoffWorkspaceManifest { Uid = wsUid, Name = "App", SourceRepoFolderName = "app" }]
        };

        var cleanStandbyPlan = new HandoffImportPlanSnapshot(
            bundlePath,
            new HandoffImportPlan(
                manifest,
                new TargetDatabaseClassification(TargetDatabaseState.NonEmptyDatabase, "db", 1, 2, InstanceOwnershipState.Standby, false),
                [new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.Unresolved, null, "Unresolved")],
                IsSchemaCompatible: true,
                SchemaCompatibilityError: null),
            [
                new HandoffImportWorkspaceRow(manifest.Workspaces[0], new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.Unresolved, null, "Unresolved"), "", false, null, false, false, false, 0)
            ],
            new MachineBindingsDocument(),
            DefaultWslDistribution: null);

        var dirtyManualPlan = new HandoffImportPlanSnapshot(
            bundlePath,
            new HandoffImportPlan(
                manifest,
                new TargetDatabaseClassification(TargetDatabaseState.NonEmptyDatabase, "db", 1, 2, InstanceOwnershipState.Standby, false),
                [new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.ManualOverride, new WorkspaceMachineBinding { RepositoryPath = @"C:\dirty-repo" })],
                IsSchemaCompatible: true,
                SchemaCompatibilityError: null),
            [
                new HandoffImportWorkspaceRow(manifest.Workspaces[0], new HandoffWorkspaceBindingPlan(wsUid, "App", HandoffWorkspaceBindingResolutionKind.ManualOverride, new WorkspaceMachineBinding { RepositoryPath = @"C:\dirty-repo" }), @"C:\dirty-repo", false, null, true, true, true, 3)
            ],
            new MachineBindingsDocument(),
            DefaultWslDistribution: null);

        var handoffWeb = new Mock<IHandoffWebService>();
        handoffWeb.SetupGet(h => h.IsSupervisedByLauncher).Returns(true);
        handoffWeb.Setup(h => h.PlanImportAsync(bundlePath, null, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(cleanStandbyPlan);
        handoffWeb.Setup(h => h.PlanImportAsync(bundlePath, null, false, It.Is<IReadOnlyDictionary<Guid, WorkspaceMachineBinding>>(d => d != null && d.ContainsKey(wsUid)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dirtyManualPlan);
        handoffWeb.Setup(h => h.ExecuteImportAsync(It.IsAny<HandoffWebImportRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffWebImportExecutionResult(
                new HandoffImportResult(manifest.BundleId, manifest, cleanStandbyPlan.Plan.DatabaseClassification, new Dictionary<Guid, WorkspaceMachineBinding>(), false, "staged.db", null),
                HandoffImportRestartOutcome.SupervisedAutoRestart,
                "marker.json",
                "boot-123"));

        JSInterop.SetupVoid("NightCodeForge.waitForRestartAndReload", _ => true)
            .SetException(new JSDisconnectedException("Simulated SignalR disconnect during shutdown"));

        Services.AddSingleton(handoffWeb.Object);
        var cut = Render<HandoffImportTab>();

        cut.Find("#import-bundle-path-input").Input(bundlePath);
        cut.Find("#import-inspect-path-btn").Click();

        Assert.Contains("Standby Return Handoff", cut.Find("#import-classification-banner").TextContent);
        Assert.NotNull(cut.Find(".forge-badge.badge-crimson"));

        // Manual path edit + Re-validate dynamically surfaces #import-allow-dirty-target-checkbox
        cut.Find($"#import-repo-path-{wsUid:N}").Input(@"C:\dirty-repo");
        cut.Find("#import-revalidate-bindings-btn").Click();
        Assert.NotNull(cut.Find("#import-allow-dirty-target-checkbox"));
        cut.Find("#import-allow-dirty-target-checkbox").Change(true);

        // Execute supervised import -> JSDisconnectedException must NOT render #import-error-banner
        cut.Find("#import-execute-btn").Click();
        Assert.NotNull(cut.Find("#handoff-restarting-overlay"));
        Assert.Empty(cut.FindAll("#import-error-banner"));

        // Unsupervised ManualRestartRequired path
        handoffWeb.SetupGet(h => h.IsSupervisedByLauncher).Returns(false);
        handoffWeb.Setup(h => h.ExecuteImportAsync(It.IsAny<HandoffWebImportRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HandoffWebImportExecutionResult(
                new HandoffImportResult(manifest.BundleId, manifest, cleanStandbyPlan.Plan.DatabaseClassification, new Dictionary<Guid, WorkspaceMachineBinding>(), false, "staged.db", null),
                HandoffImportRestartOutcome.ManualRestartRequired,
                "C:\\marker.json",
                "boot-123"));

        var manualCut = Render<HandoffImportTab>();
        manualCut.Find("#import-bundle-path-input").Input(bundlePath);
        manualCut.Find("#import-inspect-path-btn").Click();
        manualCut.Find($"#import-repo-path-{wsUid:N}").Input(@"C:\dirty-repo");
        manualCut.Find("#import-revalidate-bindings-btn").Click();
        manualCut.Find("#import-execute-btn").Click();

        Assert.Contains("Manual Restart Required", manualCut.Find("#import-manual-restart-banner").TextContent);
    }

    [Fact]
    public void StandbyModeBanner_HandlesReclaimException_AndClosesModalOnExternalActive()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"ncf_bunit_err_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var ownershipStore = new NightCodeForge.Infrastructure.Handoff.FileInstanceOwnershipStore(tempDir);
            ownershipStore.TransitionToStandby(Guid.NewGuid(), DateTimeOffset.UtcNow, "peer", "src");

            var handoffWeb = new Mock<IHandoffWebService>();
            handoffWeb.Setup(h => h.ReclaimOwnership()).Throws(new IOException("Lock error"));

            Services.AddSingleton<IInstanceOwnershipStore>(ownershipStore);
            Services.AddSingleton(handoffWeb.Object);

            var bannerCut = Render<StandbyModeBanner>();
            bannerCut.Find("#standby-reclaim-open-btn").Click();
            Assert.NotNull(bannerCut.Find("#standby-reclaim-modal-backdrop"));
            bannerCut.Find("#standby-reclaim-confirm-checkbox").Change(true);
            bannerCut.Find("#standby-reclaim-confirm-btn").Click();

            // Exception handled without crashing circuit; modal stays open, then closes automatically on external Reclaim
            Assert.NotNull(bannerCut.Find("#standby-reclaim-modal-backdrop"));
            ownershipStore.ReclaimOwnership();
            Assert.Empty(bannerCut.FindAll("#standby-reclaim-modal-backdrop"));
            Assert.Empty(bannerCut.FindAll("#global-standby-banner"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PostImportReadinessPanel_HandlesProbeExceptionGracefully_AndDismisses()
    {
        var bannerState = new HandoffPostImportBannerState
        {
            BundleId = Guid.NewGuid(),
            SourceMachineName = "DESKTOP",
            ImportedAtUtc = DateTimeOffset.UtcNow,
            WorkspaceCount = 1
        };
        var checklist = new Mock<IHandoffReadinessChecklistService>();
        checklist.Setup(c => c.GetActiveBannerState()).Returns(bannerState);
        checklist.Setup(c => c.EvaluateChecklistAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Probe failure"));

        Services.AddSingleton<IInstanceOwnershipStore>(StaticActiveInstanceOwnershipStore.Instance);
        Services.AddSingleton(checklist.Object);
        Services.AddSingleton(Mock.Of<ISandboxCustomizationUiService>());
        Services.AddSingleton(TestServices.CreateOperationsControlService(isPaused: true));

        var panelCut = Render<PostImportReadinessPanel>();
        Assert.NotNull(panelCut.Find("#post-import-readiness-panel"));
        panelCut.Find("#readiness-dismiss-btn").Click();
        Assert.Empty(panelCut.FindAll("#post-import-readiness-panel"));
    }
}
