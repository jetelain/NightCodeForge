using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests.E2E;

/// <summary>
/// Playwright E2E acceptance test for Step 12.55C: Sandbox Customization Settings UI.
/// Verifies Global &amp; Workspace Settings navigation, non-secret env var creation,
/// reserved variable validation error display, read-only badge, and effective preview.
/// </summary>
[Collection("PlaywrightUiE2E")]
[Trait("Category", "E2E")]
public class SandboxCustomizationE2ETests : IAsyncLifetime
{
    private const string GlobalEnvName = "E2E_GLOBAL_FLAG";

    private readonly PlaywrightWebHostFixture _fixture;
    private IBrowserContext _context = default!;
    private IPage _page = default!;

    public SandboxCustomizationE2ETests(PlaywrightWebHostFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _context = await _fixture.CreateContextAsync();
        _page = await _context.NewPageAsync();
        _page.SetDefaultTimeout(30000);
    }

    public async Task DisposeAsync()
    {
        await _fixture.SeedDatabaseAsync(async db =>
        {
            var leftover = await db.SandboxEnvVarDefinitions
                .Where(e => e.WorkspaceId == null && e.Name == GlobalEnvName)
                .ToListAsync();
            if (leftover.Count > 0)
            {
                db.SandboxEnvVarDefinitions.RemoveRange(leftover);
                await db.SaveChangesAsync();
            }
        });

        if (_page != null)
        {
            await _page.CloseAsync();
        }

        if (_context != null)
        {
            await _context.CloseAsync();
        }
    }

    [Fact]
    public async Task Settings_SandboxEnvTabs_CreateEnvVar_RejectReservedName_AndShowReadOnlyPreview()
    {
        var tempRepoPath = _fixture.CreateTempWorkspaceDirectory("sandbox_custom_e2e_repo");
        var ws = new Workspace
        {
            Name = "Sandbox Custom E2E Repo",
            RepositoryPath = tempRepoPath,
            DefaultBaseBranch = "main",
            ExecutionMode = ExecutionMode.BareHost,
            CreatedAt = DateTime.UtcNow
        };

        await _fixture.SeedDatabaseAsync(async db =>
        {
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();
        });

        // 1. Navigate to Global Settings -> Sandbox Env & Refs via query string
        await _page.GotoAsync($"{_fixture.BaseUrl}/settings?scope=global&tab=sandbox-env", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await _page.Locator("#global-sandbox-customization-tab").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
        await _page.WaitForTimeoutAsync(1000);

        var globalTabText = await _page.Locator("#global-ref-mounts-section").TextContentAsync();
        Assert.Contains(SandboxCustomizationUiConstants.ReadOnlyBadgeLabel, globalTabText);

        var globalRow = _page.Locator($"[data-global-env-name='{GlobalEnvName}']");
        await _page.FillAsync("#global-env-name-input", GlobalEnvName);
        await _page.FillAsync("#global-env-value-input", "enabled");
        await PlaywrightWebHostFixture.ClickUntilVisibleAsync(_page.Locator("#global-env-add-btn"), globalRow, TimeSpan.FromSeconds(15));

        // 2. Navigate to Workspace Settings -> Env & Refs via query string
        await _page.GotoAsync($"{_fixture.BaseUrl}/w/{ws.Id}/settings?scope=workspace&tab=sandbox-env", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await _page.Locator("#workspace-sandbox-customization-tab").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 15000 });
        await _page.WaitForTimeoutAsync(1000);

        var refSectionText = await _page.Locator("#ws-ref-mounts-section").TextContentAsync();
        Assert.Contains(SandboxCustomizationUiConstants.ReadOnlyBadgeLabel, refSectionText);

        // 3. Reserved env var name shows inline validation error
        await _page.FillAsync("#ws-env-name-input", "PATH");
        await _page.FillAsync("#ws-env-value-input", "/invalid");
        var err = _page.Locator("#ws-env-form-error");
        await PlaywrightWebHostFixture.ClickUntilVisibleAsync(_page.Locator("#ws-env-add-btn"), err, TimeSpan.FromSeconds(15));
        Assert.Contains("reserved", await err.TextContentAsync(), StringComparison.OrdinalIgnoreCase);

        // 4. Create valid non-secret workspace env var and verify preview lists it
        await _page.FillAsync("#ws-env-name-input", "E2E_WS_URL");
        await _page.FillAsync("#ws-env-value-input", "https://e2e.local");
        await PlaywrightWebHostFixture.ClickUntilVisibleAsync(_page.Locator("#ws-env-add-btn"), _page.Locator("[data-ws-local-env='E2E_WS_URL']"), TimeSpan.FromSeconds(15));

        var stdPreview = await _page.Locator("#ws-preview-standard-card").TextContentAsync();
        var ideaPreview = await _page.Locator("#ws-preview-ideation-card").TextContentAsync();
        Assert.Contains("E2E_WS_URL", stdPreview);
        Assert.Contains("E2E_WS_URL", ideaPreview);
    }
}
