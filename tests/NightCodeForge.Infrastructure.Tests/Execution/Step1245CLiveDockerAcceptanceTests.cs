using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Execution;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

/// <summary>
/// Live Docker acceptance tests for Step 12.45C:
/// 1. Dockerfile hash stamp + auto-rebuild + headless Chromium launch &amp; PNG screenshot on <c>ncf-agent-dotnet:v7</c>.
/// 2. Live Android SDK bootstrap into <c>ncf-android-sdk-{arch}</c> (cmdline-tools, platform-tools, android-36, licenses).
/// </summary>
public sealed class Step1245CLiveDockerAcceptanceTests
{
    private static async Task<(bool UseWsl, string? Distro, ContainerRuntimeCapabilities Runtime, SystemProcessRunner Runner, IOptions<ExecutionEnvironmentProviderOptions> Options, WorkspacePathResolver PathResolver, ContainerStackImageBuilder StackBuilder)> CreateLiveContextAsync()
    {
        var runner = new SystemProcessRunner(NullLogger<SystemProcessRunner>.Instance);
        var defaultOptions = Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions());
        var wslMetadata = new WslMetadataService(runner, defaultOptions, NullLogger<WslMetadataService>.Instance);
        var useWsl = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var distro = useWsl ? wslMetadata.GetDefaultDistributionName() : null;
        var opts = Microsoft.Extensions.Options.Options.Create(new ExecutionEnvironmentProviderOptions
        {
            DefaultWslDistribution = distro,
            WslExecutable = ContainerRuntimeDetector.DefaultWslExecutable
        });
        var detector = new ContainerRuntimeDetector(runner, opts, NullLogger<ContainerRuntimeDetector>.Instance);
        var runtime = await detector.DetectAsync(useWsl, distro, ContainerRuntimeDetector.DefaultWslExecutable);
        var pathResolver = new WorkspacePathResolver(wslMetadata, opts);
        var stackBuilder = new ContainerStackImageBuilder(runner, opts, pathResolver, NullLogger<ContainerStackImageBuilder>.Instance);
        return (useWsl, distro, runtime, runner, opts, pathResolver, stackBuilder);
    }

    [Fact]
    [Trait("Category", "Acceptance")]
    public async Task BaseAndDotnetImages_CarryHashLabel_AndLaunchHeadlessChromiumToWritePng()
    {
        var (useWsl, distro, runtime, runner, _, _, stackBuilder) = await CreateLiveContextAsync();
        var dotnetSpec = ContainerStackImageBuilder.TryBuildSpecForExplicitManagedImage(
            ContainerStackImageBuilder.DotnetImageTag,
            runtime)!;

        await stackBuilder.EnsureImageReadyAsync(
            dotnetSpec,
            useWsl,
            distro,
            ContainerRuntimeDetector.DefaultWslExecutable,
            runtime.ContainerCliExecutable,
            airGappedMode: false);

        var targetOpts = new ContainerExecutorOptions
        {
            UseWsl = useWsl,
            WslDistribution = distro,
            WslExecutable = ContainerRuntimeDetector.DefaultWslExecutable,
            ShellExecutable = runtime.ContainerCliExecutable
        };

        var inspectSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(
            targetOpts,
            ["image", "inspect", "-f", "{{.Created}},{{.Architecture}},{{json .Config.Labels}}", ContainerStackImageBuilder.DotnetImageTag],
            timeoutSeconds: 15);
        var inspectResult = await runner.RunAsync(inspectSpec);
        Assert.Equal(0, inspectResult.ExitCode);

        var parts = inspectResult.StandardOutput.Trim().Split(',', 3);
        Assert.Equal(3, parts.Length);
        var labels = JsonSerializer.Deserialize<Dictionary<string, string>>(parts[2]);
        Assert.NotNull(labels);
        Assert.Equal(
            ContainerStackImageBuilder.ComputeDockerfileHash(dotnetSpec),
            labels[ContainerStackImageBuilder.DockerfileHashLabelName]);

        // Verify fonts-noto-color-emoji and Chromium runtime launch + PNG write using Microsoft.Playwright
        var pwVolume = $"{ContainerExecutorOptions.PlaywrightVolumePrefix}{ContainerRuntimeDetector.NormalizeArchitecture(runtime.ContainerArchitecture)}";
        const string probeScript =
            "set -e; " +
            "fc-list | grep -qi 'Noto Color Emoji' || { echo 'MISSING_EMOJI_FONT'; exit 1; }; " +
            "mkdir -p /tmp/ncf-pw-smoke; cd /tmp/ncf-pw-smoke; " +
            "cat > Smoke.csproj <<'EOF'\n" +
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>\n" +
            "  <ItemGroup><PackageReference Include=\"Microsoft.Playwright\" Version=\"1.52.0\" /></ItemGroup>\n" +
            "</Project>\n" +
            "EOF\n" +
            "cat > Program.cs <<'EOF'\n" +
            "using Microsoft.Playwright;\n" +
            "var installExit = Microsoft.Playwright.Program.Main([\"install\", \"chromium\"]);\n" +
            "if (installExit != 0) throw new Exception($\"playwright install exited {installExit}\");\n" +
            "using var pw = await Playwright.CreateAsync();\n" +
            "await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });\n" +
            "var page = await browser.NewPageAsync();\n" +
            "await page.SetContentAsync(\"<h1>NCF Step 12.45C 🚀</h1>\");\n" +
            "var png = await page.ScreenshotAsync();\n" +
            "if (png.Length < 100 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) throw new Exception(\"Invalid PNG\");\n" +
            "Console.WriteLine($\"PNG_OK:{png.Length}\");\n" +
            "EOF\n" +
            "dotnet run --no-launch-profile -v q; " +
            "rm -rf /tmp/ncf-pw-smoke";

        var runArgs = new List<string> { "run", "--rm" };
        if (runtime.IsSelinuxEnforcing)
        {
            runArgs.AddRange(["--security-opt", "label=disable"]);
        }
        runArgs.AddRange(["-v", $"{pwVolume}:{ContainerExecutorOptions.ContainerPlaywrightCachePath}:rw"]);
        runArgs.Add(ContainerStackImageBuilder.DotnetImageTag);
        runArgs.AddRange(["sh", "-c", probeScript]);

        var runSpec = ContainerMountAndDriftBuilder.BuildDockerProcessSpec(targetOpts, runArgs, timeoutSeconds: 300);
        var runResult = await runner.RunAsync(runSpec);
        Assert.True(runResult.ExitCode == 0, $"Chromium smoke test failed (exit {runResult.ExitCode}):\nSTDOUT:\n{runResult.StandardOutput}\nSTDERR:\n{runResult.StandardError}");
        Assert.Contains("PNG_OK:", runResult.StandardOutput);
    }

    [Fact]
    [Trait("Category", "Acceptance")]
    public async Task AndroidSdkProvisioner_BootstrapsVolumeWithCmdlineToolsPlatformToolsApi36AndLicenses()
    {
        var (useWsl, distro, runtime, runner, opts, _, stackBuilder) = await CreateLiveContextAsync();
        var provisioner = new ContainerAndroidSdkProvisioner(
            runner,
            stackBuilder,
            opts,
            NullLogger<ContainerAndroidSdkProvisioner>.Instance);

        var result = await provisioner.EnsureAndroidSdkProvisionedAsync(
            runtime,
            useWsl,
            distro,
            ContainerRuntimeDetector.DefaultWslExecutable,
            platform: null,
            apiLevels: ["android-36"],
            bootstrapImageTag: null,
            airGappedMode: false);

        Assert.True(result.Succeeded, result.DiagnosticMessage);
        Assert.True(result.Status.HasCmdlineTools);
        Assert.True(result.Status.HasPlatformTools);
        Assert.True(result.Status.HasAcceptedLicenses);
        Assert.Contains("android-36", result.Status.InstalledPlatforms);
    }
}
