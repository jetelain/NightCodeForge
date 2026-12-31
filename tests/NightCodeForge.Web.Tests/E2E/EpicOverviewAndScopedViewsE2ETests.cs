using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Web.Tests.E2E;

/// <summary>
/// Playwright E2E test covering Step 12.54D:
/// 1. Viewing the Epics portfolio overview (🎯 Epics)
/// 2. Scoping Kanban board & Visual DAG to an Epic (verifying external prerequisite ghost node & Epic Verification Gate sink node)
/// 3. Signing off a Ready Epic via Approve & Close Epic
/// </summary>
[Collection("PlaywrightUiE2E")]
[Trait("Category", "E2E")]
public class EpicOverviewAndScopedViewsE2ETests : IAsyncLifetime
{
    private readonly PlaywrightWebHostFixture _fixture;
    private IBrowserContext _context = default!;
    private IPage _page = default!;

    public EpicOverviewAndScopedViewsE2ETests(PlaywrightWebHostFixture fixture)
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
        if (_page != null)
        {
            try { await _page.CloseAsync(); }
            catch (Exception ex) { Console.Error.WriteLine($"[E2E teardown] Page close warning: {ex.Message}"); }
        }

        if (_context != null)
        {
            try { await _context.CloseAsync(); }
            catch (Exception ex) { Console.Error.WriteLine($"[E2E teardown] Context close warning: {ex.Message}"); }
        }
    }

    [Fact]
    public async Task EpicsOverview_ScopedKanban_ScopedDagWithGhostAndSink_AndApproveAndCloseEpic()
    {
        int wsId = 0;
        int epicId = 0;
        int childId = 0;
        int extPrereqId = 0;

        await _fixture.SeedDatabaseAsync(async db =>
        {
            var ws = new Workspace
            {
                Name = "Epic E2E Workspace",
                RepositoryPath = _fixture.CreateTempWorkspaceDirectory("epic_e2e"),
                DefaultBaseBranch = "main",
                ExecutionMode = ExecutionMode.BareHost,
                CreatedAt = DateTime.UtcNow
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();
            wsId = ws.Id;

            var epicWf = await db.WorkflowDefinitions.FirstAsync(w =>
                w.Code == StandardWorkflowDefinitions.EpicVerificationCode);
            var stdWf = await db.WorkflowDefinitions.FirstAsync(w =>
                w.Code == StandardWorkflowDefinitions.Standard3AgentCode);

            var bag = new PipelineDataBag();
            bag.Set(PipelineDataBagKeys.EpicVerificationRounds, new List<EpicVerificationRoundRecord>
            {
                new(1, DateTime.UtcNow, "epic-verify", "qwen3", true, 12, 12, 0, "Green baseline", EpicVerificationVerdict.Passed, "All business goals verified.", [])
            });

            var epic = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Kind = TaskKind.Epic,
                WorkflowId = epicWf.Id,
                Title = "Billing Modernization",
                Description = "Deliver consolidated invoicing and automated reconciliation.",
                Status = TaskOverallStatus.Ready,
                Priority = TaskPriority.High,
                BaseBranch = "main",
                PipelineDataJson = bag.ToJson()
            };
            var otherEpic = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Kind = TaskKind.Epic,
                WorkflowId = epicWf.Id,
                Title = "Identity Foundation",
                Status = TaskOverallStatus.Open,
                Priority = TaskPriority.Normal,
                BaseBranch = "main"
            };
            db.Tasks.AddRange(epic, otherEpic);
            await db.SaveChangesAsync();
            epicId = epic.Id;

            var extPrereq = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Kind = TaskKind.Task,
                ParentTaskId = otherEpic.Id,
                WorkflowId = stdWf.Id,
                Title = "OAuth2 Provider Setup",
                Status = TaskOverallStatus.Closed,
                Priority = TaskPriority.Normal,
                BaseBranch = "main"
            };
            var child = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Kind = TaskKind.Task,
                ParentTaskId = epic.Id,
                WorkflowId = stdWf.Id,
                Title = "Invoice Ledger API",
                Status = TaskOverallStatus.Closed,
                Priority = TaskPriority.High,
                BaseBranch = "main"
            };
            db.Tasks.AddRange(extPrereq, child);
            await db.SaveChangesAsync();
            extPrereqId = extPrereq.Id;
            childId = child.Id;

            db.TaskDependencies.Add(new TaskDependency
            {
                TaskId = child.Id,
                DependsOnTaskId = extPrereq.Id
            });
            await db.SaveChangesAsync();
        });

        // 1. Navigate to Backlog and open Epics portfolio view
        await _page.GotoAsync($"{_fixture.BaseUrl}/w/{wsId}/backlog", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await _page.WaitForSelectorAsync("#btn-view-epics");
        await _page.WaitForTimeoutAsync(1000);

        var epicCard = _page.Locator($"[data-testid='epic-card-{epicId}']");
        await PlaywrightWebHostFixture.ClickUntilVisibleAsync(_page.Locator("#btn-view-epics"), epicCard, TimeSpan.FromSeconds(15));
        Assert.Contains("Billing Modernization", await epicCard.InnerTextAsync());
        Assert.Contains("Ready for Sign-Off", await _page.Locator($"[data-testid='epic-lifecycle-badge-{epicId}']").InnerTextAsync());

        // 2. Scope Kanban to the Epic
        await _page.ClickAsync($"#btn-epic-kanban-{epicId}");
        await _page.WaitForSelectorAsync("[data-testid='epic-context-header']");
        await _page.WaitForSelectorAsync($"#kanban-card-{childId}");

        // 3. Navigate directly to scoped Visual DAG route & verify ghost + sink nodes
        await _page.GotoAsync($"{_fixture.BaseUrl}/w/{wsId}/epics/{epicId}?view=dag", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await _page.WaitForSelectorAsync($"[data-testid='dag-ghost-node-{extPrereqId}']");
        await _page.WaitForSelectorAsync($"[data-testid='dag-epic-sink-{epicId}']");
        await _page.WaitForTimeoutAsync(1000);

        // 4. Approve & Close Epic from pinned context header (retry click across SignalR hydration)
        var closedLifecycle = _page.Locator("[data-testid='epic-context-lifecycle']:has-text('Closed')");
        await PlaywrightWebHostFixture.ClickUntilVisibleAsync(_page.Locator("#btn-epic-context-approve"), closedLifecycle, TimeSpan.FromSeconds(15));

        // Verify persisted DB state
        await _fixture.SeedDatabaseAsync(async db =>
        {
            var updated = await db.Tasks.FirstAsync(t => t.Id == epicId);
            Assert.Equal(TaskOverallStatus.Closed, updated.Status);
        });
    }
}
