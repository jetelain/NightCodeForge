using NightCodeForge.Cli.Server;

namespace NightCodeForge.Cli.Tests;

public sealed class WindowsDetachedProcessLauncherTests
{
    [Theory]
    [InlineData("dotnet", "dotnet")]
    [InlineData("NightCodeForge.Web.dll", "NightCodeForge.Web.dll")]
    [InlineData("", "\"\"")]
    [InlineData("C:\\Program Files\\NightCodeForge\\ncf-web.exe", "\"C:\\Program Files\\NightCodeForge\\ncf-web.exe\"")]
    [InlineData("arg with \"quotes\"", "\"arg with \\\"quotes\\\"\"")]
    [InlineData("trailing\\slash\\", "trailing\\slash\\")]
    [InlineData("trailing slash\\", "\"trailing slash\\\\\"")]
    [InlineData("path\\\\\"quoted", "\"path\\\\\\\\\\\"quoted\"")]
    [InlineData("tab\there", "\"tab\there\"")]
    public void QuoteArgument_FollowsCommandLineToArgvWRules(string input, string expected)
    {
        Assert.Equal(expected, WindowsDetachedProcessLauncher.QuoteArgument(input));
    }

    [Fact]
    public void BuildCommandLine_QuotesExecutableAndArguments()
    {
        var cmd = WindowsDetachedProcessLauncher.BuildCommandLine(
            @"C:\My Apps\dotnet.exe",
            [@"C:\My Apps\NightCodeForge.Web.dll", "--urls", "http://127.0.0.1:5270", ""]);

        Assert.Equal(
            "\"C:\\My Apps\\dotnet.exe\" \"C:\\My Apps\\NightCodeForge.Web.dll\" --urls http://127.0.0.1:5270 \"\"",
            cmd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildCreationFlags_UsesDetachedWithoutCreateNoWindow(bool useBreakaway)
    {
        var flags = WindowsDetachedProcessLauncher.BuildCreationFlags(useBreakaway);

        Assert.True((flags & WindowsDetachedProcessLauncher.DetachedProcess) != 0);
        Assert.True((flags & WindowsDetachedProcessLauncher.CreateNewProcessGroup) != 0);
        Assert.True((flags & WindowsDetachedProcessLauncher.CreateUnicodeEnvironment) != 0);
        Assert.True((flags & WindowsDetachedProcessLauncher.CreateNoWindow) == 0);
        Assert.Equal(useBreakaway, (flags & WindowsDetachedProcessLauncher.CreateBreakawayFromJob) != 0);
    }

    [Fact]
    public void EvaluateJobBreakawayPlan_ReturnsExpectedStrategyForEveryJobState()
    {
        // Not in a job -> no breakaway, no warning
        var notInJob = WindowsDetachedProcessLauncher.EvaluateJobBreakawayPlan(
            new WindowsJobState(InJob: false, QuerySucceeded: true, KillOnJobClose: false, BreakawayAllowed: false, QueryWin32Error: null));
        Assert.Equal(new WindowsJobBreakawayPlan(false, false, false), notInJob);

        // IsProcessInJob API failed -> try breakaway, fallback + warn on access denied
        var isProcessInJobFailed = WindowsDetachedProcessLauncher.EvaluateJobBreakawayPlan(
            new WindowsJobState(InJob: false, QuerySucceeded: false, KillOnJobClose: false, BreakawayAllowed: false, QueryWin32Error: 5));
        Assert.Equal(new WindowsJobBreakawayPlan(true, true, true), isProcessInJobFailed);
        Assert.Contains("Win32 error 5", WindowsDetachedProcessLauncher.FormatJobBreakawayWarning(
            new WindowsJobState(InJob: false, QuerySucceeded: false, KillOnJobClose: false, BreakawayAllowed: false, QueryWin32Error: 5)));

        // In job without KILL_ON_JOB_CLOSE -> no breakaway, no warning
        var noKill = WindowsDetachedProcessLauncher.EvaluateJobBreakawayPlan(
            new WindowsJobState(InJob: true, QuerySucceeded: true, KillOnJobClose: false, BreakawayAllowed: false, QueryWin32Error: null));
        Assert.Equal(new WindowsJobBreakawayPlan(false, false, false), noKill);

        // In job with KILL_ON_JOB_CLOSE and breakaway disallowed -> no breakaway flag, emit warning
        var disallowed = WindowsDetachedProcessLauncher.EvaluateJobBreakawayPlan(
            new WindowsJobState(InJob: true, QuerySucceeded: true, KillOnJobClose: true, BreakawayAllowed: false, QueryWin32Error: null));
        Assert.Equal(new WindowsJobBreakawayPlan(false, true, false), disallowed);

        // In job with KILL_ON_JOB_CLOSE and breakaway allowed -> try breakaway, fallback + warn on access denied
        var allowed = WindowsDetachedProcessLauncher.EvaluateJobBreakawayPlan(
            new WindowsJobState(InJob: true, QuerySucceeded: true, KillOnJobClose: true, BreakawayAllowed: true, QueryWin32Error: null));
        Assert.Equal(new WindowsJobBreakawayPlan(true, true, true), allowed);

        // In job but query failed -> try breakaway, fallback + warn on access denied
        var unknown = WindowsDetachedProcessLauncher.EvaluateJobBreakawayPlan(
            new WindowsJobState(InJob: true, QuerySucceeded: false, KillOnJobClose: false, BreakawayAllowed: false, QueryWin32Error: 5));
        Assert.Equal(new WindowsJobBreakawayPlan(true, true, true), unknown);
    }

    [Fact]
    public void BuildUnicodeEnvironmentBlock_SortsSkipsNullsAndDoubleNullTerminates()
    {
        var env = new Dictionary<string, string?>
        {
            ["Z_VAR"] = "last",
            ["a_var"] = "first",
            ["SKIP_ME"] = null,
            [""] = "empty-key"
        };

        var block = WindowsDetachedProcessLauncher.BuildUnicodeEnvironmentBlock(env);

        Assert.Equal("a_var=first\0Z_VAR=last\0\0", block);
        Assert.Equal("\0\0", WindowsDetachedProcessLauncher.BuildUnicodeEnvironmentBlock(new Dictionary<string, string?>()));
    }

    [Fact]
    public void QueryCurrentJobState_OnWindows_SucceedsWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var state = WindowsDetachedProcessLauncher.QueryCurrentJobState();
        // We only assert that querying does not throw and produces a consistent struct.
        if (!state.InJob)
        {
            Assert.False(state.KillOnJobClose);
            Assert.False(state.BreakawayAllowed);
        }
    }
}
