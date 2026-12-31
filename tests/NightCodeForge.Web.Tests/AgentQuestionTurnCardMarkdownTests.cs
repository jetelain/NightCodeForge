using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Web.Components.Inbox;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Transcripts;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public class AgentQuestionTurnCardMarkdownTests : BunitContext
{
    public AgentQuestionTurnCardMarkdownTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ISyntaxHighlightingService, SimpleSyntaxHighlighter>();
        Services.AddSingleton<ITaskOrchestrator>(new MockTaskOrchestrator());
        Services.AddSingleton<NightCodeForge.Core.Repositories.ITaskRepository>(new NightCodeForge.Core.Repositories.InMemoryTaskRepository());
        Services.AddSingleton(TestServices.CreateToastService());
        Services.AddSingleton(WorkerStateTestHelper.Create(new Moq.Mock<NightCodeForge.Core.Interfaces.IOperationsTelemetryService>().Object));
    }

    [Fact]
    public void MultilinePromptWithChoicesAndInlineCode_RendersRichMarkdown()
    {
        var prompt = """
            We detected a conflict in `Startup.cs` when configuring `IMemoryCache`.

            Choose the preferred strategy:
            (A) Keep `AddMemoryCache()` locally
            (B) Switch to `IDistributedCache`
            (C) Defer behind a feature flag
            """;

        var cut = Render<AgentQuestionTurnCard>(p => p
            .Add(c => c.IsWaitingForAnswer, true)
            .Add(c => c.Questions, [new QuestionItem(prompt)]));

        var promptEl = cut.Find(".prompt-title .forge-markdown");
        Assert.Equal(2, promptEl.QuerySelectorAll("p").Length);
        Assert.True(promptEl.QuerySelectorAll("br").Length >= 3);
        Assert.Contains(promptEl.QuerySelectorAll("code"), el => el.TextContent == "Startup.cs");
        Assert.Contains(promptEl.QuerySelectorAll("code"), el => el.TextContent == "AddMemoryCache()");
        Assert.Contains("(A)", promptEl.TextContent);
        Assert.Contains("(B)", promptEl.TextContent);
        Assert.Contains("(C)", promptEl.TextContent);
    }

    [Fact]
    public void MultilineMarkdownRationale_RendersLabelAndMarkdownBody()
    {
        var rationale = """
            Impacts cache invalidation behavior:
            - `Local` avoids Redis dependency
            - **Distributed** keeps multi-node pods consistent
            """;

        var cut = Render<AgentQuestionTurnCard>(p => p
            .Add(c => c.IsWaitingForAnswer, true)
            .Add(c => c.Questions, [new QuestionItem("Choose cache?", rationale)]));

        var rationaleEl = cut.Find(".rationale-text");
        Assert.Contains("Context / Rationale:", rationaleEl.TextContent);

        var md = rationaleEl.QuerySelector(".forge-markdown");
        Assert.NotNull(md);
        Assert.Single(md.QuerySelectorAll("ul"));
        Assert.Equal(2, md.QuerySelectorAll("li").Length);
        Assert.Contains(md.QuerySelectorAll("code"), el => el.TextContent == "Local");
        Assert.Contains(md.QuerySelectorAll("strong"), el => el.TextContent == "Distributed");
    }

    [Fact]
    public void OptionChips_RenderSafeInlineMarkdown_ApplyAdaptiveLayout_AndSubmitRawOptionText()
    {
        const string shortCodeOption = "Use `PostgreSQL`";
        const string longWrappedOption = "**Recommended**: Migrate `OrderRepository` to async streaming\nand keep backward compatibility for batch jobs";
        const string linkOption = "Follow [Spec](https://example.com/spec)";

        string? submittedAnswer = null;
        var cut = Render<AgentQuestionTurnCard>(p => p
            .Add(c => c.IsWaitingForAnswer, true)
            .Add(c => c.Questions, [new QuestionItem("Pick implementation:", null, [shortCodeOption, longWrappedOption, linkOption])])
            .Add(c => c.OnAnswerSubmitted, (string ans) => submittedAnswer = ans));

        var buttons = cut.FindAll("button.option-btn");
        Assert.Equal(3, buttons.Count);

        // Short inline-code option stays compact pill
        Assert.DoesNotContain(QuestionPresentationHelper.LongOptionCssClass, buttons[0].ClassName ?? string.Empty);
        Assert.Single(buttons[0].QuerySelectorAll("code"));
        Assert.Empty(buttons[0].QuerySelectorAll("a"));
        Assert.Empty(buttons[0].QuerySelectorAll("p"));

        // Long multiline option gets wrapped card class with safe inline markup
        Assert.Contains(QuestionPresentationHelper.LongOptionCssClass, buttons[1].ClassName ?? string.Empty);
        Assert.Single(buttons[1].QuerySelectorAll("strong"));
        Assert.Single(buttons[1].QuerySelectorAll("code"));
        Assert.Single(buttons[1].QuerySelectorAll("br"));
        Assert.Empty(buttons[1].QuerySelectorAll("a"));
        Assert.Empty(buttons[1].QuerySelectorAll("p"));

        // Link option unwraps <a> cleanly inside <button>
        Assert.Empty(buttons[2].QuerySelectorAll("a"));
        Assert.Contains("Follow Spec", buttons[2].TextContent);

        // Clicking long multiline option populates textarea with exact raw optionText and submits exact raw optionText
        buttons[1].Click();
        var textarea = cut.Find("textarea.question-textarea");
        Assert.Equal(longWrappedOption, textarea.GetAttribute("value"));

        cut.Find("button.submit-answer-btn").Click();
        Assert.Equal(longWrappedOption, submittedAnswer);
    }

    [Fact]
    public void AnsweredCard_WithFencedCodeBlock_RendersPreCodeAndMatchesRawOptionSelection()
    {
        const string markdownOption = "Use `Redis`";
        const string fencedAnswer = """
            Use this config:

            ```csharp
            builder.Services.AddStackExchangeRedisCache(o => { });
            ```
            """;

        var cut = Render<AgentQuestionTurnCard>(p => p
            .Add(c => c.IsWaitingForAnswer, false)
            .Add(c => c.Questions, [new QuestionItem("Cache config?", null, [markdownOption, "Use `Memory`"])])
            .Add(c => c.Answer, fencedAnswer));

        var answerMd = cut.Find(".agent-question-answer-content .forge-markdown");
        Assert.Single(answerMd.QuerySelectorAll("pre"));
        var code = answerMd.QuerySelector("pre code");
        Assert.NotNull(code);
        Assert.Contains("AddStackExchangeRedisCache", code.TextContent);

        // Also verify raw markdown option matching works via StageConversationParser.IsOptionSelected
        var cutSelected = Render<AgentQuestionTurnCard>(p => p
            .Add(c => c.IsWaitingForAnswer, false)
            .Add(c => c.Questions, [new QuestionItem("Cache?", null, [markdownOption, "Use `Memory`"])])
            .Add(c => c.Answer, markdownOption));

        var buttons = cutSelected.FindAll("button.option-btn");
        Assert.Contains("answered-selected", buttons[0].ClassName ?? string.Empty);
        Assert.DoesNotContain("answered-selected", buttons[1].ClassName ?? string.Empty);
    }

    [Fact]
    public void LinkContext_RewritesLinksInPromptRationaleAndAnswer_AndWorkspaceIdPrefixesTaskHeaderLink()
    {
        var linkContext = MarkdownLinkContext.ForGeneralWorkspace(7, "main");
        var cut = Render<AgentQuestionTurnCard>(p => p
            .Add(c => c.TaskId, 42)
            .Add(c => c.TaskTitle, "Update rules")
            .Add(c => c.WorkspaceId, 7)
            .Add(c => c.LinkContext, linkContext)
            .Add(c => c.IsWaitingForAnswer, false)
            .Add(c => c.Questions, [new QuestionItem("Check [AGENTS.md](AGENTS.md)?", "See [AGENTS.md](AGENTS.md) rules.")])
            .Add(c => c.Answer, "Updated per [AGENTS.md](AGENTS.md)."));

        Assert.Equal("/w/7/inspector/42", cut.Find("#task-link-42").GetAttribute("href"));

        var promptLink = cut.Find(".prompt-title a");
        var rationaleLink = cut.Find(".rationale-text a");
        var answerLink = cut.Find(".agent-question-answer-content a");

        Assert.Equal("/w/7/memory?scope=shared&path=AGENTS.md", promptLink.GetAttribute("href"));
        Assert.Equal("/w/7/memory?scope=shared&path=AGENTS.md", rationaleLink.GetAttribute("href"));
        Assert.Equal("/w/7/memory?scope=shared&path=AGENTS.md", answerLink.GetAttribute("href"));
    }

    [Fact]
    public void QuestionCard_WiresWorkspacePrefixedTaskLink_AndFallbackWhenWorkspaceMissing()
    {
        var questionWithWs = new Question
        {
            Id = 10,
            TaskId = 55,
            Prompt = "Check [AGENTS.md](AGENTS.md)",
            ForgeTask = new ForgeTask
            {
                Id = 55,
                WorkspaceId = 9,
                Title = "Task with WS",
                Workspace = new Workspace { Id = 9, Name = "MainRepo", DefaultBaseBranch = "main" }
            }
        };

        var cutWithWs = Render<QuestionCard>(p => p.Add(c => c.Question, questionWithWs));
        Assert.Equal("/w/9/inspector/55", cutWithWs.Find("#task-link-10").GetAttribute("href"));
        Assert.Equal("/w/9/memory?scope=shared&path=AGENTS.md", cutWithWs.Find(".prompt-title a").GetAttribute("href"));

        var questionWithoutWs = new Question
        {
            Id = 11,
            TaskId = 56,
            Prompt = "Plain question"
        };

        var cutWithoutWs = Render<QuestionCard>(p => p.Add(c => c.Question, questionWithoutWs));
        Assert.Equal("/inspector/56", cutWithoutWs.Find("#task-link-11").GetAttribute("href"));
    }

    [Fact]
    public void ToolCallCard_AskPreview_PreservesMultilineMarkdownAndRendersSafeInlineOptions()
    {
        var args = """
            {
                "questions": [
                    {
                        "prompt": "Line one with `code`\nLine two\n\nSecond paragraph",
                        "rationale": "First reason\n- Item A",
                        "options": ["Use `A`", "Read [Docs](https://example.com)"]
                    }
                ]
            }
            """;

        var cut = Render<ToolCallCard>(p => p
            .Add(c => c.ToolName, CanonicalToolNames.Ask)
            .Add(c => c.Arguments, args)
            .Add(c => c.InitiallyExpanded, true));

        var promptMd = cut.Find(".tool-ask-prompt.forge-markdown");
        Assert.Equal(2, promptMd.QuerySelectorAll("p").Length);
        Assert.NotEmpty(promptMd.QuerySelectorAll("br"));
        Assert.Contains(promptMd.QuerySelectorAll("code"), el => el.TextContent == "code");

        var rationaleMd = cut.Find(".tool-ask-rationale.forge-markdown");
        Assert.Single(rationaleMd.QuerySelectorAll("ul"));

        var optionTags = cut.FindAll(".tool-ask-option");
        Assert.Equal(2, optionTags.Count);
        Assert.Single(optionTags[0].QuerySelectorAll("code"));
        Assert.Empty(optionTags[1].QuerySelectorAll("a"));
        Assert.Empty(optionTags[1].QuerySelectorAll("p"));
    }
}
