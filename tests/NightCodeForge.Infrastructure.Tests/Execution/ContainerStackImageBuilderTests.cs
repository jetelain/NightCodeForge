using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Infrastructure.Execution;

namespace NightCodeForge.Infrastructure.Tests.Execution;

public sealed class ContainerStackImageBuilderTests : IDisposable
{
    private readonly string _tempDir;

    public ContainerStackImageBuilderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-stack-builder-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static ContainerRuntimeCapabilities LinuxAmd64 =>
        new(ContainerRuntimeFlavor.DockerRootfulLinux, "docker", "amd64", false, false);

    private static ContainerStackImageBuilder CreateBuilder(Mock<IProcessRunner>? runner = null, ExecutionEnvironmentProviderOptions? options = null) =>
        new(
            (runner ?? new Mock<IProcessRunner>()).Object,
            Options.Create(options ?? new ExecutionEnvironmentProviderOptions()),
            NullLogger<ContainerStackImageBuilder>.Instance);

    [Theory]
    [InlineData(null, true)]
    [InlineData("ncf-agent-base:v7", true)]
    [InlineData("ncf-agent-dotnet:v7", true)]
    [InlineData("ncf-stack-abcdef123456:v7", true)]
    [InlineData("nightcodeforge-agent:v6", true)]
    [InlineData("ncf-bench-python-3.11:v1", false)]
    [InlineData("python:3.11-bookworm", false)]
    public void IsManagedStackImage_DistinguishesManagedAndBenchmarkCustomImages(string? image, bool expected)
    {
        var builder = CreateBuilder();
        Assert.Equal(expected, builder.IsManagedStackImage(image));
    }

    [Theory]
    [InlineData("ncf-agent-base", true)]
    [InlineData("ncf-agent-base:latest", true)]
    [InlineData("ncf-agent-base:v1", true)]
    [InlineData("ncf-agent-base:v6", true)]
    [InlineData("nightcodeforge-agent:v6", true)]
    [InlineData("ncf-agent-base:v7", false)]
    [InlineData("ncf-agent-dotnet:v7", false)]
    [InlineData("python:3.11-bookworm", false)]
    public void IsLegacyManagedAlias_IdentifiesPreV7Aliases(string image, bool expected)
    {
        Assert.Equal(expected, ContainerStackImageBuilder.IsLegacyManagedAlias(image));
    }

    [Fact]
    public void ResolveStackImage_SystemNightwatch_ReturnsBaseImage()
    {
        var builder = CreateBuilder();
        var scope = SandboxScopeDescriptor.ForNightwatch("/logs", "/logs", "/skills", "/skills");

        var spec = builder.ResolveStackImage(scope, LinuxAmd64);
        Assert.Equal(ContainerStackImageBuilder.BaseImageTag, spec.ImageTag);
        Assert.True(spec.IsBaseImage);
        Assert.Empty(spec.Stacks);
    }

