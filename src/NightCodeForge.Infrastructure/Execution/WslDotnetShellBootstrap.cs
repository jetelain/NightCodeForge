namespace NightCodeForge.Infrastructure.Execution;

using NightCodeForge.Core.Execution;

/// <summary>
/// Shared POSIX shell snippet that exposes user-local <c>$HOME/.dotnet</c> SDK installs,
/// <c>$HOME/.dotnet/tools</c> global tools, and standard .NET CLI hygiene variables in WSL non-interactive shells.
/// </summary>
internal static class WslDotnetShellBootstrap
{
    public const string BootstrapSnippet =
        "{ if [ -x \"$HOME/.dotnet/dotnet\" ]; then export DOTNET_ROOT=\"$HOME/.dotnet\"; elif [ -z \"$DOTNET_ROOT\" ]; then if [ -x /usr/lib/dotnet/dotnet ]; then export DOTNET_ROOT=/usr/lib/dotnet; elif [ -x /usr/share/dotnet/dotnet ]; then export DOTNET_ROOT=/usr/share/dotnet; fi; fi; export PATH=\"$HOME/.dotnet:$HOME/.dotnet/tools:$PATH\"; " +
        $"export {DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}=\"${{{DotNetCliEnvironmentConstants.TelemetryOptOutEnvVar}:-{DotNetCliEnvironmentConstants.EnabledFlagValue}}}\"; " +
        $"export {DotNetCliEnvironmentConstants.NoLogoEnvVar}=\"${{{DotNetCliEnvironmentConstants.NoLogoEnvVar}:-{DotNetCliEnvironmentConstants.EnabledFlagValue}}}\"; " +
        $"export {DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar}=\"${{{DotNetCliEnvironmentConstants.MsBuildDisableNodeReuseEnvVar}:-{DotNetCliEnvironmentConstants.EnabledFlagValue}}}\"; " +
        $"export {DotNetCliEnvironmentConstants.RollForwardEnvVar}=\"${{{DotNetCliEnvironmentConstants.RollForwardEnvVar}:-{DotNetCliEnvironmentConstants.RollForwardLatestMajor}}}\"; " +
        $"export {DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}=\"${{{DotNetCliEnvironmentConstants.CliUiLanguageEnvVar}:-{DotNetCliEnvironmentConstants.EnglishUiLanguage}}}\"; " +
        "}";
}
