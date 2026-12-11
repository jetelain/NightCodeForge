using NightCodeForge.Infrastructure.Execution;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public class WindowsDotnetToolLauncherTests
{
    [Theory]
    [InlineData("~", null)]
    [InlineData("~/repo", "repo")]
    [InlineData(@"~\repo", "repo")]
    [InlineData("~//repo", "repo")]
    [InlineData(@"~\\repo", "repo")]
    [InlineData("~///nested/path", "nested/path")]
    [InlineData(@"~\\\nested\path", "nested/path")]
    [InlineData("~/", null)]
    [InlineData(@"~\", null)]
    public void ExpandTildePath_HandlesSingleAndRepeatedSeparators_WithoutDroppingUserProfile(
        string input,
        string? expectedRelative)
    {
        var userProfile = Path.Combine(Path.GetTempPath(), "ncf-launcher-profile");

        var expanded = WindowsDotnetToolLauncher.ExpandTildePath(input, userProfile);

        var expected = expectedRelative == null
            ? userProfile
            : Path.Combine(
                userProfile,
                expectedRelative.Replace('/', Path.DirectorySeparatorChar));

        Assert.Equal(expected, expanded);
        Assert.StartsWith(userProfile, expanded!, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandTildePath_ReturnsNullForWhitespace_AndPreservesNonTildePaths()
    {
        var userProfile = Path.Combine(Path.GetTempPath(), "ncf-launcher-profile");

        Assert.Null(WindowsDotnetToolLauncher.ExpandTildePath(null, userProfile));
        Assert.Null(WindowsDotnetToolLauncher.ExpandTildePath("   ", userProfile));
        Assert.Equal(@"C:\repos\ncf", WindowsDotnetToolLauncher.ExpandTildePath(@"C:\repos\ncf", userProfile));
        Assert.Equal("~other/repo", WindowsDotnetToolLauncher.ExpandTildePath("~other/repo", userProfile));
    }

    [Fact]
    public void BuildPrependedPath_HandlesEmptyQuotedDuplicatesAndWhitespace()
    {
        const string toolsDir = @"C:\Users\Alice\.dotnet\tools";

        Assert.Equal(toolsDir, WindowsDotnetToolLauncher.BuildPrependedPath($"  {toolsDir}  ", null));
        Assert.Equal(toolsDir, WindowsDotnetToolLauncher.BuildPrependedPath(toolsDir, "   "));

        Assert.Equal(
            $@"{toolsDir};C:\Windows\System32",
            WindowsDotnetToolLauncher.BuildPrependedPath($"  {toolsDir}  ", @"C:\Windows\System32"));

        const string alreadyPrefixed = $@"{toolsDir}\;C:\Windows\System32";
        Assert.Equal(alreadyPrefixed, WindowsDotnetToolLauncher.BuildPrependedPath(toolsDir, alreadyPrefixed));

        const string quotedPrefixed = $@"""{toolsDir}"";C:\Windows\System32";
        Assert.Equal(quotedPrefixed, WindowsDotnetToolLauncher.BuildPrependedPath(toolsDir, quotedPrefixed));

        const string quotedTrailingSlashPrefixed = $@"""{toolsDir}\"";C:\Windows\System32";
        Assert.Equal(quotedTrailingSlashPrefixed, WindowsDotnetToolLauncher.BuildPrependedPath(toolsDir, quotedTrailingSlashPrefixed));
    }

    [Fact]
    public void ResolveToolExecutable_ResolvesExeWithoutDoubleSuffix_TrimsCommand_AndFallsBack()
    {
        var userProfile = Path.Combine(Path.GetTempPath(), "ncf-launcher-tools");
        var toolsDir = Path.Combine(userProfile, ".dotnet", "tools");
        var expectedExe = Path.Combine(toolsDir, "diffguard.exe");

        Assert.Equal(
            expectedExe,
            WindowsDotnetToolLauncher.ResolveToolExecutable(
                "  diffguard  ",
                userProfile,
                p => string.Equals(p, expectedExe, StringComparison.OrdinalIgnoreCase)));

        Assert.Equal(
            expectedExe,
            WindowsDotnetToolLauncher.ResolveToolExecutable(
                "diffguard.exe",
                userProfile,
                p => string.Equals(p, expectedExe, StringComparison.OrdinalIgnoreCase)));

        Assert.Equal(
            "diffguard",
            WindowsDotnetToolLauncher.ResolveToolExecutable(
                "  diffguard  ",
                userProfile,
                _ => false));
    }
}