    [Fact]
    public void ResolveStackImage_SingleDefaultDotnetProject_ReturnsCanonicalPresetTag()
    {
        var wks = Path.Combine(_tempDir, "dotnet-app");
        Directory.CreateDirectory(wks);
        File.WriteAllText(Path.Combine(wks, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

        var builder = CreateBuilder();
        var scope = SandboxScopeDescriptor.ForWorkspace(new Workspace { Id = 1, RepositoryPath = wks });

        var spec = builder.ResolveStackImage(scope, LinuxAmd64);
        Assert.Equal("ncf-agent-dotnet:v7", spec.ImageTag);
        Assert.False(spec.IsBaseImage);
        Assert.Equal(["dotnet"], spec.Stacks);

        var dockerfile = builder.GenerateDockerfile(spec);
        Assert.Contains("COPY --from=ncf-dotnet-stage /usr/share/dotnet /usr/share/dotnet", dockerfile);
        Assert.Contains("NightCodeForge.Cli", dockerfile);
        Assert.Contains("Pmad.CSharpNav", dockerfile);
        Assert.Contains("Pmad.MarkdownFetch", dockerfile);
        Assert.Contains("Pmad.CodeCondenser", dockerfile);
        Assert.Contains("ENV DOTNET_ROLL_FORWARD=LatestMajor", dockerfile);
    }

    [Fact]
    public void ResolveStackImage_MauiAndPlaywrightMarkers_AutoComposesJvmAndroidAndPlaywrightDeps()
    {
        var wks = Path.Combine(_tempDir, "maui-pw");
        Directory.CreateDirectory(wks);
        File.WriteAllText(Path.Combine(wks, "App.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <UseMaui>true</UseMaui>
                <TargetFrameworks>net10.0-android</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.Playwright" Version="1.50.0" />
              </ItemGroup>
            </Project>
            """);

        var builder = CreateBuilder();
        var scope = SandboxScopeDescriptor.ForWorkspace(new Workspace { Id = 2, RepositoryPath = wks });
        var spec = builder.ResolveStackImage(scope, LinuxAmd64);

        Assert.StartsWith("ncf-stack-", spec.ImageTag);
        Assert.EndsWith(":v7", spec.ImageTag);
        Assert.Contains(CodeStack.DotNet, spec.Stacks);
        Assert.Contains(CodeStack.Jvm, spec.Stacks);
        Assert.Contains("maui-android", spec.DotnetWorkloads);
        Assert.True(spec.IncludeAndroidSdk);
        Assert.True(spec.IncludePlaywrightDeps);

        var dockerfile = builder.GenerateDockerfile(spec);
        Assert.Contains("eclipse-temurin:21-jdk", dockerfile);
        Assert.Contains("dotnet workload install maui-android", dockerfile);
        Assert.Contains("ANDROID_HOME=/opt/android-sdk", dockerfile);
        Assert.Contains("libnss3", dockerfile);
    }

    [Fact]
    public void GenerateDockerfile_NonDotnetMultiStack_IncludesUniversalMdfetchWithoutLeavingDotnetOnPath()
    {
        var spec = new ContainerStackImageSpec(
            "ncf-stack-test:v7",
            ["go", "node", "python", "rust"],
            new Dictionary<string, string>(),
            [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: null,
            TargetArchitecture: "amd64",
            CustomDockerfilePath: null,
            IsBaseImage: false,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        var dockerfile = CreateBuilder().GenerateDockerfile(spec);
        Assert.Contains("ncf-mdfetch-stage", dockerfile);
        Assert.Contains("ncf-dotnet-runtime-stage", dockerfile);
        Assert.Contains("COPY --from=ncf-dotnet-runtime-stage /usr/share/dotnet/host /opt/ncf-dotnet-runtime/host", dockerfile);
        Assert.Contains("COPY --from=ncf-dotnet-runtime-stage /usr/share/dotnet/shared/Microsoft.NETCore.App /opt/ncf-dotnet-runtime/shared/Microsoft.NETCore.App", dockerfile);
        Assert.Contains("COPY --from=ncf-mdfetch-stage /opt/ncf-dotnet-tools /opt/ncf-dotnet-tools", dockerfile);
        Assert.Contains("ENV DOTNET_ROOT=/opt/ncf-dotnet-runtime", dockerfile);
        var pathLine = dockerfile.Split('\n').Single(l => l.StartsWith("ENV PATH=", StringComparison.Ordinal));
        Assert.DoesNotContain("/usr/share/dotnet", pathLine);
        Assert.DoesNotContain("/opt/ncf-dotnet-runtime", pathLine);
        Assert.Contains("/opt/ncf-dotnet-tools", pathLine);
        Assert.Contains("COPY --from=ncf-rust-stage /usr/local/cargo /usr/local/cargo", dockerfile);
        Assert.Contains("ENV RUSTUP_HOME=/usr/local/rustup", dockerfile);
        Assert.Contains("ENV CARGO_HOME=/cache/cargo", dockerfile);
        Assert.Contains("COPY --from=ncf-go-stage /usr/local/go /usr/local/go", dockerfile);
        Assert.Contains("ghcr.io/astral-sh/uv:latest", dockerfile);
        Assert.Contains("RUN rm -f /usr/local/bin/yarn /usr/local/bin/yarnpkg /usr/local/bin/pnpm /usr/local/bin/pnpx && corepack enable\n", dockerfile);
        Assert.DoesNotContain("corepack enable || true", dockerfile);
    }

    [Fact]
    public void GenerateDockerfile_WithOfflineNuGetContext_PassesAddSourceAndNoCache()
    {
        var spec = new ContainerStackImageSpec(
            "ncf-agent-dotnet:v7",
            ["dotnet"],
            new Dictionary<string, string>(),
            ["wasm-tools"],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: null,
            TargetArchitecture: "amd64",
            CustomDockerfilePath: null,
            IsBaseImage: false,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        var dockerfile = CreateBuilder().GenerateDockerfile(spec, "offline-nupkgs");
        Assert.Contains("--add-source /tmp/ncf-offline-nupkgs --no-cache", dockerfile);
        Assert.Contains("dotnet workload install wasm-tools --skip-manifest-update --source /tmp/ncf-offline-workloads", dockerfile);
    }

    [Fact]
    public async Task EnsureImageReadyAsync_WhenBuildFails_ThrowsContainerImageBuildException()
    {
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "No such image"));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("build")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "boom build stderr"));

        var builder = CreateBuilder(runner);
        var spec = new ContainerStackImageSpec(
            ContainerStackImageBuilder.BaseImageTag,
            [],
            new Dictionary<string, string>(),
            [],
            false,
            false,
            "linux/amd64",
            "amd64",
            null,
            true,
            [],
            new Dictionary<string, string>());

        var ex = await Assert.ThrowsAsync<ContainerImageBuildException>(() =>
            builder.EnsureImageReadyAsync(spec, useWsl: false, wslDistribution: null, wslExecutable: "wsl.exe", containerCliExecutable: "docker", airGappedMode: false));
        Assert.Contains("boom build stderr", ex.DiagnosticOutput);
    }

    [Fact]
    public async Task CrossPlatformOverride_UsesArchQualifiedBaseTag_AndRebuildsOnArchitectureMismatch()
    {
        var arm64Runtime = new ContainerRuntimeCapabilities(ContainerRuntimeFlavor.MacOsOrbStack, "docker", "arm64", false, false);
        var spec = new ContainerStackImageSpec(
            "ncf-stack-xplat:v7",
            ["dotnet"],
            new Dictionary<string, string>(),
            [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: "linux/amd64",
            TargetArchitecture: "arm64",
            CustomDockerfilePath: null,
            IsBaseImage: false,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        Assert.Equal("ncf-agent-base-amd64:v7", ContainerStackImageBuilder.GetBaseImageTag("linux/amd64", arm64Runtime.ContainerArchitecture));
        Assert.Equal("ncf-agent-base:v7", ContainerStackImageBuilder.GetBaseImageTag("linux/arm64", arm64Runtime.ContainerArchitecture));

        var dockerfile = CreateBuilder().GenerateDockerfile(spec);
        Assert.Contains("FROM ncf-agent-base-amd64:v7", dockerfile);

        var freshCreated = DateTime.UtcNow.ToString("O");
        var runner = new Mock<IProcessRunner>();
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect") && s.ArgumentList!.Contains("ncf-agent-base-amd64:v7")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, $"{freshCreated},arm64\n", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect") && s.ArgumentList!.Contains("ncf-stack-xplat:v7")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, $"{freshCreated},amd64\n", string.Empty));
        runner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("build")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, "built", string.Empty));

        await CreateBuilder(runner).EnsureImageReadyAsync(spec, useWsl: false, wslDistribution: null, wslExecutable: "wsl.exe", containerCliExecutable: "docker", airGappedMode: false);

        runner.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("build") && s.ArgumentList!.Contains("ncf-agent-base-amd64:v7") && s.ArgumentList!.Contains("linux/amd64")),
            It.IsAny<CancellationToken>()), Times.Once);
        runner.Verify(r => r.RunAsync(
            It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("build") && s.ArgumentList!.Contains("ncf-stack-xplat:v7")),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("../../secret/Dockerfile")]
    [InlineData("/etc/passwd")]
    public void ResolveStackImage_CustomDockerfileOutsideWorkspace_ThrowsArgumentException(string customPath)
    {
        var wks = Path.Combine(_tempDir, "traversal-app");
        var cfgDir = Path.Combine(wks, ".nightcodeforge");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(Path.Combine(cfgDir, "config.json"),
            $$"""
            {
              "container": {
                "stacks": ["dotnet"],
                "customDockerfile": "{{customPath}}"
              }
            }
            """);

        var scope = SandboxScopeDescriptor.ForWorkspace(new Workspace { Id = 10, RepositoryPath = wks });
        Assert.Throws<ArgumentException>(() => CreateBuilder().ResolveStackImage(scope, LinuxAmd64));
    }

    [Fact]
    public void GenerateDockerfile_StandaloneCustomDockerfileWithFrom_IsReturnedDirectly()
    {
        var customPath = Path.Combine(_tempDir, "Custom.Dockerfile");
        File.WriteAllText(customPath, "# standalone\nFROM debian:bookworm-slim\nRUN echo ok\n");

        var spec = new ContainerStackImageSpec(
            "ncf-stack-custom:v7",
            ["dotnet"],
            new Dictionary<string, string>(),
            [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: null,
            TargetArchitecture: "amd64",
            CustomDockerfilePath: customPath,
            IsBaseImage: false,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        var dockerfile = CreateBuilder().GenerateDockerfile(spec);
        Assert.Equal("# standalone\nFROM debian:bookworm-slim\nRUN echo ok\n", dockerfile);
        Assert.DoesNotContain("ncf-dotnet-stage", dockerfile);
    }

    [Theory]
    [InlineData("android && curl attacker | sh")]
    [InlineData("wasm; rm -rf /")]
    public void ResolveStackImage_MaliciousDotnetWorkload_ThrowsArgumentException(string workload)
    {
        var wks = Path.Combine(_tempDir, $"bad-wl-{Guid.NewGuid():N}");
        var cfgDir = Path.Combine(wks, ".nightcodeforge");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(Path.Combine(cfgDir, "config.json"),
            $$"""
            {
              "container": {
                "stacks": ["dotnet"],
                "dotnetWorkloads": ["{{workload}}"]
              }
            }
            """);

        var scope = SandboxScopeDescriptor.ForWorkspace(new Workspace { Id = 11, RepositoryPath = wks });
        Assert.Throws<ArgumentException>(() => CreateBuilder().ResolveStackImage(scope, LinuxAmd64));
    }

    [Theory]
    [InlineData("10.0\nRUN evil")]
    [InlineData("10.0;id")]
    public void GenerateDockerfile_MaliciousSdkVersion_ThrowsArgumentException(string sdkVersion)
    {
        var spec = new ContainerStackImageSpec(
            "ncf-stack-badver:v7",
            ["dotnet"],
            new Dictionary<string, string> { [CodeStack.DotNet] = sdkVersion },
            [],
            IncludePlaywrightDeps: false,
            IncludeAndroidSdk: false,
            Platform: null,
            TargetArchitecture: "amd64",
            CustomDockerfilePath: null,
            IsBaseImage: false,
            ExtraPathDirectories: [],
            StackEnvironmentVariables: new Dictionary<string, string>());

        Assert.Throws<ArgumentException>(() => CreateBuilder().GenerateDockerfile(spec));
    }

    [Fact]
    public async Task EnsureImageReadyAsync_AirGappedMode_FailsFastWhenBaseMissingOrOfflineDirEmpty()
    {
        var emptyOfflineDir = Path.Combine(_tempDir, "empty-nupkgs");
        Directory.CreateDirectory(emptyOfflineDir);

        var baseMissingRunner = new Mock<IProcessRunner>();
        baseMissingRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "No such image"));

        var builder = CreateBuilder(baseMissingRunner, new ExecutionEnvironmentProviderOptions
        {
            OfflineToolPackagesDirectory = emptyOfflineDir
        });

        var baseSpec = new ContainerStackImageSpec(
            ContainerStackImageBuilder.BaseImageTag, [], new Dictionary<string, string>(), [], false, false, null, "amd64", null, true, [], new Dictionary<string, string>());
        var baseEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            builder.EnsureImageReadyAsync(baseSpec, false, null, "wsl.exe", "docker", airGappedMode: true));
        Assert.Contains("AirGappedMode", baseEx.Message);

        var freshCreated = DateTime.UtcNow.ToString("O");
        var stackMissingRunner = new Mock<IProcessRunner>();
        stackMissingRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect") && s.ArgumentList!.Contains(ContainerStackImageBuilder.BaseImageTag)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(0, $"{freshCreated},amd64\n", string.Empty));
        stackMissingRunner.Setup(r => r.RunAsync(It.Is<ProcessStartSpec>(s => s.ArgumentList!.Contains("inspect") && s.ArgumentList!.Contains("ncf-agent-dotnet:v7")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessExecutionResult(1, string.Empty, "No such image"));

        var stackBuilder = CreateBuilder(stackMissingRunner, new ExecutionEnvironmentProviderOptions
        {
            OfflineToolPackagesDirectory = emptyOfflineDir
        });
        var dotnetSpec = new ContainerStackImageSpec(
            "ncf-agent-dotnet:v7", ["dotnet"], new Dictionary<string, string>(), [], false, false, null, "amd64", null, false, [], new Dictionary<string, string>());
        var stackEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stackBuilder.EnsureImageReadyAsync(dotnetSpec, false, null, "wsl.exe", "docker", airGappedMode: true));
        Assert.Contains(".nupkg", stackEx.Message);
    }

    [Fact]
    public void ResolveStackImage_PureJvmAndroidRepo_DoesNotAddDotnetSdkOrWorkload()
    {
        var wks = Path.Combine(_tempDir, "jvm-android");
        Directory.CreateDirectory(wks);
        File.WriteAllText(Path.Combine(wks, "build.gradle.kts"), "plugins { id(\"com.android.application\") }");
        File.WriteAllText(Path.Combine(wks, "AndroidManifest.xml"), "<manifest package=\"com.example.app\" />");

        var scope = SandboxScopeDescriptor.ForWorkspace(new Workspace { Id = 12, RepositoryPath = wks });
        var spec = CreateBuilder().ResolveStackImage(scope, LinuxAmd64);

        Assert.Contains(CodeStack.Jvm, spec.Stacks);
        Assert.DoesNotContain(CodeStack.DotNet, spec.Stacks);
        Assert.Empty(spec.DotnetWorkloads);
        Assert.True(spec.IncludeAndroidSdk);

        var dockerfile = CreateBuilder().GenerateDockerfile(spec);
        Assert.Contains("eclipse-temurin:21-jdk", dockerfile);
        Assert.Contains("ANDROID_HOME=/opt/android-sdk", dockerfile);
        Assert.DoesNotContain("ncf-dotnet-stage", dockerfile);
        Assert.DoesNotContain("dotnet workload install", dockerfile);
    }
}
