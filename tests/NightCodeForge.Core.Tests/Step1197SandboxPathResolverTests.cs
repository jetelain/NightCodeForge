using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;

namespace NightCodeForge.Core.Tests;

public class Step1197SandboxPathResolverTests
{
    private static SandboxPathResolver CreateSpacedPathResolver(bool isWindows)
    {
        var scope = SandboxScopeDescriptor.ForNightwatch(
            hostNcfLogsPath: @"C:\Users\John Doe\.nightcodeforge\logs",
            wslNcfLogsPath: "/mnt/c/Users/John Doe/.nightcodeforge/logs",
            hostSkillsPath: @"C:\Users\John Doe\.nightcodeforge\skills",
            wslSkillsPath: "/mnt/c/Users/John Doe/.nightcodeforge/skills",
            hostWorkspacesRootPath: @"\\wsl.localhost\Ubuntu\home\john doe\.nightcodeforge\wks",
            wslWorkspacesRootPath: "/home/john doe/.nightcodeforge/wks",
            additionalMounts:
            [
                new VirtualMountEntry(
                    virtualSubPath: "wks/1/clone",
                    virtualMountPath: "/nightcodeforge/wks/1/clone",
                    hostDirectoryPath: @"C:\Users\John Doe\My Repo",
                    wslTargetDirectoryPath: "/mnt/c/Users/John Doe/My Repo",
                    isReadOnly: false)
            ]);

        return new SandboxPathResolver(scope)
        {
            IsWindowsOverride = isWindows
        };
    }

    [Fact]
    public void TranslateBashCommand_PreservesUnquotedSimplePaths_AndQuotesPrefixOnlyForGlobs()
    {
        var simpleScope = SandboxScopeDescriptor.ForNightwatch(
            hostNcfLogsPath: @"C:\Users\dev\.nightcodeforge\logs",
            wslNcfLogsPath: "/mnt/c/Users/dev/.nightcodeforge/logs",
            hostSkillsPath: @"C:\Users\dev\.nightcodeforge\skills",
            wslSkillsPath: "/mnt/c/Users/dev/.nightcodeforge/skills");
        var simpleResolver = new SandboxPathResolver(simpleScope) { IsWindowsOverride = true };

        Assert.Equal(
            "cat /mnt/c/Users/dev/.nightcodeforge/logs/app.log",
            simpleResolver.TranslateBashCommand("cat /nightcodeforge/ncf-logs/app.log", ExecutionTier.WslDirect));
        Assert.Equal(
            "type C:/Users/dev/.nightcodeforge/logs/app.log",
            simpleResolver.TranslateBashCommand("type /nightcodeforge/ncf-logs/app.log", ExecutionTier.BareHost));

        var spacedResolver = CreateSpacedPathResolver(isWindows: true);
        var wslGlob = spacedResolver.TranslateBashCommand("ls /nightcodeforge/wks/1/clone/*.cs", ExecutionTier.WslDirect);
        Assert.Equal("ls '/mnt/c/Users/John Doe/My Repo'/*.cs", wslGlob);

        var bareWinGlob = spacedResolver.TranslateBashCommand("dir /nightcodeforge/wks/1/clone/*.cs", ExecutionTier.BareHost);
        Assert.Equal("dir \"C:/Users/John Doe/My Repo\"/*.cs", bareWinGlob);
    }

    [Fact]
    public void TranslateBashCommand_TracksQuoteState_SoAlreadyQuotedVirtualPathsAreNotBroken()
    {
        var winResolver = CreateSpacedPathResolver(isWindows: true);

        Assert.Equal(
            "cat \"/mnt/c/Users/John Doe/My Repo/src/My File.cs\"",
            winResolver.TranslateBashCommand("cat \"/nightcodeforge/wks/1/clone/src/My File.cs\"", ExecutionTier.WslDirect));

        Assert.Equal(
            "cat '/mnt/c/Users/John Doe/My Repo/src/My File.cs'",
            winResolver.TranslateBashCommand("cat '/nightcodeforge/wks/1/clone/src/My File.cs'", ExecutionTier.WslDirect));

        Assert.Equal(
            "type \"C:/Users/John Doe/My Repo/src/My File.cs\"",
            winResolver.TranslateBashCommand("type \"/nightcodeforge/wks/1/clone/src/My File.cs\"", ExecutionTier.BareHost));

        // Transition back to unquoted state after closing quote
        Assert.Equal(
            "cp \"/mnt/c/Users/John Doe/My Repo/a.txt\" '/mnt/c/Users/John Doe/.nightcodeforge/logs'/b.txt",
            winResolver.TranslateBashCommand(
                "cp \"/nightcodeforge/wks/1/clone/a.txt\" /nightcodeforge/ncf-logs/b.txt",
                ExecutionTier.WslDirect));
    }

    [Fact]
    public void TranslateBashCommand_UnixBareHost_UsesPosixQuotingForPathsWithSpacesAndMetacharacters()
    {
        var scope = SandboxScopeDescriptor.ForNightwatch(
            hostNcfLogsPath: "/var/tmp/my logs (1)/ncf",
            wslNcfLogsPath: "/var/tmp/my logs (1)/ncf",
            hostSkillsPath: "/var/tmp/skills",
            wslSkillsPath: "/var/tmp/skills");
        var unixResolver = new SandboxPathResolver(scope) { IsWindowsOverride = false };

        Assert.Equal(
            "cat '/var/tmp/my logs (1)/ncf'/app.log",
            unixResolver.TranslateBashCommand("cat /nightcodeforge/ncf-logs/app.log", ExecutionTier.BareHost));

        Assert.Equal(
            "cat \"/var/tmp/my logs (1)/ncf/app.log\"",
            unixResolver.TranslateBashCommand("cat \"/nightcodeforge/ncf-logs/app.log\"", ExecutionTier.BareHost));
    }
}
