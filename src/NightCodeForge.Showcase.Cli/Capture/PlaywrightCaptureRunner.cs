using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Playwright;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Capture;

/// <summary>
/// Executes a <see cref="ShowcaseShotManifest"/> against a running showcase web host via Playwright Chromium,
/// enforcing Blazor circuit readiness, SignalR settlement, zero-error gating, and HiDPI PNG/WebP/JPEG export.
/// </summary>
public static class PlaywrightCaptureRunner
{
    private const int MinTimeoutMs = 5_000;
    private const int HeadedSlowMoMs = 50;
    private const int ClickRetryIntervalMs = 350;
    private const int PerClickAttemptTimeoutMs = 2_000;
    private const int BlazorCircuitSettleMs = 350;
    private const int LoaderPollIntervalMs = 150;
    private const int DefaultWaitMsActionDuration = 250;
    private const int DefaultJpegQuality = 90;
    private const int DefaultWebpQuality = 92;
    private const int HttpServerErrorMinStatus = 500;
    private const string DefaultImageExtension = ".png";
    private const string WebpExtension = ".webp";
    private const string JpgExtension = ".jpg";
    private const string JpegExtension = ".jpeg";
    private const string ViewportPlaceholder = "{viewport}";
    private const string RootLayoutSelector = ".forge-layout";
    internal const string SignalRBadgeSelector = "#signalr-connection-badge";
    private const string SignalRLiveText = "SignalR Live";
    private const string CdpCaptureMethod = "Page.captureScreenshot";

    private static readonly string[] TransientLoadingSelectors =
    [
        ".backlog-loading-state",
        "#review-loading-state",
        "#inbox-loading",
        ".timeline-loading-state",
        ".gs-loading-state",
        ".wf-loading-state",
        ".spinner-pulse"
    ];

    private static readonly string[] ForbiddenVisibleSelectors =
    [
        ".forge-error-boundary",
        "#blazor-error-ui",
        "#components-reconnect-modal",
        "#backlog-paused-banner",
        "#dev-queue-paused-banner",
        "#gamer-mode-paused-card"
    ];

    public static async Task<ShowcaseCaptureReport> CaptureAsync(
        string baseUrl,
        string bundleDirectory,
        string outputDirectory,
        ShowcaseShotManifest manifest,
        ShowcaseBundleTokens tokens,
        bool headed,
        int timeoutSeconds,
        Action<string> logInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(logInfo);

        ShowcaseShotManifestLoader.ValidateManifest(manifest);

        var fullOutDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutDir);

        var timeoutMs = (int)Math.Clamp((long)timeoutSeconds * 1000L, MinTimeoutMs, 3_600_000L);
        var entries = new List<ShowcaseCapturedShotEntry>();
        var outputComparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seenOutputPaths = new HashSet<string>(outputComparison);

