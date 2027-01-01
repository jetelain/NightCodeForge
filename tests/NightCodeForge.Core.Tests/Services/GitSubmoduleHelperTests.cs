using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;
using Xunit;

namespace NightCodeForge.Core.Tests.Services;

public class GitSubmoduleHelperTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t  ")]
    [InlineData("# comment only\n; another comment\n")]
    [InlineData("[submodule \"no-path\"]\n\turl = https://example.com/lib.git\n")]
    public void ParseDeclaredSubmodules_ReturnsEmpty_WhenNoPathEntriesDeclared(string? content)
    {
        var entries = GitSubmoduleHelper.ParseDeclaredSubmodules(content);
        Assert.Empty(entries);
    }

    [Fact]
    public void ParseDeclaredSubmodules_ExtractsEntriesWithPathsAndUrls()
    {
        const string content = """
            # Submodule definitions
            [submodule "libs/bis"]
                path = libs\bis
                url = ../bis-file-formats.git
            [submodule "external/wiki"]
                path = external/wiki
                url = "https://github.com/org/PmadWiki.git"
            [submodule "incomplete"]
                url = https://example.com/ignored.git
            """;

        var entries = GitSubmoduleHelper.ParseDeclaredSubmodules(content);

        Assert.Equal(2, entries.Count);
        Assert.Equal("libs/bis", entries[0].Name);
        Assert.Equal("libs/bis", entries[0].Path);
        Assert.Equal("../bis-file-formats.git", entries[0].Url);
        Assert.Equal("external/wiki", entries[1].Name);
        Assert.Equal("external/wiki", entries[1].Path);
        Assert.Equal("https://github.com/org/PmadWiki.git", entries[1].Url);
    }

    [Fact]
    public void ParseSubmoduleStatusOutput_PreservesLeadingStatusPrefixes()
    {
        const string statusOutput =
            " 1111111111111111111111111111111111111111 libs/clean (v1.0)\n" +
            "-2222222222222222222222222222222222222222 libs/uninit\n" +
            "+3333333333333333333333333333333333333333 libs/dirty (v2.0)\n" +
            "U4444444444444444444444444444444444444444 libs/conflict\n";

        var summary = GitSubmoduleHelper.ParseSubmoduleStatusOutput(statusOutput);

        Assert.Equal(4, summary.TotalCount);
        Assert.True(summary.HasIssues);
        Assert.Equal(["libs/uninit"], summary.UninitializedPaths);
        Assert.Equal(["libs/dirty"], summary.ModifiedOrDirtyPaths);
        Assert.Equal(["libs/conflict"], summary.ConflictPaths);

        var warning = GitSubmoduleHelper.BuildSubmoduleWarning(summary);
        Assert.NotNull(warning);
        Assert.Contains("libs/uninit", warning);
        Assert.Contains("libs/dirty", warning);
        Assert.Contains("libs/conflict", warning);
        Assert.Contains(GitSubmoduleConstants.SubmoduleUpdateRemediationCommand, warning);
    }

    [Theory]
    [InlineData("../shared.git", true, false)]
    [InlineData("./shared.git", true, false)]
    [InlineData("file:///tmp/shared.git", false, false)]
    [InlineData("C:\\repos\\shared", false, false)]
    [InlineData("/opt/repos/shared", false, false)]
    [InlineData("https://github.com/org/repo.git", false, true)]
    [InlineData("http://example.com/repo.git", false, true)]
    [InlineData("ssh://git@github.com/org/repo.git", false, true)]
    [InlineData("git@github.com:org/repo.git", false, true)]
    public void UrlClassification_DistinguishesRelativeLocalAndRemoteUrls(
        string url,
        bool expectedRelative,
        bool expectedRemote)
    {
        Assert.Equal(expectedRelative, GitSubmoduleHelper.IsRelativeSubmoduleUrl(url));
        Assert.Equal(expectedRemote, GitSubmoduleHelper.IsRemoteNetworkUrl(url));
    }

    [Fact]
    public void ReadDeclaredSubmodules_ReturnsEmpty_ForCommentOnlyFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ncf_submod_helper_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, GitSubmoduleConstants.GitModulesFileName), "# empty file\n   \n");
            Assert.False(GitSubmoduleHelper.HasDeclaredSubmodules(tempDir));
            Assert.Empty(GitSubmoduleHelper.ReadDeclaredSubmodules(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("[submodule \"../escape\"]\n\tpath = libs/ok\n\turl = ../ok.git\n")]
    [InlineData("[submodule \"ok\"]\n\tpath = ../escape\n\turl = ../ok.git\n")]
    [InlineData("[submodule \"ok\"]\n\tpath = libs/../../escape\n\turl = ../ok.git\n")]
    [InlineData("[submodule \"ok\"]\n\tpath = /abs/escape\n\turl = ../ok.git\n")]
    public void ParseDeclaredSubmodules_RejectsTraversalAndRootedNamesOrPaths(string maliciousContent)
    {
        Assert.Throws<InvalidOperationException>(() => GitSubmoduleHelper.ParseDeclaredSubmodules(maliciousContent));
    }

    [Theory]
    [InlineData("../inner.git", "https://github.com/org/outer.git", true)]
    [InlineData("../inner.git", "git@github.com:org/outer.git", true)]
    [InlineData("../inner.git", "/tmp/local/outer", false)]
    [InlineData("https://github.com/org/inner.git", "/tmp/local/outer", true)]
    public void IsEffectiveRemoteNetworkUrl_ChecksParentOriginForRelativeUrls(
        string submoduleUrl,
        string parentOriginUrl,
        bool expectedRemote)
    {
        Assert.Equal(expectedRemote, GitSubmoduleHelper.IsEffectiveRemoteNetworkUrl(submoduleUrl, parentOriginUrl));
    }

    [Fact]
    public void ParseSubmoduleStatusOutput_HandlesPathsWithSpaces()
    {
        const string statusOutput =
            "-1111111111111111111111111111111111111111 libs/my core lib\n" +
            "+2222222222222222222222222222222222222222 libs/other lib (v1.2.3)\n";

        var summary = GitSubmoduleHelper.ParseSubmoduleStatusOutput(statusOutput);

        Assert.Equal(2, summary.TotalCount);
        Assert.Equal(["libs/my core lib"], summary.UninitializedPaths);
        Assert.Equal(["libs/other lib"], summary.ModifiedOrDirtyPaths);
    }
}
