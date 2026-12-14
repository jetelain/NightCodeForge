namespace NightCodeForge.Cli.Tests;

using NightCodeForge.Cli.Common;
using NightCodeForge.Cli.Services;
using NightCodeForge.Core.Domain;

public class GitignoreAndEditorConfigPreparerTests
{
    [Fact]
    public void GitignorePreparer_ContainsAllMandatoryEntries_AndMatchesDomainTaskSyncConstants()
    {
        var result = GitignorePreparer.Prepare(null);

        Assert.Contains(Constants.ManagedBlockHeader, result);
        Assert.Contains(Constants.ManagedBlockFooter, result);

        // Every required entry from Domain TaskSyncConstants must be in the block
        foreach (var entry in TaskSyncConstants.RequiredGitIgnoreEntries)
        {
            Assert.Contains(entry, result);
        }

        Assert.Equal(string.Join("\n", TaskSyncConstants.RequiredGitIgnoreEntries), GitignorePreparer.DefaultGitignoreBlock);
    }

    [Fact]
    public void GitignorePreparer_PreservesUserEntries_AndIsIdempotent()
    {
        var userGitignore = "# Custom ignore rules\nnode_modules/\n.env\n";
        var pass1 = GitignorePreparer.Prepare(userGitignore);

        Assert.Contains("# Custom ignore rules", pass1);
        Assert.Contains("node_modules/", pass1);
        Assert.Contains(".env", pass1);
        Assert.Contains("bin/", pass1);
        Assert.Contains("docs/tasks/", pass1);

        var pass2 = GitignorePreparer.Prepare(pass1);
        Assert.Equal(pass1, pass2);
    }

    [Fact]
    public void EditorConfigPreparer_ContainsRootTrueAndLfEnforcement_AndMatchesDomainBaseline()
    {
        var result = EditorConfigPreparer.Prepare(null);

        Assert.Contains(Constants.ManagedBlockHeader, result);
        Assert.Contains("root = true", result);
        Assert.Contains("end_of_line = lf", result);
        Assert.Contains("insert_final_newline = true", result);
        Assert.Contains("trim_trailing_whitespace = true", result);
        Assert.Contains("charset = utf-8", result);

        // Language sections
        Assert.Contains("[*.{cs,csx}]", result);
        Assert.Contains("[*.{json,yml,yaml,md}]", result);
        Assert.Contains("[*.{js,jsx,ts,tsx}]", result);
        Assert.Contains("[*.py]", result);
        Assert.Contains("[*.rs]", result);
        Assert.Contains("[*.go]", result);
        Assert.Contains("[*.{bat,cmd}]", result);
        Assert.Contains(Constants.ManagedBlockFooter, result);

        Assert.Equal(EditorConfigConstants.BaselineEditorConfigRules, EditorConfigPreparer.DefaultEditorConfigBlock);
    }

    [Fact]
    public void EditorConfigPreparer_PreservesUserEntries_AndIsIdempotent()
    {
        var userEditorConfig = "# My custom rules\n[*.proto]\nindent_size = 2\n";
        var pass1 = EditorConfigPreparer.Prepare(userEditorConfig);

        Assert.Contains("# My custom rules", pass1);
        Assert.Contains("[*.proto]", pass1);
        Assert.Contains("root = true", pass1);

        var pass2 = EditorConfigPreparer.Prepare(pass1);
        Assert.Equal(pass1, pass2);
    }

    [Fact]
    public void EditorConfigPreparer_PreservesRootFalse_WithoutAddingRootTrue()
    {
        var userEditorConfig = "# Subrepo config\nroot = false\n\n[*.cs]\nindent_size = 2\n";
        var result = EditorConfigPreparer.Prepare(userEditorConfig);

        Assert.Contains("root = false", result);
        Assert.DoesNotContain("root = true", result);
        Assert.Equal(result, EditorConfigPreparer.Prepare(result));
    }

    [Fact]
    public void EditorConfigPreparer_DoesNotDuplicateExistingRootTrue()
    {
        var userEditorConfig = "root = true\n\n[*.cs]\nindent_size = 2\n";
        var result = EditorConfigPreparer.Prepare(userEditorConfig);

        var rootOccurrences = result.Split("root = true", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, rootOccurrences);
        Assert.Equal(result, EditorConfigPreparer.Prepare(result));
    }

