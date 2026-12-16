using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Capture;

/// <summary>
/// Provides the built-in default 9-shot website catalog and standard HiDPI viewport profiles
/// used when <c>--shots</c> is omitted.
/// </summary>
public static class DefaultShowcaseShotCatalog
{
    public const string DesktopViewportName = "desktop";
    public const string MobileViewportName = "mobile";

    public static readonly IReadOnlyDictionary<string, ShowcaseViewportProfile> DefaultViewports =
        new Dictionary<string, ShowcaseViewportProfile>(StringComparer.OrdinalIgnoreCase)
        {
            [DesktopViewportName] = new(Width: 1920, Height: 1080, DeviceScaleFactor: 2.0, IsMobile: false, HasTouch: false),
            [MobileViewportName] = new(Width: 390, Height: 844, DeviceScaleFactor: 2.0, IsMobile: true, HasTouch: true)
        };

    public static ShowcaseShotManifest CreateDefaultManifest()
    {
        var desktopOnly = new[] { new ShowcaseViewportSpec(DesktopViewportName, null) };
        var desktopAndMobile = new[]
        {
            new ShowcaseViewportSpec(DesktopViewportName, null),
            new ShowcaseViewportSpec(MobileViewportName, null)
        };

        return new ShowcaseShotManifest
        {
            Viewports = DefaultViewports,
            ReducedMotion = true,
            HideCarets = true,
            DefaultStabilizeMs = ShowcaseCliConstants.DefaultStabilizeMs,
            Shots =
            [
                new ShowcaseShotDefinition
                {
                    Id = "home-overview",
                    Route = "/",
                    Viewports = desktopAndMobile,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = ".home-dashboard"
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "backlog-kanban",
                    Route = $"/w/{ShowcaseBundleTokenResolver.TokenWorkspaceId}/backlog",
                    Viewports = desktopAndMobile,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = ".kanban-board-container"
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "backlog-dag",
                    Route = $"/w/{ShowcaseBundleTokenResolver.TokenWorkspaceId}/backlog",
                    Viewports = desktopOnly,
                    Actions =
                    [
                        new ShowcaseShotAction
                        {
                            Type = ShowcaseShotActionType.Click,
                            Selector = "button.view-toggle-btn:has-text('Visual DAG')",
                            WaitUntilVisibleSelector = ".dag-visualizer-container svg.dag-svg"
                        }
                    ],
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = ".dag-visualizer-container svg.dag-svg",
                        StabilizeMs = 350
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "review-room",
                    Route = $"/w/{ShowcaseBundleTokenResolver.TokenWorkspaceId}/review/{ShowcaseBundleTokenResolver.TokenReadyTaskId}",
                    Viewports = desktopOnly,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = "#review-header-section"
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "question-inbox",
                    Route = "/inbox",
                    Viewports = desktopAndMobile,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = "#inbox-question-grid"
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "task-inspector",
                    Route = $"/w/{ShowcaseBundleTokenResolver.TokenWorkspaceId}/inspector/{ShowcaseBundleTokenResolver.TokenRunningTaskId}",
                    Viewports = desktopOnly,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = "#task-inspector-toolbar"
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "monitoring-live",
                    Route = "/monitoring",
                    Viewports = desktopOnly,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = PlaywrightCaptureRunner.SignalRBadgeSelector
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "dev-queue",
                    Route = "/dev-queue",
                    Viewports = desktopOnly,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = ".devqueue-container"
                    }
                },
                new ShowcaseShotDefinition
                {
                    Id = "ideation-chat",
                    Route = $"/w/{ShowcaseBundleTokenResolver.TokenWorkspaceId}/ideation",
                    Viewports = desktopOnly,
                    Capture = new ShowcaseCaptureSpec
                    {
                        Mode = ShowcaseCaptureMode.Viewport,
                        WaitForSelector = ".ideation-page-layout"
                    }
                }
            ]
        };
    }
}