        using var playwright = await Playwright.CreateAsync().ConfigureAwait(false);
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = !headed,
            SlowMo = headed ? HeadedSlowMoMs : null
        }).ConfigureAwait(false);

        var viewportProfiles = BuildViewportLookup(manifest);

        foreach (var shot in manifest.Shots)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var resolvedRoute = ShowcaseBundleTokenResolver.SubstituteRoute(shot.Route, tokens);
            var targetViewports = shot.Viewports.Count > 0
                ? shot.Viewports
                : [new ShowcaseViewportSpec(DefaultShowcaseShotCatalog.DesktopViewportName, null)];

            foreach (var viewportSpec in targetViewports)
            {
                var profile = ResolveViewportProfile(viewportSpec, viewportProfiles);
                var viewportName = viewportSpec.Name;
                var (outputRelative, outputPath) = ResolveAndValidateOutputPath(
                    fullOutDir,
                    shot,
                    viewportName,
                    targetViewports.Count > 1);

                if (!seenOutputPaths.Add(outputPath))
                {
                    throw new ShowcaseCliException(
                        $"Output path collision in shot '{shot.Id}' ({viewportName}): '{outputPath}' is already targeted by another shot/viewport.");
                }

                var outputParent = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrWhiteSpace(outputParent))
                {
                    Directory.CreateDirectory(outputParent);
                }

                try
                {
                    await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
                    {
                        ViewportSize = new ViewportSize { Width = profile.Width, Height = profile.Height },
                        DeviceScaleFactor = (float)profile.DeviceScaleFactor,
                        IsMobile = profile.IsMobile,
                        HasTouch = profile.HasTouch,
                        ReducedMotion = manifest.ReducedMotion ? ReducedMotion.Reduce : ReducedMotion.NoPreference
                    }).ConfigureAwait(false);

                    var page = await context.NewPageAsync().ConfigureAwait(false);
                    page.SetDefaultTimeout(timeoutMs);

                    var pageErrors = new ConcurrentQueue<string>();
                    var serverErrors = new ConcurrentQueue<string>();

                    page.PageError += (_, err) => pageErrors.Enqueue(err);
                    page.Response += (_, resp) =>
                    {
                        if (resp.Status >= HttpServerErrorMinStatus)
                        {
                            serverErrors.Enqueue($"HTTP {resp.Status} {resp.Url}");
                        }
                    };

                    var url = $"{baseUrl.TrimEnd('/')}{resolvedRoute}";
                    logInfo($"Capturing [{shot.Id}] ({viewportName} {profile.Width}x{profile.Height} @{profile.DeviceScaleFactor:0.##}x) -> {resolvedRoute}");

                    await page.GotoAsync(url, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.Load,
                        Timeout = timeoutMs
                    }).ConfigureAwait(false);

                    await WaitForBlazorAndContentAsync(page, shot, timeoutMs, cancellationToken).ConfigureAwait(false);

                    if (shot.Actions is { Count: > 0 })
                    {
                        await ExecuteActionsAsync(page, shot.Actions, timeoutMs, cancellationToken).ConfigureAwait(false);
                    }

                    await WaitForPostActionSettlementAsync(page, shot, manifest, timeoutMs, cancellationToken).ConfigureAwait(false);

                    await AssertZeroBrokenCaptureStateAsync(page, shot.Id, viewportName, resolvedRoute, pageErrors, serverErrors)
                        .ConfigureAwait(false);

                    var format = await ExportScreenshotAsync(page, shot.Capture, outputPath, timeoutMs, cancellationToken)
                        .ConfigureAwait(false);

                    var (pixelWidth, pixelHeight) = ImageDimensionReader.ReadDimensions(outputPath);
                    var fileSize = new FileInfo(outputPath).Length;

                    entries.Add(new ShowcaseCapturedShotEntry(
                        ShotId: shot.Id,
                        Viewport: viewportName,
                        Route: resolvedRoute,
                        OutputPath: outputRelative.Replace('\\', '/'),
                        Format: format,
                        PixelWidth: pixelWidth,
                        PixelHeight: pixelHeight,
                        FileSizeBytes: fileSize,
                        CapturedAtUtc: DateTime.UtcNow));
                }
                catch (ShowcaseCliException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new ShowcaseCliException(
                        $"Shot '{shot.Id}' ({viewportName}, route '{resolvedRoute}') failed: {ex.Message}", ex);
                }
            }
        }

        var report = new ShowcaseCaptureReport(
            CapturedAtUtc: DateTime.UtcNow,
            BundleDirectory: Path.GetFullPath(bundleDirectory),
            OutputDirectory: fullOutDir,
            BaseUrl: baseUrl,
            Shots: entries);

        var reportPath = Path.Combine(fullOutDir, ShowcaseCliConstants.DefaultCaptureReportFileName);
        var reportJson = JsonSerializer.Serialize(report, ShowcaseShotManifestLoader.SerializerOptions);
        await File.WriteAllTextAsync(reportPath, reportJson, cancellationToken).ConfigureAwait(false);

        return report;
    }

    internal static (string RelativePath, string FullOutputPath) ResolveAndValidateOutputPath(
        string fullOutDir,
        ShowcaseShotDefinition shot,
        string viewportName,
        bool hasMultipleViewports)
    {
        ValidatePathSegmentName(shot.Id, "shot.id");
        ValidatePathSegmentName(viewportName, "viewport.name");

        string relative;
        if (!string.IsNullOrWhiteSpace(shot.Output))
        {
            var template = shot.Output.Trim();
            if (Path.IsPathRooted(template) || template.StartsWith("\\\\", StringComparison.Ordinal))
            {
                throw new ShowcaseCliException(
                    $"Shot '{shot.Id}' output path '{shot.Output}' cannot be an absolute/rooted path.");
            }

            if (template.Contains(ViewportPlaceholder, StringComparison.OrdinalIgnoreCase))
            {
                var substituted = template.Replace(ViewportPlaceholder, viewportName, StringComparison.OrdinalIgnoreCase);
                relative = EnsureImageExtension(substituted);
            }
            else if (hasMultipleViewports)
            {
                var ext = Path.GetExtension(template);
                var dir = Path.GetDirectoryName(template);
                var stem = Path.GetFileNameWithoutExtension(template);
                var fileName = $"{stem}-{viewportName}{(string.IsNullOrEmpty(ext) ? DefaultImageExtension : ext)}";
                relative = string.IsNullOrEmpty(dir) ? fileName : Path.Combine(dir, fileName);
            }
            else
            {
                relative = EnsureImageExtension(template);
            }
        }
        else
        {
            relative = hasMultipleViewports
                ? $"{shot.Id}-{viewportName}{DefaultImageExtension}"
                : $"{shot.Id}{DefaultImageExtension}";
        }

        var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullOutDir)) + Path.DirectorySeparatorChar;
        var fullOutputPath = Path.GetFullPath(Path.Combine(fullOutDir, relative));
        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullOutputPath.StartsWith(normalizedBase, comparison))
        {
            throw new ShowcaseCliException(
                $"Shot '{shot.Id}' output path '{relative}' escapes output directory '{fullOutDir}'.");
        }

        return (relative, fullOutputPath);
    }

    private static string EnsureImageExtension(string path) =>
        string.IsNullOrEmpty(Path.GetExtension(path)) ? path + DefaultImageExtension : path;

    private static void ValidatePathSegmentName(string segment, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            throw new ShowcaseCliException($"'{fieldName}' cannot be empty.");
        }

        var trimmed = segment.Trim();
        if (trimmed is "." or ".." ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ShowcaseCliException(
                $"Invalid characters or path traversal segment in {fieldName}: '{segment}'.");
        }
    }

    private static Dictionary<string, ShowcaseViewportProfile> BuildViewportLookup(ShowcaseShotManifest manifest)
    {
        var map = new Dictionary<string, ShowcaseViewportProfile>(DefaultShowcaseShotCatalog.DefaultViewports, StringComparer.OrdinalIgnoreCase);
        if (manifest.Viewports != null)
        {
            foreach (var (key, profile) in manifest.Viewports)
            {
                map[key] = profile;
            }
        }
        return map;
    }

    private static ShowcaseViewportProfile ResolveViewportProfile(
        ShowcaseViewportSpec spec,
        IReadOnlyDictionary<string, ShowcaseViewportProfile> profiles)
    {
        if (spec.Inline != null)
        {
            return new ShowcaseViewportProfile(
                Width: spec.Inline.Width,
                Height: spec.Inline.Height,
                DeviceScaleFactor: spec.Inline.DeviceScaleFactor,
                IsMobile: spec.Inline.IsMobile,
                HasTouch: spec.Inline.HasTouch);
        }

        if (!string.IsNullOrWhiteSpace(spec.ProfileName) && profiles.TryGetValue(spec.ProfileName, out var matched))
        {
            return matched;
        }

        throw new ShowcaseCliException($"Unknown viewport profile '{spec.ProfileName}' in shot manifest.");
    }

    private static async Task WaitForBlazorAndContentAsync(
        IPage page,
        ShowcaseShotDefinition shot,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        await page.WaitForSelectorAsync(RootLayoutSelector, new PageWaitForSelectorOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = timeoutMs
        }).ConfigureAwait(false);

        await page.WaitForFunctionAsync("() => typeof window.Blazor !== 'undefined'", null, new PageWaitForFunctionOptions
        {
            Timeout = timeoutMs
        }).ConfigureAwait(false);

        await WaitForTransientLoadersHiddenAsync(page, timeoutMs, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(shot.Capture.WaitForSelector) &&
            (shot.Actions == null || shot.Actions.Count == 0))
        {
            await page.WaitForSelectorAsync(shot.Capture.WaitForSelector, new PageWaitForSelectorOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = timeoutMs
            }).ConfigureAwait(false);
        }

        await Task.Delay(BlazorCircuitSettleMs, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteActionsAsync(
        IPage page,
        IReadOnlyList<ShowcaseShotAction> actions,
        int defaultTimeoutMs,
        CancellationToken cancellationToken)
    {
        foreach (var action in actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actionTimeout = action.TimeoutMs ?? defaultTimeoutMs;

            switch (action.Type)
            {
                case ShowcaseShotActionType.Click:
                    if (string.IsNullOrWhiteSpace(action.Selector))
                    {
                        throw new ShowcaseCliException("Shot action 'Click' requires a 'selector'.");
                    }

                    if (!string.IsNullOrWhiteSpace(action.WaitUntilVisibleSelector))
                    {
                        await ClickUntilVisibleAsync(
                            page.Locator(action.Selector),
                            page.Locator(action.WaitUntilVisibleSelector),
                            TimeSpan.FromMilliseconds(actionTimeout),
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await page.Locator(action.Selector).First.ClickAsync(new LocatorClickOptions
                        {
                            Timeout = actionTimeout
                        }).ConfigureAwait(false);
                    }
                    break;

                case ShowcaseShotActionType.WaitForSelector:
                    if (string.IsNullOrWhiteSpace(action.Selector))
                    {
                        throw new ShowcaseCliException("Shot action 'WaitForSelector' requires a 'selector'.");
                    }
                    await page.Locator(action.Selector).First.WaitForAsync(new LocatorWaitForOptions
                    {
                        State = WaitForSelectorState.Visible,
                        Timeout = actionTimeout
                    }).ConfigureAwait(false);
                    break;

                case ShowcaseShotActionType.SelectOption:
                    if (string.IsNullOrWhiteSpace(action.Selector) || action.Value == null)
                    {
                        throw new ShowcaseCliException("Shot action 'SelectOption' requires 'selector' and 'value'.");
                    }
                    await page.Locator(action.Selector).First.SelectOptionAsync(
                        action.Value,
                        new LocatorSelectOptionOptions { Timeout = actionTimeout }).ConfigureAwait(false);
                    break;

                case ShowcaseShotActionType.ScrollIntoView:
                    if (string.IsNullOrWhiteSpace(action.Selector))
                    {
                        throw new ShowcaseCliException("Shot action 'ScrollIntoView' requires a 'selector'.");
                    }
                    await page.Locator(action.Selector).First.ScrollIntoViewIfNeededAsync(new LocatorScrollIntoViewIfNeededOptions
                    {
                        Timeout = actionTimeout
                    }).ConfigureAwait(false);
                    break;

                case ShowcaseShotActionType.WaitMs:
                    var ms = int.TryParse(action.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMs)
                        ? parsedMs
                        : (action.TimeoutMs ?? DefaultWaitMsActionDuration);
                    if (ms > 0)
                    {
                        await Task.Delay(ms, cancellationToken).ConfigureAwait(false);
                    }
                    break;

                default:
                    throw new ShowcaseCliException($"Unsupported shot action type '{action.Type}'.");
            }
        }
    }

    private static async Task ClickUntilVisibleAsync(
        ILocator button,
        ILocator target,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        Exception? lastClickError = null;

        while (sw.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (await IsAnyMatchVisibleAsync(target).ConfigureAwait(false))
            {
                return;
            }

            var remainingMs = (int)Math.Max(200, (timeout - sw.Elapsed).TotalMilliseconds);
            var attemptTimeout = Math.Min(remainingMs, PerClickAttemptTimeoutMs);

            try
            {
                if (await button.CountAsync().ConfigureAwait(false) > 0 &&
                    await button.First.IsVisibleAsync().ConfigureAwait(false))
                {
                    await button.First.ClickAsync(new LocatorClickOptions
                    {
                        Timeout = attemptTimeout
                    }).ConfigureAwait(false);
                }
            }
            catch (PlaywrightException ex)
            {
                // Transient Blazor Server circuit re-render while clicking; retained for failure diagnostic if timeout elapses.
                lastClickError = ex;
            }

            await Task.Delay(ClickRetryIntervalMs, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await target.First.WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = Math.Min((int)timeout.TotalMilliseconds, MinTimeoutMs)
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (lastClickError != null)
        {
            throw new ShowcaseCliException(
                $"ClickUntilVisibleAsync timed out waiting for target element; last click error: {lastClickError.Message}", ex);
        }
    }

    private static async Task WaitForPostActionSettlementAsync(
        IPage page,
        ShowcaseShotDefinition shot,
        ShowcaseShotManifest manifest,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        await WaitForTransientLoadersHiddenAsync(page, timeoutMs, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(shot.Capture.WaitForSelector))
        {
            await page.WaitForSelectorAsync(shot.Capture.WaitForSelector, new PageWaitForSelectorOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = timeoutMs
            }).ConfigureAwait(false);
        }

        // On /monitoring (or any view hosting #signalr-connection-badge), wait for SignalR Live settlement
        var badge = page.Locator(SignalRBadgeSelector);
        if (await IsAnyMatchVisibleAsync(badge).ConfigureAwait(false))
        {
            await page.WaitForFunctionAsync(
                "([sel, expected]) => { const el = document.querySelector(sel); return el && el.textContent && el.textContent.includes(expected); }",
                new[] { SignalRBadgeSelector, SignalRLiveText },
                new PageWaitForFunctionOptions { Timeout = timeoutMs }).ConfigureAwait(false);
        }

        if (manifest.HideCarets)
        {
            await page.AddStyleTagAsync(new PageAddStyleTagOptions
            {
                Content = "*, *::before, *::after { caret-color: transparent !important; }"
            }).ConfigureAwait(false);
        }

        await page.EvaluateAsync("() => document.fonts ? document.fonts.ready : Promise.resolve()").ConfigureAwait(false);
        await page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)))").ConfigureAwait(false);

        var stabilizeMs = shot.Capture.StabilizeMs ?? manifest.DefaultStabilizeMs;
        if (stabilizeMs > 0)
        {
            await Task.Delay(stabilizeMs, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WaitForTransientLoadersHiddenAsync(
        IPage page,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var visibleSelectors = new List<string>();

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            visibleSelectors.Clear();

            foreach (var selector in TransientLoadingSelectors)
            {
                if (await IsAnyMatchVisibleAsync(page.Locator(selector)).ConfigureAwait(false))
                {
                    visibleSelectors.Add(selector);
                }
            }

            if (visibleSelectors.Count == 0)
            {
                return;
            }

            await Task.Delay(LoaderPollIntervalMs, cancellationToken).ConfigureAwait(false);
        }

        throw new ShowcaseCliException(
            $"Timed out after {timeoutMs}ms waiting for transient loading indicator(s) to disappear: {string.Join(", ", visibleSelectors)}.");
    }

    private static async Task AssertZeroBrokenCaptureStateAsync(
        IPage page,
        string shotId,
        string viewportName,
        string route,
        ConcurrentQueue<string> pageErrors,
        ConcurrentQueue<string> serverErrors)
    {
        var pageErrorSnapshot = pageErrors.ToArray();
        if (pageErrorSnapshot.Length > 0)
        {
            throw new ShowcaseCliException(
                $"Shot '{shotId}' ({viewportName}, route '{route}') failed due to uncaught browser pageerror(s): {string.Join(" | ", pageErrorSnapshot)}");
        }

        var serverErrorSnapshot = serverErrors.ToArray();
        if (serverErrorSnapshot.Length > 0)
        {
            throw new ShowcaseCliException(
                $"Shot '{shotId}' ({viewportName}, route '{route}') failed due to HTTP 5xx response(s): {string.Join(" | ", serverErrorSnapshot)}");
        }

        foreach (var selector in ForbiddenVisibleSelectors)
        {
            var locator = page.Locator(selector);
            var count = await locator.CountAsync().ConfigureAwait(false);
            for (int i = 0; i < count; i++)
            {
                var nth = locator.Nth(i);
                if (await nth.IsVisibleAsync().ConfigureAwait(false))
                {
                    var snippet = (await nth.InnerTextAsync().ConfigureAwait(false))?.Trim();
                    throw new ShowcaseCliException(
                        $"Shot '{shotId}' ({viewportName}, route '{route}') failed: forbidden UI element '{selector}' is visible ({snippet}).");
                }
            }
        }
    }

    private static async Task<bool> IsAnyMatchVisibleAsync(ILocator locator)
    {
        var count = await locator.CountAsync().ConfigureAwait(false);
        for (int i = 0; i < count; i++)
        {
            if (await locator.Nth(i).IsVisibleAsync().ConfigureAwait(false))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<string> ExportScreenshotAsync(
        IPage page,
        ShowcaseCaptureSpec capture,
        string outputPath,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(outputPath).ToLowerInvariant();
        if (ext == WebpExtension)
        {
            await ExportWebpViaCdpAsync(page, capture, outputPath, timeoutMs, cancellationToken).ConfigureAwait(false);
            return "webp";
        }

        var screenshotType = ext is JpgExtension or JpegExtension
            ? ScreenshotType.Jpeg
            : ScreenshotType.Png;
        var format = screenshotType == ScreenshotType.Jpeg ? "jpeg" : "png";

        if (capture.Mode == ShowcaseCaptureMode.Selector)
        {
            var clip = await ResolveSelectorClipAsync(page, capture, timeoutMs, documentRelative: false).ConfigureAwait(false);
            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = outputPath,
                Type = screenshotType,
                Quality = screenshotType == ScreenshotType.Jpeg ? capture.Quality ?? DefaultJpegQuality : null,
                Clip = clip,
                Animations = ScreenshotAnimations.Disabled
            }).ConfigureAwait(false);
            return format;
        }

        await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = outputPath,
            Type = screenshotType,
            Quality = screenshotType == ScreenshotType.Jpeg ? capture.Quality ?? DefaultJpegQuality : null,
            FullPage = capture.Mode == ShowcaseCaptureMode.FullPage,
            Animations = ScreenshotAnimations.Disabled
        }).ConfigureAwait(false);

        return format;
    }

    private static async Task ExportWebpViaCdpAsync(
        IPage page,
        ShowcaseCaptureSpec capture,
        string outputPath,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        // Freeze CSS animations/transitions for deterministic WebP export matching Playwright's ScreenshotAnimations.Disabled
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = "*, *::before, *::after { animation-duration: 0s !important; animation-delay: 0s !important; transition-duration: 0s !important; transition-delay: 0s !important; }"
        }).ConfigureAwait(false);

        var cdp = await page.Context.NewCDPSessionAsync(page).ConfigureAwait(false);
        try
        {
            var args = new Dictionary<string, object>
            {
                ["format"] = "webp",
                ["quality"] = capture.Quality ?? DefaultWebpQuality
            };

            if (capture.Mode == ShowcaseCaptureMode.FullPage)
            {
                args["captureBeyondViewport"] = true;
            }
            else if (capture.Mode == ShowcaseCaptureMode.Selector)
            {
                var clip = await ResolveSelectorClipAsync(page, capture, timeoutMs, documentRelative: true).ConfigureAwait(false);
                args["captureBeyondViewport"] = true;
                args["clip"] = new Dictionary<string, object>
                {
                    ["x"] = clip.X,
                    ["y"] = clip.Y,
                    ["width"] = clip.Width,
                    ["height"] = clip.Height,
                    ["scale"] = 1
                };
            }

            var result = await cdp.SendAsync(CdpCaptureMethod, args).ConfigureAwait(false);
            if (!result.HasValue || !result.Value.TryGetProperty("data", out var dataProp))
            {
                throw new ShowcaseCliException($"Chromium CDP {CdpCaptureMethod} returned no image data for '{outputPath}'.");
            }

            var base64 = dataProp.GetString()
                ?? throw new ShowcaseCliException($"Chromium CDP returned null base64 image data for '{outputPath}'.");
            var bytes = Convert.FromBase64String(base64);
            await File.WriteAllBytesAsync(outputPath, bytes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await cdp.DetachAsync().ConfigureAwait(false);
        }
    }

    private static async Task<Clip> ResolveSelectorClipAsync(
        IPage page,
        ShowcaseCaptureSpec capture,
        int timeoutMs,
        bool documentRelative)
    {
        if (string.IsNullOrWhiteSpace(capture.Selector))
        {
            throw new ShowcaseCliException("Capture mode 'Selector' requires a non-empty 'selector'.");
        }

        var locator = page.Locator(capture.Selector).First;
        await locator.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = timeoutMs
        }).ConfigureAwait(false);
        await locator.ScrollIntoViewIfNeededAsync().ConfigureAwait(false);

        var box = await locator.BoundingBoxAsync().ConfigureAwait(false)
            ?? throw new ShowcaseCliException($"Could not resolve bounding box for selector '{capture.Selector}'.");

        float scrollX = 0f;
        float scrollY = 0f;
        if (documentRelative)
        {
            var scrollOffsets = await page.EvaluateAsync<float[]>("() => [window.scrollX || 0, window.scrollY || 0]")
                .ConfigureAwait(false);
            if (scrollOffsets.Length >= 2)
            {
                scrollX = scrollOffsets[0];
                scrollY = scrollOffsets[1];
            }
        }

        var docX = box.X + scrollX;
        var docY = box.Y + scrollY;
        var pad = Math.Max(0, capture.PaddingPx);

        var x = Math.Max(0f, docX - pad);
        var y = Math.Max(0f, docY - pad);
        var width = Math.Max(1f, (docX + box.Width + pad) - x);
        var height = Math.Max(1f, (docY + box.Height + pad) - y);

        return new Clip
        {
            X = x,
            Y = y,
            Width = width,
            Height = height
        };
    }
}