    [Fact]
    public void EditorConfigPreparer_InsertsManagedBlockBeforeUserSections_SoUserRulesWin()
    {
        var userEditorConfig = "[*.cs]\nindent_size = 2\n";
        var result = EditorConfigPreparer.Prepare(userEditorConfig);

        var rootIndex = result.IndexOf("root = true", StringComparison.Ordinal);
        var managedStartIndex = result.IndexOf(Constants.ManagedBlockHeader, StringComparison.Ordinal);
        var managedEndIndex = result.IndexOf(Constants.ManagedBlockFooter, StringComparison.Ordinal);
        var userSectionIndex = result.IndexOf("[*.cs]\nindent_size = 2", StringComparison.Ordinal);

        Assert.True(rootIndex >= 0);
        Assert.True(managedStartIndex > rootIndex);
        Assert.True(managedEndIndex > managedStartIndex);
        Assert.True(userSectionIndex > managedEndIndex);
    }

    [Fact]
    public void EditorConfigPreparer_RelocatesLegacyEofManagedBlockBeforeFirstSection()
    {
        var legacyContent =
            "[*.cs]\nindent_size = 2\n\n" +
            $"{Constants.ManagedBlockHeader}\n" +
            "root = true\n\n" +
            "[*]\nend_of_line = lf\n" +
            $"{Constants.ManagedBlockFooter}\n";

        var result = EditorConfigPreparer.Prepare(legacyContent);

        var rootIndex = result.IndexOf("root = true", StringComparison.Ordinal);
        var managedStartIndex = result.IndexOf(Constants.ManagedBlockHeader, StringComparison.Ordinal);
        var managedEndIndex = result.IndexOf(Constants.ManagedBlockFooter, StringComparison.Ordinal);
        var userSectionIndex = result.IndexOf("[*.cs]\nindent_size = 2", StringComparison.Ordinal);

        Assert.Equal(1, result.Split("root = true", StringSplitOptions.None).Length - 1);
        Assert.True(rootIndex >= 0);
        Assert.True(managedStartIndex > rootIndex);
        Assert.True(managedEndIndex > managedStartIndex);
        Assert.True(userSectionIndex > managedEndIndex);
        Assert.Equal(result, EditorConfigPreparer.Prepare(result));
    }

    [Fact]
    public void EditorConfigPreparer_HandlesUtf8Bom_WithoutDuplicatingRootTrue()
    {
        var contentWithBom = "\uFEFFroot = true\n\n[*.cs]\nindent_size = 2\n";
        var result = EditorConfigPreparer.Prepare(contentWithBom);

        Assert.DoesNotContain("\uFEFF", result, StringComparison.Ordinal);
        Assert.Equal(1, result.Split("root = true", StringSplitOptions.None).Length - 1);
        Assert.Equal(result, EditorConfigPreparer.Prepare(result));
    }

    [Fact]
    public void EditorConfigPreparer_CollapsesDuplicateManagedBlocks_BeforeUserSections()
    {
        var duplicateContent =
            "root = true\n\n" +
            $"{Constants.ManagedBlockHeader}\n[*]\nend_of_line = lf\n{Constants.ManagedBlockFooter}\n\n" +
            "[*.cs]\nindent_size = 2\n\n" +
            $"{Constants.ManagedBlockHeader}\n[*]\nend_of_line = crlf\n{Constants.ManagedBlockFooter}   \n";

        var result = EditorConfigPreparer.Prepare(duplicateContent);

        Assert.Equal(1, result.Split(Constants.ManagedBlockHeader, StringSplitOptions.None).Length - 1);
        Assert.Equal(1, result.Split(Constants.ManagedBlockFooter, StringSplitOptions.None).Length - 1);
        Assert.True(result.IndexOf(Constants.ManagedBlockFooter, StringComparison.Ordinal) <
                    result.IndexOf("[*.cs]\nindent_size = 2", StringComparison.Ordinal));
        Assert.Equal(result, EditorConfigPreparer.Prepare(result));
    }

    [Fact]
    public void EditorConfigPreparer_IgnoresMalformedRootComment_AndAddsRootTrue()
    {
        var malformedContent = "root = # comment\n\n[*.cs]\nindent_size = 2\n";
        var result = EditorConfigPreparer.Prepare(malformedContent);

        Assert.StartsWith("root = true\n", result);
        Assert.Contains("root = # comment", result);
    }

    [Fact]
    public void CorePreparers_FunctionIdenticallyToCliShims()
    {
        var sampleGitignore = "build/\n";
        var cliResult = GitignorePreparer.Prepare(sampleGitignore);
        var coreResult = NightCodeForge.Core.Services.GitignorePreparer.Prepare(sampleGitignore);
        Assert.Equal(cliResult, coreResult);

        var sampleEditorConfig = "[*]\nindent_size = 4\n";
        var cliEcResult = EditorConfigPreparer.Prepare(sampleEditorConfig);
        var coreEcResult = NightCodeForge.Core.Services.EditorConfigPreparer.Prepare(sampleEditorConfig);
        Assert.Equal(cliEcResult, coreEcResult);
    }
}
