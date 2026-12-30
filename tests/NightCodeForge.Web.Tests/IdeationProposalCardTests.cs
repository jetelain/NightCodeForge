using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Web.Components.Ideation;
using NightCodeForge.Web.Services;

namespace NightCodeForge.Web.Tests;

public class IdeationProposalCardTests : BunitContext
{
    public IdeationProposalCardTests()
    {
        Services.AddSingleton(TestServices.CreateToastService());
        TestServices.AddDefaultWebUiServices(Services);
    }

    [Fact]
    public void RendersTitleDescriptionAndPriority()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Refactor Telemetry Hub",
            Description = "Improve SignalR broadcast throughput",
            Priority = 3
        };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal));

        var titleInput = cut.Find("input.proposal-title-input");
        Assert.Equal("Refactor Telemetry Hub", titleInput.GetAttribute("value"));

        var prioritySelect = cut.Find("select.proposal-priority-select");
        Assert.Equal("3", prioritySelect.GetAttribute("value"));

        // Defaults to preview mode
        var previewContainer = cut.Find(".proposal-desc-preview");
        Assert.Contains("Improve SignalR broadcast throughput", previewContainer.InnerHtml);

        // Click Edit Scope tab to view textarea
        var editBtn = cut.FindAll("button.proposal-tab-btn").First(b => b.TextContent.Contains("Edit Scope"));
        editBtn.Click();

        var descTextarea = cut.Find("textarea.proposal-desc-textarea");
        Assert.Equal("Improve SignalR broadcast throughput", descTextarea.GetAttribute("value"));
    }

    [Fact]
    public void DefaultPreviewMode_DisplaysMarkdownRenderer_AndCanToggleToEdit()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Doc update",
            Description = "### Acceptance Criteria\n- Step 1\n- Step 2"
        };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal));

        // In preview mode by default
        var previewContainer = cut.Find(".proposal-desc-preview");
        Assert.Contains("Acceptance Criteria", previewContainer.InnerHtml);

        // Switch to Edit Scope
        var editBtn = cut.FindAll("button.proposal-tab-btn").First(b => b.TextContent.Contains("Edit Scope"));
        editBtn.Click();

        var descTextarea = cut.Find("textarea.proposal-desc-textarea");
        Assert.Contains("Acceptance Criteria", descTextarea.GetAttribute("value"));

        // Switch back to Preview
        var previewBtn = cut.FindAll("button.proposal-tab-btn").First(b => b.TextContent.Contains("Preview"));
        previewBtn.Click();

        Assert.NotNull(cut.Find(".proposal-desc-preview"));
    }

    [Fact]
    public void ToggleDependencies_AllowsSelectingWorkspaceTasks()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "New Task"
        };

        var tasks = new List<ForgeTask>
        {
            new() { Id = 101, Title = "Prerequisite Task 1", Status = TaskOverallStatus.Open },
            new() { Id = 102, Title = "Prerequisite Task 2", Status = TaskOverallStatus.Suggested }
        };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal)
            .Add(p => p.WorkspaceTasks, tasks));

        // Open accordion
        cut.Find("button.dependency-toggle-btn").Click();

        var checkboxes = cut.FindAll(".dependency-item-checkbox input[type='checkbox']");
        Assert.Equal(2, checkboxes.Count);

        // Check task 101
        checkboxes[0].Change(true);
        Assert.Contains(101, proposal.SelectedDependencyIds);

        // Uncheck task 101 - re-query after re-render
        cut.FindAll(".dependency-item-checkbox input[type='checkbox']")[0].Change(false);
        Assert.DoesNotContain(101, proposal.SelectedDependencyIds);
    }

    [Fact]
    public void ToggleDependencies_DisplaysSequentialDependenciesHint_WhenPresent()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Dependent Task",
            DependsOnTitles = new List<string> { "Predecessor Task A", "Predecessor Task B" }
        };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal));

        // Open accordion
        cut.Find("button.dependency-toggle-btn").Click();

        var hintPanel = cut.Find(".dependency-implicit-hint");
        Assert.NotNull(hintPanel);
        Assert.Contains("Predecessor Task A", hintPanel.InnerHtml);
        Assert.Contains("Predecessor Task B", hintPanel.InnerHtml);
    }

    [Fact]
    public void ClickAddToBacklog_TriggersCallback()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Implement Auth Service"
        };

        IdeationProposalViewModel? addedProposal = null;

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal)
            .Add(p => p.OnAddToBacklog, EventCallback.Factory.Create<IdeationProposalViewModel>(this, p => addedProposal = p)));

        cut.Find("button.keep-suggestion-btn").Click();

        Assert.NotNull(addedProposal);
        Assert.Same(proposal, addedProposal);
    }

    [Fact]
    public void ClickApproveAndQueue_TriggersOnApproveAndQueueCallback()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Approve Directly",
            MergeMode = MergeMode.Automatic
        };

        IdeationProposalViewModel? approvedProposal = null;

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal)
            .Add(p => p.OnApproveAndQueue, EventCallback.Factory.Create<IdeationProposalViewModel>(this, p => approvedProposal = p)));

        cut.Find("button.approve-queue-btn").Click();

        Assert.NotNull(approvedProposal);
        Assert.Same(proposal, approvedProposal);
        Assert.Equal(MergeMode.Automatic, approvedProposal!.MergeMode);
    }

    [Fact]
    public void WhenAdded_AutoCollapsesToSummaryRow_AndExpandsToShowBannerAndDisabledInputs()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Completed Formulation",
            PersistedStatus = TaskOverallStatus.Suggested,
            CreatedTaskId = 42
        };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal));

        // Auto-collapsed by default for saved suggestion
        var summary = cut.Find("[data-testid='proposal-collapsed-summary']");
        Assert.Contains("Saved #42", summary.TextContent);
        Assert.Contains("Completed Formulation", summary.TextContent);
        Assert.Empty(cut.FindAll("input.proposal-title-input"));

        // Expand on click to inspect full read-only card
        cut.Find("button.proposal-collapsed-expand-btn").Click();

        var banner = cut.Find(".proposal-success-box");
        Assert.Contains("Saved as Suggestion: ForgeTask #42 (Suggested)", banner.TextContent);

        var titleInput = cut.Find("input.proposal-title-input");
        Assert.True(titleInput.HasAttribute("disabled"));

        Assert.Empty(cut.FindAll("button.keep-suggestion-btn"));
        Assert.Empty(cut.FindAll("button.approve-queue-btn"));

        // Collapse again via header chevron
        cut.Find("button.proposal-collapsed-chevron-btn").Click();
        Assert.NotNull(cut.Find("[data-testid='proposal-collapsed-summary']"));
    }

    [Fact]
    public void WhenAdded_AndTaskPresentInWorkspaceTasks_DisplaysActualTaskStatus()
    {
        var wsState = Services.GetRequiredService<WorkspaceStateService>();
        wsState.SetActiveWorkspace(new Workspace
        {
            Id = 7,
            Name = "WS",
            RepositoryPath = "/repos/ws",
            DefaultBaseBranch = "main"
        });

        var proposal = new IdeationProposalViewModel
        {
            Title = "Track per-model cost",
            PersistedStatus = TaskOverallStatus.Open,
            CreatedTaskId = 178
        };

        var workspaceTasks = new List<ForgeTask>
        {
            new() { Id = 178, WorkspaceId = 7, Title = "Track per-model cost", Status = TaskOverallStatus.Open }
        };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal)
            .Add(p => p.WorkspaceTasks, workspaceTasks));

        // Collapsed summary exposes quick links immediately
        var summary = cut.Find("[data-testid='proposal-collapsed-summary']");
        Assert.Contains("Queued #178", summary.TextContent);
        Assert.Equal("/w/7/tasks/178", cut.Find("a.task-link").GetAttribute("href"));
        Assert.Equal("/w/7/backlog", cut.Find("a.backlog-link").GetAttribute("href"));

        // Expanding shows full status banner
        cut.Find("button.proposal-collapsed-expand-btn").Click();

        var banner = cut.Find(".proposal-success-box");
        Assert.Contains("Approved & Queued: ForgeTask #178 (Open)", banner.TextContent);
        Assert.DoesNotContain("(Suggested)", banner.TextContent);
        Assert.Equal("/w/7/tasks/178", cut.Find("a.task-link").GetAttribute("href"));
        Assert.Equal("/w/7/backlog", cut.Find("a.backlog-link").GetAttribute("href"));
    }

    [Fact]
    public void ClickDismiss_TriggersCallback()
    {
        var proposal = new IdeationProposalViewModel
        {
            Title = "Task to dismiss"
        };

        IdeationProposalViewModel? dismissedProposal = null;

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal)
            .Add(p => p.OnDiscard, EventCallback.Factory.Create<IdeationProposalViewModel>(this, p => dismissedProposal = p)));

        cut.Find("button.discard-btn").Click();

        Assert.NotNull(dismissedProposal);
        Assert.Same(proposal, dismissedProposal);
    }

    [Fact]
    public void PrioritySelect_ContainsAllFiveStandardPriorityLevelsAndLabels()
    {
        var proposal = new IdeationProposalViewModel { Title = "Priority Test" };

        var cut = Render<IdeationProposalCard>(parameters => parameters
            .Add(p => p.Proposal, proposal));

        var options = cut.FindAll("select.proposal-priority-select option");
        Assert.Equal(5, options.Count);

        Assert.Equal("1", options[0].GetAttribute("value"));
        Assert.Equal("P1 · Critical", options[0].TextContent.Trim());

        Assert.Equal("2", options[1].GetAttribute("value"));
        Assert.Equal("P2 · High", options[1].TextContent.Trim());

        Assert.Equal("3", options[2].GetAttribute("value"));
        Assert.Equal("P3 · Normal", options[2].TextContent.Trim());

        Assert.Equal("4", options[3].GetAttribute("value"));
        Assert.Equal("P4 · Low", options[3].TextContent.Trim());

        Assert.Equal("5", options[4].GetAttribute("value"));
        Assert.Equal("P5 · Trivial", options[4].TextContent.Trim());
    }

    [Fact]
    public void PreviewMode_WithoutWorkspaceStateService_FallsBackCleanlyAndNeutralizesWorkspacePaths()
    {
        using var noWsCtx = new BunitContext();
        noWsCtx.Services.AddSingleton(TestServices.CreateToastService());

        var proposal = new IdeationProposalViewModel
        {
            Title = "Fallback Test",
            Description = "See [mem](/workspace/memory/MEMORY.md) and [ext](https://example.com)."
        };

        var cut = noWsCtx.Render<IdeationProposalCard>(p => p.Add(x => x.Proposal, proposal));
        var links = cut.FindAll(".proposal-desc-preview a");

        Assert.Equal(2, links.Count);
        Assert.Equal(string.Empty, links[0].GetAttribute("href"));
        Assert.Equal("https://example.com", links[1].GetAttribute("href"));
    }

    [Fact]
    public void PreviewMode_WithWorkspaceStateAndWorkspaceTasks_ResolvesTaskLinksDirectly()
    {
        var wsState = Services.GetRequiredService<WorkspaceStateService>();
        wsState.SetActiveWorkspace(new Workspace
        {
            Id = 7,
            Name = "WS",
            RepositoryPath = "/repos/ws",
            DefaultBaseBranch = "main"
        });

        var workspaceTasks = new[]
        {
            new ForgeTask { Id = 42, WorkspaceId = 7, Title = "My Task" }
        };
        var proposal = new IdeationProposalViewModel
        {
            Title = "Task Link Card",
            Description = "Depends on [task](docs/tasks/2026-11-26-my-task.md)."
        };

        var cut = Render<IdeationProposalCard>(p => p
            .Add(x => x.Proposal, proposal)
            .Add(x => x.WorkspaceTasks, workspaceTasks));

        var link = Assert.Single(cut.FindAll(".proposal-desc-preview a"));
        Assert.Equal("/w/7/tasks/42", link.GetAttribute("href"));
    }
}
