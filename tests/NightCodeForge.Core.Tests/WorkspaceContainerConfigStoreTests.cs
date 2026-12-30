using System.Text.Json.Nodes;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Services;
using Xunit;

namespace NightCodeForge.Core.Tests;

public sealed class WorkspaceContainerConfigStoreTests : IDisposable
{
    private readonly string _tempDir;

    public WorkspaceContainerConfigStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ncf-container-cfg-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Save_PreservesExistingJsonKeys_AndRoundTripsContainerConfig()
    {
        var configDir = Path.Combine(_tempDir, ".nightcodeforge");
        Directory.CreateDirectory(configDir);
        var configPath = Path.Combine(configDir, "config.json");
        File.WriteAllText(configPath, """
            {
              "codeStack": "dotnet",
              "buildCommand": "dotnet build custom.sln",
              "customUserKey": { "nested": true }
            }
            """);

        var containerCfg = new WorkspaceContainerConfig
        {
            IncludePlaywrightDeps = true,
            IncludeAndroidSdk = true,
            DotnetWorkloads = ["android", "maui-android"],
            Platform = "linux/amd64"
        };

        WorkspaceContainerConfigStore.Save(_tempDir, containerCfg);

        var root = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        Assert.Equal("dotnet", root["codeStack"]?.GetValue<string>());
        Assert.Equal("dotnet build custom.sln", root["buildCommand"]?.GetValue<string>());
        Assert.True(root["customUserKey"]?["nested"]?.GetValue<bool>());

        var readBack = WorkspaceContainerConfigStore.Read(_tempDir);
        Assert.NotNull(readBack);
        Assert.True(readBack.IncludePlaywrightDeps);
        Assert.True(readBack.IncludeAndroidSdk);
        Assert.Equal(["android", "maui-android"], readBack.DotnetWorkloads);
        Assert.Equal("linux/amd64", readBack.Platform);
    }

    [Fact]
    public void ReadAndSave_ThrowExplicitly_WhenExistingConfigIsMalformedJson()
    {
        var configDir = Path.Combine(_tempDir, ".nightcodeforge");
        Directory.CreateDirectory(configDir);
        var configPath = Path.Combine(configDir, "config.json");
        File.WriteAllText(configPath, "{ not valid json ");

        var readEx = Assert.Throws<InvalidOperationException>(() => WorkspaceContainerConfigStore.Read(_tempDir));
        Assert.Contains("Malformed JSON", readEx.Message);

        var saveEx = Assert.Throws<InvalidOperationException>(() =>
            WorkspaceContainerConfigStore.Save(_tempDir, new WorkspaceContainerConfig { IncludePlaywrightDeps = true }));
        Assert.Contains("Malformed JSON", saveEx.Message);
        Assert.Equal("{ not valid json ", File.ReadAllText(configPath));
    }

    [Fact]
    public void ResolvePreview_DetectsStackV7_ComposedExtras_CustomImage_AndCustomDockerfile()
    {
        File.WriteAllText(Path.Combine(_tempDir, "App.csproj"), "<Project />");

        var autoDotnet = WorkspaceContainerConfigStore.ResolvePreview(_tempDir, configuredContainerImage: "", containerConfig: null);
        Assert.True(autoDotnet.IsAutoResolved);
        Assert.Equal("ncf-agent-dotnet:v7", autoDotnet.ImageTag);

        var legacyAlias = WorkspaceContainerConfigStore.ResolvePreview(_tempDir, "ncf-agent-base:latest", null);
        Assert.True(legacyAlias.IsAutoResolved);
        Assert.Equal("ncf-agent-dotnet:v7", legacyAlias.ImageTag);

        var customOverride = WorkspaceContainerConfigStore.ResolvePreview(_tempDir, "ghcr.io/myorg/custom:1.0", null);
        Assert.False(customOverride.IsAutoResolved);
        Assert.Equal("ghcr.io/myorg/custom:1.0", customOverride.ImageTag);

        var composed = WorkspaceContainerConfigStore.ResolvePreview(
            _tempDir,
            configuredContainerImage: "",
            new WorkspaceContainerConfig
            {
                IncludePlaywrightDeps = true,
                DotnetWorkloads = ["maui-android"]
            });
        Assert.True(composed.IsAutoResolved);
        Assert.Equal("ncf-stack-<composed>:v7", composed.ImageTag);
        Assert.Contains("Playwright deps", composed.Summary);
        Assert.Contains("maui-android", composed.Summary);

        var configDir = Path.Combine(_tempDir, ".nightcodeforge");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "Dockerfile"), "FROM ubuntu:24.04\n");

        var customDocker = WorkspaceContainerConfigStore.ResolvePreview(_tempDir, "", null);
        Assert.True(customDocker.IsCustomDockerfile);
        Assert.Equal("ncf-stack-custom:v7", customDocker.ImageTag);
    }
}
