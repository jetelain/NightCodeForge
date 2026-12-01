using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;
using Xunit;

namespace NightCodeForge.Core.Tests.Services;

public class UnifiedDiffParserTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t ")]
    public void Parse_EmptyOrWhitespace_ReturnsEmpty(string? input)
    {
        var result = UnifiedDiffParser.Parse(input!);
        Assert.Empty(result);
    }

    [Fact]
    public void Parse_MultiFileCrlfDiff_ExtractsChangeTypesAndCounts()
    {
        var diff = string.Join("\r\n",
        [
            "diff --git a/src/App.cs b/src/App.cs",
            "index 1111111..2222222 100644",
            "--- a/src/App.cs",
            "+++ b/src/App.cs",
            "@@ -1,3 +1,4 @@",
            " using System;",
            "-Console.WriteLine(\"old\");",
            "+Console.WriteLine(\"new\");",
            "+Console.WriteLine(\"extra\");",
            "diff --git a/src/NewFile.cs b/src/NewFile.cs",
            "new file mode 100644",
            "index 0000000..3333333",
            "--- /dev/null",
            "+++ b/src/NewFile.cs",
            "@@ -0,0 +1,2 @@",
            "+namespace Demo;",
            "+public class NewFile {}",
            "diff --git a/src/Legacy.cs b/src/Legacy.cs",
            "deleted file mode 100644",
            "index 4444444..0000000",
            "--- a/src/Legacy.cs",
            "+++ /dev/null",
            "@@ -1 +0,0 @@",
            "-public class Legacy {}",
            "diff --git a/src/OldName.cs b/src/NewName.cs",
            "similarity index 95%",
            "rename from src/OldName.cs",
            "rename to src/NewName.cs",
            "@@ -1,2 +1,2 @@",
            "-// old",
            "+// renamed"
        ]);

        var files = UnifiedDiffParser.Parse(diff);

        Assert.Equal(4, files.Count);

        Assert.Equal("src/App.cs", files[0].Path);
        Assert.Equal(FileChangeType.Modified, files[0].ChangeType);
        Assert.Equal(2, files[0].Additions);
        Assert.Equal(1, files[0].Deletions);
        Assert.Contains("Console.WriteLine(\"old\");", files[0].OldContent);
        Assert.Contains("Console.WriteLine(\"extra\");", files[0].NewContent);

        Assert.Equal("src/NewFile.cs", files[1].Path);
        Assert.Equal(FileChangeType.Added, files[1].ChangeType);
        Assert.Equal(2, files[1].Additions);
        Assert.Equal(0, files[1].Deletions);

        Assert.Equal("src/Legacy.cs", files[2].Path);
        Assert.Equal(FileChangeType.Deleted, files[2].ChangeType);
        Assert.Equal(0, files[2].Additions);
        Assert.Equal(1, files[2].Deletions);

        Assert.Equal("src/NewName.cs", files[3].Path);
        Assert.Equal(FileChangeType.Renamed, files[3].ChangeType);
        Assert.Equal(1, files[3].Additions);
        Assert.Equal(1, files[3].Deletions);
    }

    [Fact]
    public void Parse_HunkLinesStartingWithTriplePlusOrMinus_AreCountedAndPreserved()
    {
        var diff = string.Join("\n",
        [
            "diff --git a/docs/task.md b/docs/task.md",
            "index 1111111..2222222 100644",
            "--- a/docs/task.md",
            "+++ b/docs/task.md",
            "@@ -1,4 +1,5 @@",
            "---",
            "+---",
            "---old-flag",
            "+--new-flag",
            "+--count;",
            "+++count;",
            "+++marker",
            " end"
        ]);

        var files = UnifiedDiffParser.Parse(diff);

        var file = Assert.Single(files);
        Assert.Equal(FileChangeType.Modified, file.ChangeType);
        Assert.Equal(5, file.Additions);
        Assert.Equal(2, file.Deletions);
        Assert.Contains("--old-flag", file.OldContent);
        Assert.Contains("---", file.NewContent);
        Assert.Contains("--new-flag", file.NewContent);
        Assert.Contains("--count;", file.NewContent);
        Assert.Contains("++count;", file.NewContent);
        Assert.Contains("++marker", file.NewContent);
    }

    [Fact]
    public void Parse_ModifiedFileWithHeaderKeywordsInHunkBody_RemainsModified()
    {
        var diff = string.Join("\n",
        [
            "diff --git a/src/Parser.cs b/src/Parser.cs",
            "index 1111111..2222222 100644",
            "--- a/src/Parser.cs",
            "+++ b/src/Parser.cs",
            "@@ -10,3 +10,5 @@",
            " var check = false;",
            "+var isNew = line.StartsWith(\"new file mode\");",
            "-var isDeleted = section.Contains(\"deleted file mode\");",
            "+var isRenamed = line.StartsWith(\"rename to \") || line.StartsWith(\"similarity index \");"
        ]);

        var files = UnifiedDiffParser.Parse(diff);

        var file = Assert.Single(files);
        Assert.Equal("src/Parser.cs", file.Path);
        Assert.Equal(FileChangeType.Modified, file.ChangeType);
        Assert.Equal(2, file.Additions);
        Assert.Equal(1, file.Deletions);
    }

    [Fact]
    public void Parse_QuotedUtf8PathsPathsWithSpaceB_BinaryAndNoNewline_HandledCleanly()
    {
        var diff = string.Join("\n",
        [
            "diff --git \"a/docs/caf\\303\\251.md\" \"b/docs/caf\\303\\251.md\"",
            "index 1111111..2222222 100644",
            "--- \"a/docs/caf\\303\\251.md\"",
            "+++ \"b/docs/caf\\303\\251.md\"",
            "@@ -1 +1 @@",
            "-old",
            "+new",
            "\\ No newline at end of file",
            "diff --git a/dir b/file.cs b/dir b/file.cs",
            "index 1111111..2222222 100644",
            "--- a/dir b/file.cs",
            "+++ b/dir b/file.cs",
            "@@ -1,2 +1,3 @@",
            " line1",
            "+line2",
            " ",
            "diff --git a/assets/logo.png b/assets/logo.png",
            "new file mode 100644",
            "Binary files /dev/null and b/assets/logo.png differ"
        ]);

        var files = UnifiedDiffParser.Parse(diff);

        Assert.Equal(3, files.Count);
        Assert.Equal("docs/café.md", files[0].Path);
        Assert.DoesNotContain("No newline", files[0].NewContent);

        Assert.Equal("dir b/file.cs", files[1].Path);
        Assert.Equal(FileChangeType.Modified, files[1].ChangeType);
        // Trailing blank line in hunk preserved
        Assert.Equal("line1\nline2\n", files[1].NewContent);

        Assert.Equal("assets/logo.png", files[2].Path);
        Assert.Equal(FileChangeType.Added, files[2].ChangeType);
        Assert.Equal(0, files[2].Additions);
        Assert.Equal(0, files[2].Deletions);
    }
}
