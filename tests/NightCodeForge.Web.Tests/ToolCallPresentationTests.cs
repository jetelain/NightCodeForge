using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Repositories;
using NightCodeForge.Web.Components.Monitoring;
using NightCodeForge.Web.Components.Transcripts;
using NightCodeForge.Web.Services;
using Xunit;

namespace NightCodeForge.Web.Tests;

public sealed class ToolCallPresentationTests : BunitContext
{
    private readonly SimpleSyntaxHighlighter _highlighter = new();

    public ToolCallPresentationTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton<ISyntaxHighlightingService>(_highlighter);
        Services.AddSingleton<ITaskRepository>(new InMemoryTaskRepository());
        Services.AddSingleton<NightCodeForge.Core.Workflow.ITaskOrchestrator>(new MockTaskOrchestrator());
    }

    [Theory]
    [InlineData("read", CanonicalToolNames.Read)]
    [InlineData("view_file", CanonicalToolNames.Read)]
    [InlineData("mcp:fs.read_file", CanonicalToolNames.Read)]
    [InlineData("edit", CanonicalToolNames.Edit)]
    [InlineData("EditFile", CanonicalToolNames.Edit)]
    [InlineData("multi_replace_file_content", CanonicalToolNames.Edit)]
    [InlineData("write", CanonicalToolNames.Write)]
    [InlineData("write_file", CanonicalToolNames.Write)]
    [InlineData("bash", CanonicalToolNames.Bash)]
    [InlineData("run_command", CanonicalToolNames.Bash)]
    [InlineData("ask", CanonicalToolNames.Ask)]
    [InlineData("web_search", CanonicalToolNames.WebSearch)]
    [InlineData("search_web", CanonicalToolNames.WebSearch)]
    [InlineData("propose_tasks", CanonicalToolNames.ProposeTasks)]
    [InlineData("propose_task", CanonicalToolNames.ProposeTasks)]
    [InlineData("request_changes", CanonicalToolNames.RequestChanges)]
    [InlineData("reject_implementation", CanonicalToolNames.RequestChanges)]
    [InlineData("load_skill", CanonicalToolNames.LoadSkill)]
    [InlineData("read_skill_resource", CanonicalToolNames.ReadSkillResource)]
    [InlineData("run_skill_script", CanonicalToolNames.RunSkillScript)]
    [InlineData("get_task", CanonicalToolNames.GetTask)]
    [InlineData("edit_task", CanonicalToolNames.EditTask)]
    [InlineData("set_task_priority", CanonicalToolNames.SetTaskPriority)]
    [InlineData("rework_priorities", CanonicalToolNames.ReworkPriorities)]
    [InlineData("remove_task", CanonicalToolNames.RemoveTask)]
    [InlineData("custom_mcp_tool", null)]
    public void ResolveCanonicalToolName_ResolvesAllCanonicalAliasesAndPrefixes(string raw, string? expected)
    {
        Assert.Equal(expected, ToolCallPresentationParser.ResolveCanonicalToolName(raw));
    }

    [Fact]
    public void Parse_Edit_SingleSnakeCaseAndReplaceAll_BuildsUnifiedDiffAndFileLink()
    {
        var context = MarkdownLinkContext.ForGeneralWorkspace(3, "feature/demo");
        var args = """
            {
                "path": "src/App.cs",
                "old_text": "var x = 1;\nvar y = 2;",
                "new_text": "var x = 1;\nvar y = 42;\nvar z = 3;",
                "replace_all": true
            }
            """;

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Edit,
            args,
            "Successfully applied 1 edit(s) (2 occurrence(s) replaced) to 'src/App.cs'.",
            isError: false,
            isRunning: false,
            _highlighter,
            context);

        Assert.Equal(ToolCallPreviewKind.Edit, model.PreviewKind);
        Assert.Equal("replace_all", model.HeaderSecondaryBadge);
        Assert.NotNull(model.Edit);
        Assert.True(model.Edit.ReplaceAll);
        Assert.Equal(2, model.Edit.AddedCount);
        Assert.Equal(1, model.Edit.RemovedCount);
        Assert.Contains("src/App.cs (+2 -1)", model.HeaderSummary);
        Assert.Equal("/w/3/files?ref=feature%2Fdemo&path=src%2FApp.cs", model.Edit.FileViewerUrl);
        Assert.Single(model.Edit.Chunks);
        Assert.Contains(model.Edit.Chunks[0].DiffLines, l => l.Kind == ToolDiffLineKind.Inserted && l.HighlightedHtml.Contains("tok-keyword"));
        Assert.Contains(model.Edit.Chunks[0].DiffLines, l => l.Kind == ToolDiffLineKind.Deleted && l.Text.Contains("var y = 2;"));
    }

    [Fact]
    public void Parse_Edit_MultiChunkCamelAndSnakeCase_AggregatesStats()
    {
        var args = """
            {
                "file_path": "src/Service.cs",
                "edits": [
                    { "oldText": "public int A = 1;", "newText": "public int A = 2;" },
                    { "old_text": "public int B = 3;", "new_text": "public int B = 4;\npublic int C = 5;", "replace_all": true }
                ]
            }
            """;

        var model = ToolCallPresentationParser.Parse(
            "replace_file_content",
            args,
            "ok",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.Edit, model.PreviewKind);
        Assert.NotNull(model.Edit);
        Assert.Equal(2, model.Edit.Chunks.Count);
        Assert.Equal(3, model.Edit.AddedCount);
        Assert.Equal(2, model.Edit.RemovedCount);
        Assert.True(model.Edit.ReplaceAll);
        Assert.False(model.Edit.Chunks[0].ReplaceAll);
        Assert.True(model.Edit.Chunks[1].ReplaceAll);
    }

    [Fact]
    public void Parse_Write_ComputesLineCountFromArgsAndUnescapesContent()
    {
        var context = MarkdownLinkContext.ForGeneralWorkspace(2, "main");
        var args = """{"path":"src/Hello.cs","content":"using System;\n\npublic class Hello {}\n"}""";

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Write,
            args,
            "Successfully wrote 37 bytes to 'src/Hello.cs'.",
            isError: false,
            isRunning: false,
            _highlighter,
            context);

        Assert.Equal(ToolCallPreviewKind.Write, model.PreviewKind);
        Assert.NotNull(model.Write);
        Assert.Equal(3, model.Write.LineCount);
        Assert.Equal(37, model.Write.ByteCount);
        Assert.Equal("C#", model.Write.LanguageLabel);
        Assert.Contains("3 lines", model.HeaderSummary);
        Assert.Equal("/w/2/files?ref=main&path=src%2FHello.cs", model.Write.FileViewerUrl);
        Assert.Contains("tok-keyword", model.Write.HighlightedLines[0]);
        Assert.DoesNotContain("\\n", model.Write.RawContent);
    }

    [Fact]
    public void Parse_Read_StripsLinePrefixesAndDerivesRangeWithoutOffsetLimit()
    {
        var context = MarkdownLinkContext.ForGeneralWorkspace(5, "dev");
        var args = """{"path":"src/Program.cs"}""";
        var output = "   42 | using System;\n   43 | Console.WriteLine(\"hi\");\n   44 | return 0;\n\n[Output truncated: reached 64 KB limit at line 44 of 200. Use 'offset' (e.g. offset: 45) and 'limit' to read remaining lines.]";

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Read,
            args,
            output,
            isError: false,
            isRunning: false,
            _highlighter,
            context);

        Assert.Equal(ToolCallPreviewKind.Read, model.PreviewKind);
        Assert.NotNull(model.Read);
        Assert.Equal(42, model.Read.StartLine);
        Assert.Equal(44, model.Read.EndLine);
        Assert.Equal("L42–L44", model.Read.LineRangeLabel);
        Assert.Equal("src/Program.cs:L42–L44", model.HeaderSummary);
        Assert.Equal("/w/5/files?ref=dev&path=src%2FProgram.cs#L42-L44", model.Read.FileViewerUrl);
        Assert.Equal(3, model.Read.Lines.Count);
        Assert.Equal("using System;", model.Read.Lines[0].Text);
        Assert.Contains("tok-keyword", model.Read.Lines[0].HighlightedHtml);
        Assert.NotNull(model.Read.TruncationFooter);
        Assert.Contains("Output truncated:", model.Read.TruncationFooter);
    }

    [Fact]
    public void Parse_Read_ImageResult_ExtractsMetadataChipValues()
    {
        var args = """{"path":"/workspace/mockups/target.jpg"}""";
        var output = "Loaded image '/workspace/mockups/target.jpg' (1568x882, image/jpeg, ~1105 vision tokens).";

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Read,
            args,
            output,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.ImageRead, model.PreviewKind);
        Assert.Equal("🖼️", model.Icon);
        Assert.NotNull(model.ImageRead);
        Assert.Equal(1568, model.ImageRead.WidthPx);
        Assert.Equal(882, model.ImageRead.HeightPx);
        Assert.Equal("image/jpeg", model.ImageRead.MediaType);
        Assert.Equal(1105, model.ImageRead.EstimatedTokens);
        Assert.Contains("1568×882", model.HeaderSummary);
    }

    [Theory]
    [InlineData("working_directory", "src/app")]
    [InlineData("workingDirectory", "src/api")]
    [InlineData("cwd", "tests")]
    [InlineData("workdir", "docs")]
    public void Parse_Bash_ParsesWorkDirAliasesTimeoutExitCodeAndStderr(string workDirKey, string expectedDir)
    {
        var args = $$"""{"command":"dotnet test","{{workDirKey}}":"{{expectedDir}}","timeout":90}""";
        var output = "Exit Code: 1\nRunning tests...\n[STDERR]\nAssert.Equal failed!\n[Full output (120 chars) saved to '/tmp/bash-123.txt'.]";

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Bash,
            args,
            output,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.Bash, model.PreviewKind);
        Assert.True(model.IsError);
        Assert.Equal("exit 1", model.HeaderSecondaryBadge);
        Assert.NotNull(model.Bash);
        Assert.Equal("dotnet test", model.Bash.Command);
        Assert.Equal(expectedDir, model.Bash.WorkingDirectory);
        Assert.Equal(90, model.Bash.TimeoutSeconds);
        Assert.Equal(1, model.Bash.ExitCode);
        Assert.Contains("Running tests...", model.Bash.Stdout);
        Assert.Contains("Assert.Equal failed!", model.Bash.Stderr);
        Assert.Contains("/tmp/bash-123.txt", model.Bash.FooterNote);
    }

    [Fact]
    public void Parse_Bash_DetectsTimeoutAndReadOnlyViolationMarkers()
    {
        var timeoutModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Bash,
            """{"command":"sleep 999"}""",
            "Exit Code: 124\n[TIMEOUT]: Command execution timed out after 30s.",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.True(timeoutModel.IsError);
        Assert.Equal("timeout", timeoutModel.HeaderSecondaryBadge);
        Assert.True(timeoutModel.Bash!.IsTimeout);

        var roModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Bash,
            """{"command":"rm -rf src"}""",
            "[READ-ONLY VIOLATION]: Write command blocked.",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.True(roModel.IsError);
        Assert.Equal("read-only", roModel.HeaderSecondaryBadge);
        Assert.True(roModel.Bash!.IsReadOnlyViolation);
    }

    [Fact]
    public void Parse_WebSearch_ParsesPlainTextParenthesesSafelyAndNeutralizesUnsafeUrls()
    {
        var args = """{"query":"C# (records)"}""";
        var output = """
            Web search results for: 'C# (records)' (3 items):
            [1] C# Records (2025 Guide) (https://en.wikipedia.org/wiki/C_Sharp_(programming_language)) [full content: /tmp/web-search-1.md lines 3-20, 4,500 chars]
                Records are reference types with value-based equality.
                Second snippet line.
            [2] Malicious JS Link (javascript:alert(1))
                Should not be rendered as anchor.
            [3] Data URI Link (data:text/html,<script>alert(1)</script>)
                Also unsafe.

            [Full untruncated web search results (5,000 chars across 3 items) saved to '/tmp/web-search-1.md'.]
            """;

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.WebSearch,
            args,
            output,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.WebSearch, model.PreviewKind);
        Assert.Equal("3 results", model.HeaderSecondaryBadge);
        Assert.NotNull(model.WebSearch);
        Assert.Equal(3, model.WebSearch.Items.Count);

        var first = model.WebSearch.Items[0];
        Assert.Equal("C# Records (2025 Guide)", first.Title);
        Assert.Equal("https://en.wikipedia.org/wiki/C_Sharp_(programming_language)", first.Url);
        Assert.True(first.IsSafeLink);
        Assert.Contains("value-based equality", first.Snippet);
        Assert.Contains("Second snippet line.", first.Snippet);
        Assert.Contains("full content:", first.FullContentNote);

        var second = model.WebSearch.Items[1];
        Assert.False(second.IsSafeLink);
        Assert.Equal("javascript:alert(1)", second.Url);

        var third = model.WebSearch.Items[2];
        Assert.False(third.IsSafeLink);

        Assert.NotNull(model.WebSearch.FooterNote);
    }

    [Fact]
    public void Parse_Ask_HandlesMarkdownPromptsOptionsAndErrors()
    {
        var args = """
            {
                "questions": [
                    {
                        "prompt": "Use **PostgreSQL** or `SQLite`?\nLine two.",
                        "rationale": "Impacts *migrations*.",
                        "options": ["PostgreSQL", "SQLite"]
                    }
                ]
            }
            """;

        var okModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Ask,
            args,
            "PostgreSQL",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.Ask, okModel.PreviewKind);
        Assert.Equal("1 question", okModel.HeaderSummary);
        Assert.NotNull(okModel.Ask);
        Assert.Single(okModel.Ask.Questions);
        Assert.Equal(2, okModel.Ask.Questions[0].Options.Count);
        Assert.Equal("PostgreSQL", okModel.Ask.AnswerText);

        var errModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Ask,
            """{"questions":[]}""",
            "Error: At least one question must be provided.",
            isError: true,
            isRunning: false,
            _highlighter);

        Assert.True(errModel.IsError);
        Assert.Contains("At least one question", errModel.Ask!.ErrorMessage);
    }

    [Fact]
    public void Parse_ProposeTasks_SupportsBatchAndSingleTaskAndEnrichesIdsFromResult()
    {
        var batchArgs = """
            {
                "tasks": [
                    { "title": "Add Parser", "priority": 1, "difficulty": "difficult" },
                    { "title": "Add UI", "priority": 2, "depends_on_ids": [10] }
                ]
            }
            """;
        var batchResult = """[{"id":10,"prerequisites":[]},{"id":11,"prerequisites":[10]}]""";

        var batchModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.ProposeTasks,
            batchArgs,
            batchResult,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.ProposeTasks, batchModel.PreviewKind);
        Assert.Equal(2, batchModel.ProposeTasks!.Tasks.Count);
        Assert.Equal(10, batchModel.ProposeTasks.Tasks[0].CreatedTaskId);
        Assert.Equal("P1", batchModel.ProposeTasks.Tasks[0].PriorityLabel);
        Assert.Equal("difficult", batchModel.ProposeTasks.Tasks[0].Difficulty);
        Assert.Equal(11, batchModel.ProposeTasks.Tasks[1].CreatedTaskId);
        Assert.Equal([10], batchModel.ProposeTasks.Tasks[1].DependsOnIds);

        var singleArgs = """
            {
                "title": "Single Fix",
                "description": "Fix bug",
                "priority": 3,
                "depends_on_ids": [5],
                "difficulty": "standard",
                "attachment_ids": [7]
            }
            """;
        var singleResult = """{"id":42,"prerequisites":[5]}""";

        var singleModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.ProposeTasks,
            singleArgs,
            singleResult,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Single(singleModel.ProposeTasks!.Tasks);
        Assert.Equal(42, singleModel.ProposeTasks.Tasks[0].CreatedTaskId);
        Assert.Equal("P3", singleModel.ProposeTasks.Tasks[0].PriorityLabel);
        Assert.Equal([5], singleModel.ProposeTasks.Tasks[0].DependsOnIds);
        Assert.Equal([7], singleModel.ProposeTasks.Tasks[0].AttachmentIds);
    }

    [Fact]
    public void Parse_RequestChanges_ExtractsReasonAndMarkdownFeedback()
    {
        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.RequestChanges,
            """{"reason":"Missing null guard","feedback":"Add a guard in `Foo.cs`:\n- line 12"}""",
            "Changes requested",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.RequestChanges, model.PreviewKind);
        Assert.Equal("Missing null guard", model.RequestChanges!.Reason);
        Assert.Contains("`Foo.cs`", model.RequestChanges.FeedbackMarkdown);
    }

    [Fact]
    public void Parse_SkillTools_HandleFrontmatterResourcesAndScriptsLeniently()
    {
        var loadModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.LoadSkill,
            """{"skill_name":"ncf-backlog"}""",
            "---\nname: ncf-backlog\ndescription: Manages backlog\n---\n# Backlog Skill\nUse `docs/tasks`.",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.SkillMarkdown, loadModel.PreviewKind);
        Assert.Equal("ncf-backlog", loadModel.SkillMarkdown!.Label);
        Assert.Contains("name: ncf-backlog", loadModel.SkillMarkdown.FrontmatterText);
        Assert.StartsWith("# Backlog Skill", loadModel.SkillMarkdown.BodyMarkdown);

        var resourceModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.ReadSkillResource,
            """{"skill_name":"ncf-backlog","path":"templates/task.cs"}""",
            "public class TaskTemplate {}",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.SkillMarkdown, resourceModel.PreviewKind);
        Assert.False(resourceModel.SkillMarkdown!.IsMarkdownBody);
        Assert.Single(resourceModel.SkillMarkdown.HighlightedCodeLines);

        var scriptModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.RunSkillScript,
            """{"skill_name":"ncf-backlog","script":"sync.sh","args":"--dry-run"}""",
            "Exit Code: 0\nSynced 3 tasks.",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.SkillScript, scriptModel.PreviewKind);
        Assert.Equal("sync.sh --dry-run", scriptModel.SkillScript!.Command);
        Assert.Equal(0, scriptModel.SkillScript.ExitCode);
        Assert.Contains("Synced 3 tasks.", scriptModel.SkillScript.Stdout);
    }

    [Fact]
    public void Parse_UnknownAndMalformedStreamingJson_DegradesGracefullyWithoutThrowing()
    {
        var unknown = ToolCallPresentationParser.Parse(
            "mcp:custom.analyze",
            """{"alpha":1,"nested":{"beta":true}}""",
            """{"status":"ok","items":[1,2]}""",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.GenericJson, unknown.PreviewKind);
        Assert.Contains("\n", unknown.GenericJson!.FormattedArguments);
        Assert.Contains("\n", unknown.GenericJson.FormattedResult);

        var partial = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Edit,
            """{"path":"src/Foo.cs","old_text":"unterminated""",
            null,
            isError: false,
            isRunning: true,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.GenericJson, partial.PreviewKind);
        Assert.True(partial.IsMalformedOrPartialArgs);
        Assert.Contains("unterminated", partial.GenericJson!.FormattedArguments);
    }

    [Fact]
    public void ToolCallCard_RawToggle_SwitchesBetweenRichAndRawViews()
    {
        var args = """{"command":"dotnet build","working_directory":"src"}""";
        var result = "Exit Code: 0\nBuild succeeded.";

        var cut = Render<ToolCallCard>(p => p
            .Add(x => x.ToolName, CanonicalToolNames.Bash)
            .Add(x => x.Arguments, args)
            .Add(x => x.Result, result)
            .Add(x => x.InitiallyExpanded, true));

        Assert.NotEmpty(cut.FindAll(".tool-terminal"));
        Assert.Empty(cut.FindAll(".tool-raw-args"));

        cut.Find("[data-testid='tool-raw-toggle']").Click();
        Assert.Empty(cut.FindAll(".tool-terminal"));
        Assert.NotEmpty(cut.FindAll(".tool-raw-args"));
        Assert.Contains(args, cut.Find(".tool-raw-args").TextContent);

        cut.Find("[data-testid='tool-raw-toggle']").Click();
        Assert.NotEmpty(cut.FindAll(".tool-terminal"));
    }

    [Fact]
    public void ToolCallCard_WebSearch_DoesNotRenderUnsafeSchemeAsAnchor()
    {
        var cut = Render<ToolCallCard>(p => p
            .Add(x => x.ToolName, CanonicalToolNames.WebSearch)
            .Add(x => x.Arguments, """{"query":"test"}""")
            .Add(x => x.Result, "Web search results for: 'test' (2 items):\n[1] Safe (https://example.com/a)\n[2] Unsafe (javascript:alert(1))")
            .Add(x => x.InitiallyExpanded, true));

        var links = cut.FindAll("a.tool-search-link");
        Assert.Single(links);
        Assert.Equal("https://example.com/a", links[0].GetAttribute("href"));
        Assert.Contains("unlinked", cut.Markup);
        Assert.DoesNotContain("href=\"javascript:", cut.Markup);
    }

    [Fact]
    public void ToolActivityStrip_RendersInspectorLinkWhenTaskIdPositive_AndDivOtherwise()
    {
        var cut = Render<ToolActivityStrip>(p => p.Add(x => x.WorkspaceId, 4));

        cut.InvokeAsync(() =>
        {
            cut.Instance.HandleToolExecution(0, "bash", """{"command":"echo hi"}""", "Completed", 50);
            cut.Instance.HandleToolExecution(17, "read", """{"path":"src/App.cs","offset":10,"limit":20}""", "Completed", 120);
        });

        var anchors = cut.FindAll("a.tool-call-pill");
        Assert.Single(anchors);
        Assert.Equal("/w/4/inspector/17", anchors[0].GetAttribute("href"));
        Assert.Contains("src/App.cs:L10–L29", anchors[0].GetAttribute("title"));

        var divs = cut.FindAll("div.tool-call-pill");
        Assert.Single(divs);
        Assert.Contains("echo hi", divs[0].GetAttribute("title"));
    }

    [Fact]
    public void StageConversationViewer_TriageBacklogMutation_RendersRichBacklogCard()
    {
        var task = new ForgeTask { Id = 99, WorkspaceId = 7, Title = "Triage Issue" };
        var conv = new Conversation
        {
            Id = 50,
            TaskId = 99,
            StageId = StandardStageIds.Triage,
            Status = StageExecutionStatus.Completed,
            Turns =
            [
                new ConversationTurn
                {
                    Id = 1,
                    TurnIndex = 0,
                    Role = StageTurnRole.Tool,
                    ToolName = CanonicalToolNames.EditTask,
                    ToolArguments = """{"task_id":12,"priority":2}""",
                    ToolResult = "Task #12 updated (priority P3 -> P2)."
                }
            ]
        };

        var cut = Render<StageConversationViewer>(p => p
            .Add(x => x.Task, task)
            .Add(x => x.Conversation, conv)
            .Add(x => x.IsActiveStage, false));

        var backlogCard = cut.Find("[data-testid='backlog-mutation-card']");
        Assert.Contains("Updated Task #12", backlogCard.TextContent);
        Assert.Contains("/w/7/tasks/12", backlogCard.InnerHtml);
    }

    [Theory]
    [InlineData("https://example.com/path?a=1", true)]
    [InlineData("http://example.com", true)]
    [InlineData("  https://example.com/trimmed  ", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("JAVASCRIPT:alert(1)", false)]
    [InlineData("  java\tscript:alert(1)", false)]
    [InlineData("data:text/html,<script>alert(1)</script>", false)]
    [InlineData("vbscript:msgbox(1)", false)]
    [InlineData("ht\ttps://example.com", false)]
    [InlineData("https\n://example.com", false)]
    [InlineData("https://", false)]
    [InlineData("", false)]
    public void IsSafeHttpUrl_AllowsOnlyCleanHttpAndHttpsWithHost(string url, bool expected)
    {
        Assert.Equal(expected, ToolCallPresentationParser.IsSafeHttpUrl(url));
    }

    [Theory]
    [InlineData("send_back", "📝")]
    [InlineData("propose_backlog", "📋")]
    [InlineData("reorder_tasks", "🏷️")]
    [InlineData("mcp:fs.read_file", "📄")]
    [InlineData("search", "🔍")]
    public void GetToolIcon_UsesCanonicalAliasResolutionWithoutDrift(string toolName, string expectedIcon)
    {
        Assert.Equal(expectedIcon, ChatPresentationHelper.GetToolIcon(toolName));
    }

    [Fact]
    public void Parse_Bash_PartialJsonDegradesToRaw_AndTimeoutRoutesToErrorMessage()
    {
        var partial = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Bash,
            """{"command":"dotnet test""",
            null,
            isError: false,
            isRunning: true,
            _highlighter);

        Assert.Equal(ToolCallPreviewKind.GenericJson, partial.PreviewKind);
        Assert.True(partial.IsMalformedOrPartialArgs);

        var timeout = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Bash,
            """{"command":"sleep 999"}""",
            "Exit Code: 124\n[TIMEOUT]: Timed out after 30s.",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.True(timeout.IsError);
        Assert.Null(timeout.Bash!.Stdout);
        Assert.Contains("[TIMEOUT]", timeout.Bash.ErrorMessage);
    }

    [Fact]
    public void Parse_ProposeTasks_MatchesCumulativeResultByTitle_AndAvoidsDuplicateCountBadge()
    {
        var args = """
            {
                "tasks": [
                    { "title": "Task Two", "priority": 2 },
                    { "title": "Task Three", "priority": 3 }
                ]
            }
            """;
        // Simulates BacklogManagementToolModule cumulative PendingProposals fallback containing an earlier item.
        var result = """
            Proposed 2 backlog task(s):
            [
                { "id": 100, "title": "Earlier Task", "priority": 1 },
                { "id": 101, "title": "Task Two", "priority": 2 },
                { "id": 102, "title": "Task Three", "priority": 3 }
            ]
            """;

        var model = ToolCallPresentationParser.Parse(
            CanonicalToolNames.ProposeTasks,
            args,
            result,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(2, model.ProposeTasks!.Tasks.Count);
        Assert.Equal(101, model.ProposeTasks.Tasks[0].CreatedTaskId);
        Assert.Equal(102, model.ProposeTasks.Tasks[1].CreatedTaskId);
        Assert.Equal("2 created", model.HeaderSecondaryBadge);
        Assert.True(model.HeaderSecondaryBadgeIsSuccess);
    }

    [Fact]
    public void Parse_Read_DoesNotStripUnnumberedPipeExpression_AndCompactSummaryDerivesRange()
    {
        var unnumbered = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Read,
            """{"path":"src/Mask.cs"}""",
            "1|2\n3|4",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal("1|2", unnumbered.Read!.Lines[0].Text);
        Assert.Equal(1, unnumbered.Read.Lines[0].LineNumber);

        var summary = ToolCallPresentationParser.FormatCompactSummary(
            CanonicalToolNames.Read,
            """{"path":"src/App.cs"}""",
            "   42 | line one\n   43 | line two\n   44 | line three");

        Assert.Equal("src/App.cs:L42–L44", summary);
    }

    [Fact]
    public void Parse_LargeWriteAndReadAndEdit_CapsPreviewHighlightingWhileKeepingAccurateCounts()
    {
        var manyLines = string.Join('\n', Enumerable.Range(1, 500).Select(i => $"var x{i} = {i};"));
        var writeModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Write,
            System.Text.Json.JsonSerializer.Serialize(new { path = "src/Big.cs", content = manyLines }),
            "ok",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(500, writeModel.Write!.LineCount);
        Assert.Equal(400, writeModel.Write.HighlightedLines.Count);
        Assert.NotNull(writeModel.Write.PreviewTruncationNote);

        var readOutput = string.Join('\n', Enumerable.Range(10, 500).Select(i => $"{i,5} | var y{i} = {i};"));
        var readModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Read,
            """{"path":"src/Big.cs"}""",
            readOutput,
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal("L10–L509", readModel.Read!.LineRangeLabel);
        Assert.Equal(400, readModel.Read.Lines.Count);
        Assert.Contains("400 of 500", readModel.Read.TruncationFooter);

        var hugeOld = string.Join('\n', Enumerable.Range(1, 1500).Select(i => $"// old line padding text {i}"));
        var hugeNew = string.Join('\n', Enumerable.Range(1, 1500).Select(i => $"// new line padding text {i}"));
        var editModel = ToolCallPresentationParser.Parse(
            CanonicalToolNames.Edit,
            System.Text.Json.JsonSerializer.Serialize(new { path = "src/Huge.cs", old_text = hugeOld, new_text = hugeNew }),
            "ok",
            isError: false,
            isRunning: false,
            _highlighter);

        Assert.Equal(1500, editModel.Edit!.AddedCount);
        Assert.Equal(1500, editModel.Edit.RemovedCount);
        Assert.Equal(400, editModel.Edit.Chunks[0].DiffLines.Count);
        Assert.NotNull(editModel.Edit.PreviewTruncationNote);
    }
}
