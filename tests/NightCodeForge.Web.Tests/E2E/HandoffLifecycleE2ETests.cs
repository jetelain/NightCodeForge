using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Handoff;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Web.Endpoints;
using Xunit;

namespace NightCodeForge.Web.Tests.E2E;

[CollectionDefinition("HandoffLifecycleE2E", DisableParallelization = true)]
public class HandoffLifecycleE2ECollection;

/// <summary>
/// Real Playwright + Kestrel + SQLite + Git end-to-end acceptance tests for Sovereign Handoff:
/// exercises supervised exit-code-75 restarts, DB swap finalization, Standby transitions, and return handoff.
/// </summary>
[Collection("HandoffLifecycleE2E")]
[Trait("Category", "Acceptance")]
[Trait("Category", "E2E")]
public sealed class HandoffLifecycleE2ETests : IAsyncLifetime
{
    private static int s_nextPortSeed = 5660;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"ncf_handoff_e2e_{Guid.NewGuid():N}");
    private IPlaywright _playwright = default!;
    private IBrowser _browser = default!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempRoot);
        _playwright = await Playwright.CreateAsync();
        var isHeaded = Environment.GetEnvironmentVariable("HEADED") == "true" ||
                       Environment.GetEnvironmentVariable("DEBUG") == "true";

        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = !isHeaded,
            SlowMo = isHeaded ? 75 : null
        });
    }

    public async Task DisposeAsync()
    {
        if (_browser != null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (Exception)
            {
                // Best-effort browser shutdown
            }
        }

        _playwright?.Dispose();
        DeleteDirectoryForcefully(_tempRoot);
    }

    [Fact]
    public async Task FreshInstance_EmptyHeroImportFlow_ImportsBundleRestartsAndShowsReadinessPanel()
    {
        var remoteBareDir = InitBareRemoteWithInitialCommit(Path.Combine(_tempRoot, "remote-fresh.git"));
        var desktopReposRoot = Path.Combine(_tempRoot, "desktop-repos-fresh");
        var laptopReposRoot = Path.Combine(_tempRoot, "laptop-repos-fresh");
        Directory.CreateDirectory(desktopReposRoot);
        Directory.CreateDirectory(laptopReposRoot);

        var desktopRepoDir = CloneRepository(remoteBareDir, Path.Combine(desktopReposRoot, "alpha-service"));
        CloneRepository(remoteBareDir, Path.Combine(laptopReposRoot, "alpha-service"));

        await using var desktop = new SupervisedWebInstance(Path.Combine(_tempRoot, "desktop-fresh"));
        await using var laptop = new SupervisedWebInstance(Path.Combine(_tempRoot, "laptop-fresh"));

        await desktop.SeedDatabaseAsync(async db =>
        {
            var ws = new Workspace
            {
                Uid = Guid.NewGuid(),
                Name = "Alpha Service",
                RepositoryPath = desktopRepoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost,
                CreatedAt = DateTime.UtcNow
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            db.Tasks.Add(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Initial Fresh Handoff Task",
                Description = "Carried via .ncf-handoff into a brand new Laptop instance.",
                Status = TaskOverallStatus.Ready,
                Priority = 2,
                CreatedAt = DateTime.UtcNow
            });
        });

        await desktop.StartAsync();
        await laptop.StartAsync();

        // Use separate browser contexts per host because cookies on 127.0.0.1 are not scoped by port.
        await using var desktopContext = await CreateAuthenticatedContextAsync(desktop);
        await using var laptopContext = await CreateAuthenticatedContextAsync(laptop);
        var desktopPage = await desktopContext.NewPageAsync();
        desktopPage.SetDefaultTimeout(30000);
        var laptopPage = await laptopContext.NewPageAsync();
        laptopPage.SetDefaultTimeout(30000);

        var desktopErrors = AttachBrowserErrorListeners(desktopPage);
        var laptopErrors = AttachBrowserErrorListeners(laptopPage);

        // 1. Export bundle from Desktop via /handoff UI
        await desktopPage.GotoAsync($"{desktop.BaseUrl}/handoff", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await desktopPage.WaitForSelectorAsync("#export-readiness-gate-card");

        await PauseAndEnsureExportReadyAsync(desktopPage, desktopErrors);
        await desktopPage.ClickAsync("#export-execute-btn");

        await desktopPage.WaitForSelectorAsync("#export-confirmation-card", new PageWaitForSelectorOptions { Timeout = 30000 });
        var bundlePath = FindLatestBundlePath(desktop.ContentRootPath);
        Assert.True(File.Exists(bundlePath), $"Expected exported bundle file at {bundlePath}");

        // 2. Navigate to fresh Laptop -> wait for Blazor circuit, verify Empty State Hero secondary CTA navigates to /handoff?tab=import
        await laptopPage.GotoAsync(laptop.BaseUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await laptopPage.WaitForSelectorAsync(".forge-layout");
        await laptopPage.WaitForTimeoutAsync(1200);
        var emptyHeroImportBtn = laptopPage.Locator("#empty-hero-import-handoff-btn");
        await Assertions.Expect(emptyHeroImportBtn).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
        await Assertions.Expect(emptyHeroImportBtn).ToContainTextAsync("Import Handoff Bundle");
        await emptyHeroImportBtn.ClickAsync();

        await Assertions.Expect(laptopPage).ToHaveURLAsync(new System.Text.RegularExpressions.Regex(@"/handoff\?tab=import"), new PageAssertionsToHaveURLOptions { Timeout = 15000 });
        await WaitForImportTabReadyAsync(laptopPage);

        // 3. Inspect bundle and verify Fresh / Empty classification + Schema Compatible badge
        await InspectBundleViaUiAsync(laptopPage, bundlePath);

        await Assertions.Expect(laptopPage.Locator("#import-classification-banner")).ToContainTextAsync("Fresh / Empty Instance", new LocatorAssertionsToContainTextOptions { Timeout = 15000 });
        await Assertions.Expect(laptopPage.Locator("#import-schema-badge")).ToContainTextAsync("Schema Compatible");

        // 4. Bulk Auto-Bind against laptop-repos-fresh and trigger supervised import-swap (exit code 75)
        var initialLaptopBootId = (await laptop.GetHealthAsync()).BootId;

        await AutoBindViaUiAsync(laptopPage, laptopReposRoot);

        var executeImportBtn = laptopPage.Locator("#import-execute-btn");
        await Assertions.Expect(executeImportBtn).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 10000 });
        await executeImportBtn.ClickAsync();

        // 5. Wait for Launcher-supervised exit code 75 + reboot with new BootId + page navigation to /
        var postSwapHealth = await laptop.WaitForRestartWithNewBootIdAsync(initialLaptopBootId, TimeSpan.FromSeconds(45), laptopPage);
        Assert.Contains(HandoffConstants.ExitCodeRestartRequested, laptop.ObservedExitCodes);
        Assert.Equal("Active", postSwapHealth.OwnershipState);

        await Assertions.Expect(laptopPage.Locator("#post-import-readiness-panel")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await Assertions.Expect(laptopPage.Locator("#nav-btn-resume-operations")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
        await Assertions.Expect(laptopPage.Locator("#nav-btn-resume-operations")).ToBeEnabledAsync();

        var importedWorkspaceCount = await laptop.QueryDatabaseAsync(db => db.Workspaces.CountAsync());
        var importedTaskTitles = await laptop.QueryDatabaseAsync(db => db.Tasks.Select(t => t.Title).ToListAsync());
        Assert.Equal(1, importedWorkspaceCount);
        Assert.Contains("Initial Fresh Handoff Task", importedTaskTitles);
        AssertNoUnexpectedBrowserErrors(desktopErrors);
        AssertNoUnexpectedBrowserErrors(laptopErrors);
    }

    [Fact]
    public async Task DesktopToLaptopAndReturnHandoff_EndToEndSupervisedRestartSwap()
    {
        var remoteBareDir = InitBareRemoteWithInitialCommit(Path.Combine(_tempRoot, "remote-roundtrip.git"));
        var desktopReposRoot = Path.Combine(_tempRoot, "desktop-repos-rt");
        var laptopReposRoot = Path.Combine(_tempRoot, "laptop-repos-rt");
        Directory.CreateDirectory(desktopReposRoot);
        Directory.CreateDirectory(laptopReposRoot);

        var desktopRepoDir = CloneRepository(remoteBareDir, Path.Combine(desktopReposRoot, "demo-app"));
        CloneRepository(remoteBareDir, Path.Combine(laptopReposRoot, "demo-app"));

        await using var desktop = new SupervisedWebInstance(Path.Combine(_tempRoot, "desktop-rt"));
        await using var laptop = new SupervisedWebInstance(Path.Combine(_tempRoot, "laptop-rt"));

        await desktop.SeedDatabaseAsync(async db =>
        {
            var ws = new Workspace
            {
                Uid = Guid.NewGuid(),
                Name = "Demo App",
                RepositoryPath = desktopRepoDir,
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost,
                CreatedAt = DateTime.UtcNow
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            db.Tasks.Add(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Desktop Seed Task",
                Description = "Created on Desktop before Standby handoff.",
                Status = TaskOverallStatus.Ready,
                Priority = 1,
                CreatedAt = DateTime.UtcNow
            });
        });

        await desktop.StartAsync();
        await laptop.StartAsync();

        // Use separate browser contexts per host because cookies on 127.0.0.1 are not scoped by port.
        await using var desktopContext = await CreateAuthenticatedContextAsync(desktop);
        await using var laptopContext = await CreateAuthenticatedContextAsync(laptop);
        var desktopPage = await desktopContext.NewPageAsync();
        desktopPage.SetDefaultTimeout(30000);
        var laptopPage = await laptopContext.NewPageAsync();
        laptopPage.SetDefaultTimeout(30000);

        var desktopErrors = AttachBrowserErrorListeners(desktopPage);
        var laptopErrors = AttachBrowserErrorListeners(laptopPage);

        // 1. Desktop pauses, exports handoff bundle, and transitions to Standby
        await desktopPage.GotoAsync($"{desktop.BaseUrl}/handoff", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForExportTabReadyAsync(desktopPage);

        await PauseAndEnsureExportReadyAsync(desktopPage, desktopErrors);
        await ClickExportAndAwaitTransitionAsync(desktopPage);

        await desktopPage.WaitForSelectorAsync("#export-confirmation-card", new PageWaitForSelectorOptions { Timeout = 30000 });
        await Assertions.Expect(desktopPage.Locator("#global-standby-banner")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
        var desktopResumeBtn = desktopPage.Locator("#nav-btn-resume-operations");
        await Assertions.Expect(desktopResumeBtn).ToBeDisabledAsync();
        await Assertions.Expect(desktopResumeBtn).ToContainTextAsync("Standby");

        var forwardBundlePath = FindLatestBundlePath(desktop.ContentRootPath);

        // 2. Laptop imports Desktop's bundle and restarts under supervisor (exit code 75)
        var laptopBootBeforeImport = (await laptop.GetHealthAsync()).BootId;
        await laptopPage.GotoAsync($"{laptop.BaseUrl}/handoff?tab=import", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForImportTabReadyAsync(laptopPage);

        await InspectBundleViaUiAsync(laptopPage, forwardBundlePath);
        await Assertions.Expect(laptopPage.Locator("#import-classification-banner")).ToContainTextAsync("Fresh / Empty Instance", new LocatorAssertionsToContainTextOptions { Timeout = 15000 });

        await AutoBindViaUiAsync(laptopPage, laptopReposRoot);

        await Assertions.Expect(laptopPage.Locator("#import-execute-btn")).ToBeEnabledAsync();
        await laptopPage.ClickAsync("#import-execute-btn");

        await laptop.WaitForRestartWithNewBootIdAsync(laptopBootBeforeImport, TimeSpan.FromSeconds(45), laptopPage);
        Assert.Contains(HandoffConstants.ExitCodeRestartRequested, laptop.ObservedExitCodes);
        await Assertions.Expect(laptopPage.Locator("#post-import-readiness-panel")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });

        // 3. Simulate work done on Laptop by seeding a new task, then export return bundle from Laptop -> Laptop enters Standby
        await laptop.SeedDatabaseAsync(async db =>
        {
            var ws = await db.Workspaces.SingleAsync();
            db.Tasks.Add(new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Laptop Added Task",
                Description = "Created on Laptop before returning ownership to Desktop.",
                Status = TaskOverallStatus.Suggested,
                Priority = 2,
                CreatedAt = DateTime.UtcNow
            });
        });

        await laptopPage.GotoAsync($"{laptop.BaseUrl}/handoff", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForExportTabReadyAsync(laptopPage);
        await PauseAndEnsureExportReadyAsync(laptopPage, laptopErrors);
        await ClickExportAndAwaitTransitionAsync(laptopPage);

        await laptopPage.WaitForSelectorAsync("#export-confirmation-card", new PageWaitForSelectorOptions { Timeout = 30000 });
        await Assertions.Expect(laptopPage.Locator("#global-standby-banner")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
        var returnBundlePath = FindLatestBundlePath(laptop.ContentRootPath);

        // 4. Desktop imports return bundle -> recognizes Standby Return Handoff -> restarts (exit 75) -> Active with both tasks
        var desktopBootBeforeReturn = (await desktop.GetHealthAsync()).BootId;
        await desktopPage.GotoAsync($"{desktop.BaseUrl}/handoff?tab=import", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForImportTabReadyAsync(desktopPage);

        await InspectBundleViaUiAsync(desktopPage, returnBundlePath);

        await Assertions.Expect(desktopPage.Locator("#import-classification-banner")).ToContainTextAsync("Standby Return Handoff", new LocatorAssertionsToContainTextOptions { Timeout = 15000 });

        var desktopImportBtn = desktopPage.Locator("#import-execute-btn");
        if (!await desktopImportBtn.IsEnabledAsync())
        {
            await AutoBindViaUiAsync(desktopPage, desktopReposRoot);
        }

        await Assertions.Expect(desktopImportBtn).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 10000 });

        var allowDirtyCheckbox = desktopPage.Locator("#import-allow-dirty-target-checkbox");
        if (await allowDirtyCheckbox.CountAsync() > 0 && await allowDirtyCheckbox.First.IsVisibleAsync())
        {
            await allowDirtyCheckbox.First.CheckAsync();
            await Assertions.Expect(allowDirtyCheckbox.First).ToBeCheckedAsync();
            await desktopPage.WaitForTimeoutAsync(200);
        }

        await desktopImportBtn.ClickAsync();

        var desktopPostReturnHealth = await desktop.WaitForRestartWithNewBootIdAsync(desktopBootBeforeReturn, TimeSpan.FromSeconds(45), desktopPage);
        Assert.Contains(HandoffConstants.ExitCodeRestartRequested, desktop.ObservedExitCodes);
        Assert.Equal("Active", desktopPostReturnHealth.OwnershipState);

        await Assertions.Expect(desktopPage.Locator("#post-import-readiness-panel")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        Assert.Empty(await desktopPage.Locator("#global-standby-banner").AllAsync());

        var desktopTaskTitles = await desktop.QueryDatabaseAsync(db => db.Tasks.Select(t => t.Title).ToListAsync());
        Assert.Contains("Desktop Seed Task", desktopTaskTitles);
        Assert.Contains("Laptop Added Task", desktopTaskTitles);
        AssertNoUnexpectedBrowserErrors(desktopErrors);
        AssertNoUnexpectedBrowserErrors(laptopErrors);
    }

    private async Task<IBrowserContext> CreateAuthenticatedContextAsync(SupervisedWebInstance instance)
    {
        var context = await _browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 }
        });
        await PlaywrightWebHostFixture.AuthenticateContextAsync(context, instance.BaseUrl, instance.ContentRootPath);
        return context;
    }

    private static List<string> AttachBrowserErrorListeners(IPage page)
    {
        var browserErrors = new List<string>();
        page.Console += (_, msg) =>
        {
            if (msg.Type == "error")
            {
                var location = string.IsNullOrWhiteSpace(msg.Location) ? string.Empty : $" ({msg.Location})";
                browserErrors.Add($"console: {msg.Text}{location}");
            }
        };
        page.Response += (_, resp) =>
        {
            if (resp.Status >= 400)
            {
                browserErrors.Add($"http {resp.Status}: {resp.Url}");
            }
        };
        return browserErrors;
    }

    private static void AssertNoUnexpectedBrowserErrors(IReadOnlyList<string> browserErrors)
    {
        var unexpected = browserErrors
            .Where(err =>
                !err.Contains("/_blazor", StringComparison.OrdinalIgnoreCase) &&
                !err.Contains("/_framework/dotnet-browser-tools/", StringComparison.OrdinalIgnoreCase) &&
                !err.Contains("/_framework/aspnetcore-browser-refresh.js", StringComparison.OrdinalIgnoreCase) &&
                !err.Contains("/api/handoff/health", StringComparison.OrdinalIgnoreCase) &&
                !err.Contains("WebSocket", StringComparison.OrdinalIgnoreCase) &&
                !err.Contains("Failed to fetch", StringComparison.OrdinalIgnoreCase) &&
                !err.Contains("ERR_CONNECTION", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.True(unexpected.Count == 0, $"Unexpected browser errors observed: {string.Join(" | ", unexpected)}");
    }

    private static async Task WaitForExportTabReadyAsync(IPage page)
    {
        try
        {
            await page.WaitForSelectorAsync("#export-readiness-gate-card", new PageWaitForSelectorOptions { Timeout = 15000 });
            await page.WaitForTimeoutAsync(1200);
        }
        catch (TimeoutException ex)
        {
            var bodySnippet = await page.Locator("body").InnerTextAsync();
            Assert.Fail($"#export-readiness-gate-card did not render at '{page.Url}'. Page text: {bodySnippet}. Original: {ex.Message}");
        }
    }

    private static async Task ClickExportAndAwaitTransitionAsync(IPage page)
    {
        var exportBtn = page.Locator("#export-execute-btn");
        var confirmationCard = page.Locator("#export-confirmation-card");
        var errorBanner = page.Locator("#export-error-banner");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                if (await confirmationCard.CountAsync() > 0 && await confirmationCard.First.IsVisibleAsync())
                {
                    return;
                }

                if (await errorBanner.CountAsync() > 0 && await errorBanner.First.IsVisibleAsync())
                {
                    var errorText = await errorBanner.First.InnerTextAsync();
                    Assert.Fail($"Export failed with error banner: {errorText}");
                }
            }

            await exportBtn.ClickAsync();

            var transitionSw = Stopwatch.StartNew();
            while (transitionSw.Elapsed < TimeSpan.FromSeconds(5))
            {
                try
                {
                    if (await confirmationCard.CountAsync() > 0 && await confirmationCard.First.IsVisibleAsync())
                    {
                        return;
                    }

                    if (await errorBanner.CountAsync() > 0 && await errorBanner.First.IsVisibleAsync())
                    {
                        var errorText = await errorBanner.First.InnerTextAsync();
                        Assert.Fail($"Export failed with error banner: {errorText}");
                    }

                    if (!await exportBtn.IsEnabledAsync())
                    {
                        return;
                    }

                    var btnText = await exportBtn.InnerTextAsync();
                    if (btnText.Contains("Packaging Bundle", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                catch (PlaywrightException)
                {
                    // Transient DOM detach during Blazor interactive render/transition
                }

                await page.WaitForTimeoutAsync(150);
            }
        }

        Assert.Fail("Clicking #export-execute-btn did not transition button state or show #export-confirmation-card.");
    }

    private static async Task WaitForImportTabReadyAsync(IPage page)
    {
        try
        {
            await page.WaitForSelectorAsync("#import-bundle-path-input", new PageWaitForSelectorOptions { Timeout = 15000 });
            await page.WaitForTimeoutAsync(1200);
        }
        catch (TimeoutException ex)
        {
            var bodySnippet = await page.Locator("body").InnerTextAsync();
            Assert.Fail($"#import-bundle-path-input did not render at '{page.Url}'. Page text: {bodySnippet}. Original: {ex.Message}");
        }
    }

    private static async Task InspectBundleViaUiAsync(IPage page, string bundlePath)
    {
        var input = page.Locator("#import-bundle-path-input");
        var inspectBtn = page.Locator("#import-inspect-path-btn");
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            try
            {
                await input.FillAsync(bundlePath);
                await input.DispatchEventAsync("change");
                await page.WaitForTimeoutAsync(200);

                if (await inspectBtn.IsEnabledAsync())
                {
                    await inspectBtn.ClickAsync();
                    return;
                }
            }
            catch (PlaywrightException)
            {
                // Blazor Server hydration may detach/morph the prerendered DOM briefly
            }

            await page.WaitForTimeoutAsync(300);
        }

        Assert.Fail($"#import-inspect-path-btn remained disabled after filling bundle path '{bundlePath}'.");
    }

    private static async Task AutoBindViaUiAsync(IPage page, string defaultReposRoot)
    {
        var rootInput = page.Locator("#import-default-repo-root");
        var autoBindBtn = page.Locator("#import-autobind-all-btn");
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                await rootInput.FillAsync(defaultReposRoot);
                await rootInput.DispatchEventAsync("change");
                await page.WaitForTimeoutAsync(200);

                if (await autoBindBtn.IsEnabledAsync())
                {
                    await autoBindBtn.ClickAsync();
                    await page.WaitForTimeoutAsync(200);
                    await Assertions.Expect(autoBindBtn).ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 15000 });
                    return;
                }
            }
            catch (PlaywrightException)
            {
                // Retry after circuit re-render
            }

            await page.WaitForTimeoutAsync(300);
        }

        Assert.Fail($"Failed to trigger #import-autobind-all-btn for root '{defaultReposRoot}'.");
    }

    private static async Task PauseAndEnsureExportReadyAsync(IPage page, List<string> browserErrors)
    {
        var pauseBtn = page.Locator("#export-pause-drain-btn");
        var exportBtn = page.Locator("#export-execute-btn");
        var sw = Stopwatch.StartNew();

        while (sw.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (await exportBtn.IsVisibleAsync() && await exportBtn.IsEnabledAsync())
            {
                return;
            }

            if (await pauseBtn.CountAsync() > 0 && await pauseBtn.First.IsVisibleAsync() && await pauseBtn.First.IsEnabledAsync())
            {
                try
                {
                    await pauseBtn.First.ClickAsync();
                }
                catch (PlaywrightException)
                {
                    // Transient Blazor circuit re-render
                }
            }

            await page.WaitForTimeoutAsync(400);
        }

        var blockerText = await page.Locator("#export-blockers-list").CountAsync() > 0
            ? await page.Locator("#export-blockers-list").InnerTextAsync()
            : "(no blocker banner visible)";
        Assert.Fail($"#export-execute-btn remained disabled after waiting 20s. Blockers: {blockerText} | BrowserErrors: {string.Join("; ", browserErrors)}");
    }

    private static string FindLatestBundlePath(string contentRoot)
    {
        var exportsDir = Path.Combine(contentRoot, HandoffConstants.ExportsDirectoryName);
        var bundle = new DirectoryInfo(exportsDir)
            .GetFiles($"*{HandoffConstants.BundleFileExtension}")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();

        Assert.NotNull(bundle);
        return bundle!.FullName;
    }

    private static string InitBareRemoteWithInitialCommit(string bareDir)
    {
        var seedWorkDir = bareDir + "-seed";
        Directory.CreateDirectory(bareDir);
        Directory.CreateDirectory(seedWorkDir);

        RunGit(bareDir, "init", "--bare", "-b", "main");
        RunGit(seedWorkDir, "init", "-b", "main");
        RunGit(seedWorkDir, "config", "user.email", "handoff-e2e@example.com");
        RunGit(seedWorkDir, "config", "user.name", "Handoff E2E");
        File.WriteAllText(Path.Combine(seedWorkDir, "README.md"), "# Handoff E2E Repo\n");
        RunGit(seedWorkDir, "add", ".");
        RunGit(seedWorkDir, "commit", "-m", "Initial commit");
        RunGit(seedWorkDir, "remote", "add", "origin", bareDir);
        RunGit(seedWorkDir, "push", "-u", "origin", "main");

        return bareDir;
    }

    private static string CloneRepository(string remoteDir, string targetDir)
    {
        var parentDir = Path.GetDirectoryName(targetDir)!;
        Directory.CreateDirectory(parentDir);
        RunGit(parentDir, "clone", remoteDir, targetDir);
        RunGit(targetDir, "config", "user.email", "handoff-e2e@example.com");
        RunGit(targetDir, "config", "user.name", "Handoff E2E");
        return targetDir;
    }

    private static void RunGit(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
    }

    private static void DeleteDirectoryForcefully(string path)
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(path))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception) when (attempt < 4)
            {
                Thread.Sleep(150);
            }
            catch (Exception)
            {
                // Best-effort cleanup during E2E teardown
                return;
            }
        }
    }

    private sealed class SupervisedWebInstance : IAsyncDisposable
    {
        private readonly string _webDllPath;
        private readonly string _webProjectDir;
        private readonly string _dbPath;
        private readonly string _hangfireDbPath;
        private readonly string _logPath;
        private readonly object _procLock = new();
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly List<int> _observedExitCodes = [];
        private readonly TextWriter _logWriter;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

        private Process? _currentProcess;
        private Task? _supervisorLoopTask;

        public SupervisedWebInstance(string contentRootPath)
        {
            ContentRootPath = contentRootPath;
            Directory.CreateDirectory(Path.Combine(ContentRootPath, "config"));
            Directory.CreateDirectory(Path.Combine(ContentRootPath, "data"));
            Directory.CreateDirectory(Path.Combine(ContentRootPath, "logs"));

            _dbPath = Path.Combine(ContentRootPath, "data", "nightcodeforge.db");
            _hangfireDbPath = Path.Combine(ContentRootPath, "data", "nightcodeforge_hangfire.db");
            _logPath = Path.Combine(ContentRootPath, "logs", "supervised-host.log");
            var rawWriter = new StreamWriter(new FileStream(_logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true
            };
            _logWriter = TextWriter.Synchronized(rawWriter);

            _webDllPath = typeof(NightCodeForge.Web.Components.App).Assembly.Location;
            _webProjectDir = FindWebProjectDir();
            BaseUrl = $"http://127.0.0.1:{GetAvailablePort(Interlocked.Add(ref s_nextPortSeed, 2))}";

            // Write empty user config so instance resolves strictly inside ContentRootPath
            File.WriteAllText(Path.Combine(ContentRootPath, "config", "config.json"), "{}");
        }

        public string ContentRootPath { get; }
        public string BaseUrl { get; }

        public IReadOnlyList<int> ObservedExitCodes
        {
            get
            {
                lock (_procLock)
                {
                    return _observedExitCodes.ToArray();
                }
            }
        }

        public async Task SeedDatabaseAsync(Func<AppDbContext, Task> seedAction)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={_dbPath};Pooling=False;Default Timeout=30;")
                .Options;

            await using var db = new AppDbContext(options);
            await db.EnsureDatabaseCreatedAndWalAsync();
            await db.SeedWorkspaceIdSequenceAsync(1005000);
            await seedAction(db);
            await db.SaveChangesAsync();
            SqliteConnection.ClearAllPools();
        }

        public async Task<T> QueryDatabaseAsync<T>(Func<AppDbContext, Task<T>> queryAction)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={_dbPath};Pooling=False;Default Timeout=30;")
                .Options;

            await using var db = new AppDbContext(options);
            var result = await queryAction(db);
            SqliteConnection.ClearAllPools();
            return result;
        }

        public async Task StartAsync()
        {
            SpawnChildProcess();
            _supervisorLoopTask = Task.Run(() => RunSupervisionLoopAsync(_shutdownCts.Token));
            await WaitUntilHealthyAsync(previousBootId: null, TimeSpan.FromSeconds(45));
        }

        public async Task<HandoffHealthResponse> GetHealthAsync()
        {
            var resp = await _http.GetAsync($"{BaseUrl}{HandoffEndpoints.RoutePrefix}/health");
            resp.EnsureSuccessStatusCode();
            var payload = await resp.Content.ReadFromJsonAsync<HandoffHealthResponse>();
            return payload ?? throw new InvalidOperationException("Health response was empty.");
        }

        public Task<HandoffHealthResponse> WaitForRestartWithNewBootIdAsync(string previousBootId, TimeSpan timeout, IPage? page = null) =>
            WaitUntilHealthyAsync(previousBootId, timeout, page);

        private async Task<HandoffHealthResponse> WaitUntilHealthyAsync(string? previousBootId, TimeSpan timeout, IPage? page = null)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (page != null)
                {
                    try
                    {
                        var errBanner = page.Locator("#import-error-banner");
                        if (await errBanner.CountAsync() > 0 && await errBanner.First.IsVisibleAsync())
                        {
                            var msg = await errBanner.First.InnerTextAsync();
                            Assert.Fail($"UI displayed #import-error-banner: {msg}");
                        }

                        var manualBanner = page.Locator("#import-manual-restart-banner");
                        if (await manualBanner.CountAsync() > 0 && await manualBanner.First.IsVisibleAsync())
                        {
                            var msg = await manualBanner.First.InnerTextAsync();
                            Assert.Fail($"UI displayed #import-manual-restart-banner instead of supervised restart: {msg}");
                        }
                    }
                    catch (PlaywrightException)
                    {
                        // Ignore during page reload / navigation
                    }
                }

                try
                {
                    var health = await GetHealthAsync();
                    if (health.Ready &&
                        (string.IsNullOrEmpty(previousBootId) ||
                         !string.Equals(health.BootId, previousBootId, StringComparison.Ordinal)))
                    {
                        return health;
                    }
                }
                catch (Exception)
                {
                    // Host restarting or binding port
                }

                await Task.Delay(250);
            }

            var logTail = ReadLogTail(50);
            var uiState = "(no page)";
            if (page != null)
            {
                try
                {
                    var btnText = await page.Locator("#import-execute-btn").CountAsync() > 0
                        ? await page.Locator("#import-execute-btn").InnerTextAsync()
                        : "(btn missing)";
                    var overlayCount = await page.Locator("#handoff-restarting-overlay").CountAsync();
                    uiState = $"url={page.Url}, importBtn={btnText}, overlay={overlayCount}";
                }
                catch (PlaywrightException ex)
                {
                    uiState = $"(playwright err: {ex.Message})";
                }
            }

            throw new TimeoutException(
                $"Timed out waiting for NightCodeForge.Web at {BaseUrl} (previousBootId={previousBootId ?? "(initial)"}, exitCodes=[{string.Join(",", ObservedExitCodes)}], uiState={uiState}). LogTail:\n{logTail}");
        }

        private string ReadLogTail(int maxLines)
        {
            try
            {
                var logsDir = Path.Combine(ContentRootPath, "logs");
                var candidateFiles = new List<string>();
                if (File.Exists(_logPath))
                {
                    candidateFiles.Add(_logPath);
                }

                if (Directory.Exists(logsDir))
                {
                    candidateFiles.AddRange(Directory.GetFiles(logsDir, "*.log")
                        .Where(f => !string.Equals(f, _logPath, StringComparison.OrdinalIgnoreCase)));
                }

                if (candidateFiles.Count == 0)
                {
                    return "(no log files found)";
                }

                var sb = new System.Text.StringBuilder();
                foreach (var file in candidateFiles)
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(fs);
                    var lines = reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    sb.AppendLine($"--- {Path.GetFileName(file)} ---");
                    foreach (var line in lines.TakeLast(maxLines))
                    {
                        sb.AppendLine(line);
                    }
                }

                return sb.ToString();
            }
            catch (Exception ex)
            {
                return $"(failed to read log: {ex.Message})";
            }
        }

        private async Task RunSupervisionLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Process? process;
                lock (_procLock)
                {
                    process = _currentProcess;
                }

                if (process == null)
                {
                    await Task.Delay(100, cancellationToken);
                    continue;
                }

                try
                {
                    await process.WaitForExitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var exitCode = process.ExitCode;
                lock (_procLock)
                {
                    _observedExitCodes.Add(exitCode);
                    _currentProcess = null;
                }

                process.Dispose();

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (exitCode == HandoffConstants.ExitCodeRestartRequested)
                {
                    _logWriter.WriteLine($"[SUPERVISOR] Child exited with {exitCode} (RestartRequested); restarting immediately.");
                    SpawnChildProcess();
                }
                else
                {
                    _logWriter.WriteLine($"[SUPERVISOR] Child exited with {exitCode}; supervisor stopping.");
                    break;
                }
            }
        }

        private void SpawnChildProcess()
        {
            var webRootPath = Path.Combine(_webProjectDir, "wwwroot");
            var psi = new ProcessStartInfo(
                "dotnet",
                $"\"{_webDllPath}\" --urls {BaseUrl} --contentRoot \"{ContentRootPath}\" --webroot \"{webRootPath}\"")
            {
                WorkingDirectory = ContentRootPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            psi.Environment[AppDbContext.WorkspaceIdSeedEnvironmentVariable] = "1005000";
            psi.Environment["ConnectionStrings__DefaultConnection"] = $"Data Source={_dbPath};";
            psi.Environment["ConnectionStrings__HangfireConnection"] = $"Data Source={_hangfireDbPath};";
            psi.Environment[HandoffConstants.SupervisedByLauncherEnvironmentVariable] = "1";
            E2ELlmConfiguration.ApplyTo(psi);

            var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    try { _logWriter.WriteLine($"[STDOUT] {e.Data}"); } catch (ObjectDisposedException) { }
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    try { _logWriter.WriteLine($"[STDERR] {e.Data}"); } catch (ObjectDisposedException) { }
                }
            };

            if (!proc.Start())
            {
                throw new InvalidOperationException("Failed to launch supervised NightCodeForge.Web process.");
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            lock (_procLock)
            {
                _currentProcess = proc;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _shutdownCts.CancelAsync();

            Process? proc;
            lock (_procLock)
            {
                proc = _currentProcess;
                _currentProcess = null;
            }

            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync();
                    }
                }
                catch (Exception)
                {
                    // Best-effort child shutdown
                }
                finally
                {
                    proc.Dispose();
                }
            }

            if (_supervisorLoopTask != null)
            {
                try
                {
                    await _supervisorLoopTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Ignore cancellation
                }
            }

            _http.Dispose();
            _shutdownCts.Dispose();
            await _logWriter.DisposeAsync();
        }

        private static string FindWebProjectDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "src", "NightCodeForge.Web");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }

            return AppContext.BaseDirectory;
        }

        private static int GetAvailablePort(int startingPort)
        {
            for (var port = startingPort; port < startingPort + 100; port++)
            {
                try
                {
                    using var listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    listener.Stop();
                    return port;
                }
                catch (SocketException)
                {
                    // Try next port
                }
            }

            using var fallback = new TcpListener(IPAddress.Loopback, 0);
            fallback.Start();
            var dynamicPort = ((IPEndPoint)fallback.LocalEndpoint).Port;
            fallback.Stop();
            return dynamicPort;
        }
    }
}
