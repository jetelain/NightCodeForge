using System.Text.Json;
using NightCodeForge.Core.Domain;

namespace NightCodeForge.Core.Tests;

public sealed class CodeStackJvmAndContainerConfigTests : IDisposable
{
    private readonly string _tempDir;

    public CodeStackJvmAndContainerConfigTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-codestack-jvm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("java")]
    [InlineData("jvm")]
    [InlineData("kotlin")]
    [InlineData("maven")]
    [InlineData("gradle")]
    [InlineData("  JAVA ")]
    public void NormalizeStack_MapsJvmAliasesToJvm(string alias)
    {
        Assert.Equal(CodeStack.Jvm, CodeStack.NormalizeStack(alias));
    }

    [Fact]
    public void CodeStackPresets_IncludesJvmAndResolvesIt()
    {
        Assert.Contains(CodeStack.Jvm, CodeStack.All);
        Assert.True(CodeStackPresets.TryResolve("java", out var preset));
        Assert.NotNull(preset);
        Assert.Equal(CodeStack.Jvm, preset!.Name);
        Assert.Equal("Java / JVM", preset.DisplayName);
        Assert.Contains("mdfetch", preset.DefaultSkills);
    }

    [Theory]
    [InlineData("pom.xml")]
    [InlineData("build.gradle")]
    [InlineData("build.gradle.kts")]
    public void Detect_RecognizesJvmMarkerFiles(string markerFile)
    {
        var dir = Path.Combine(_tempDir, markerFile.Replace('.', '_'));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, markerFile), "// marker");

        var detected = CodeStackPresets.Detect(dir);
        Assert.NotNull(detected);
        Assert.Equal(CodeStack.Jvm, detected!.Name);
    }

    [Fact]
    public void WorkspaceProjectConfig_DeserializesWorkspaceContainerConfig()
    {
        const string json = """
            {
              "codeStack": "dotnet",
              "container": {
                "stacks": ["dotnet", "node"],
                "sdkVersions": { "dotnet": "9.0", "node": "20" },
                "dotnetWorkloads": ["maui-android"],
                "includePlaywrightDeps": true,
                "includeAndroidSdk": true,
                "platform": "linux/amd64",
                "customDockerfile": ".nightcodeforge/Dockerfile.custom"
              }
            }
            """;

        var config = JsonSerializer.Deserialize<WorkspaceProjectConfig>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        Assert.NotNull(config);
        Assert.NotNull(config!.Container);
        Assert.Equal(["dotnet", "node"], config.Container!.Stacks);
        Assert.Equal("9.0", config.Container.SdkVersions!["dotnet"]);
        Assert.Equal("20", config.Container.SdkVersions["node"]);
        Assert.Equal(["maui-android"], config.Container.DotnetWorkloads);
        Assert.True(config.Container.IncludePlaywrightDeps);
        Assert.True(config.Container.IncludeAndroidSdk);
        Assert.Equal("linux/amd64", config.Container.Platform);
        Assert.Equal(".nightcodeforge/Dockerfile.custom", config.Container.CustomDockerfile);
    }
}
