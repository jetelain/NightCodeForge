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

    [Fact]
    public void NormalizeAndValidateAndroidApiLevels_NormalizesDefaultsDeduplicatesAndRejectsInvalid()
    {
        Assert.Equal(["android-36"], WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(null));
        Assert.Equal(["android-36"], WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels([]));
        Assert.Equal(["android-35", "android-36"], WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(["36", "android-35", "android-36"]));

        Assert.Throws<ArgumentException>(() => WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(["36; rm -rf /"]));
        Assert.Throws<ArgumentException>(() => WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(["android-abc"]));
        Assert.Throws<ArgumentException>(() => WorkspaceContainerConfigStore.NormalizeAndValidateAndroidApiLevels(["   "]));
    }

    [Fact]
    public void EvaluatePinnedStockImageOverride_DetectsBypassedDerivedStackImage_WithDepth4ConditionalMaui()
    {
        var nestedDir = Path.Combine(_tempDir, "src", "Apps", "Mobile");
        Directory.CreateDirectory(nestedDir);
        File.WriteAllText(Path.Combine(nestedDir, "Directory.Build.props"),
            """
            <Project>
              <PropertyGroup>
                <UseMaui Condition="'$(BuildMaui)' == 'true'">true</UseMaui>
                <TargetFrameworks>net10.0;net10.0-android</TargetFrameworks>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(nestedDir, "Mobile.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var warning = WorkspaceContainerConfigStore.EvaluatePinnedStockImageOverride(
            _tempDir,
            "ncf-agent-dotnet:v7",
            containerConfig: null);

        Assert.NotNull(warning);
        Assert.Equal("ncf-agent-dotnet:v7", warning.PinnedImage);
        Assert.Equal("ncf-stack-<composed>:v7", warning.AutoResolvedImage);
        Assert.Contains("JDK", warning.AutoResolvedSummary);
        Assert.Contains("Android SDK", warning.AutoResolvedSummary);
        Assert.DoesNotContain("jvm", warning.AutoResolvedSummary, StringComparison.OrdinalIgnoreCase);

        // No warning for custom external image or auto-resolved null
        Assert.Null(WorkspaceContainerConfigStore.EvaluatePinnedStockImageOverride(_tempDir, "ghcr.io/org/custom:1", null));
        Assert.Null(WorkspaceContainerConfigStore.EvaluatePinnedStockImageOverride(_tempDir, null, null));
    }

    [Fact]
    public void Save_PreservesAndroidApiLevelsAcrossMerge()
    {
        var cfg = new WorkspaceContainerConfig
        {
            IncludeAndroidSdk = true,
            AndroidApiLevels = ["35", "android-36"]
        };
        WorkspaceContainerConfigStore.Save(_tempDir, cfg);

        var loaded = WorkspaceContainerConfigStore.Read(_tempDir);
        Assert.NotNull(loaded);
        Assert.Equal(["android-35", "android-36"], loaded.AndroidApiLevels);

        var merged = WorkspaceContainerConfigStore.MergeCapabilityFields(
            loaded,
            includePlaywrightDeps: false,
            includeAndroidSdk: true,
            dotnetWorkloadsText: "maui-android, maui-tizen",
            platform: null);
        Assert.Equal(["android-35", "android-36"], merged.AndroidApiLevels);
        Assert.Equal(["maui-android", "maui-tizen"], merged.DotnetWorkloads);
    }

    [Fact]
    public void ResolvePreview_AndroidApiLevelsWithoutAndroidSdk_DoesNotForceComposedStack_AndArchRegexStrict()
    {
        File.WriteAllText(Path.Combine(_tempDir, "App.csproj"), "<Project />");
        var preview = WorkspaceContainerConfigStore.ResolvePreview(
            _tempDir,
            configuredContainerImage: null,
            new WorkspaceContainerConfig { AndroidApiLevels = ["android-36"] });

        Assert.Equal("ncf-agent-dotnet:v7", preview.ImageTag);
        Assert.True(WorkspaceContainerConfigStore.IsPinnedStockManagedImage("ncf-agent-base-amd64:v7"));
        Assert.True(WorkspaceContainerConfigStore.IsPinnedStockManagedImage("ncf-agent-base-arm64:v7"));
        Assert.False(WorkspaceContainerConfigStore.IsPinnedStockManagedImage("ncf-agent-base-foo:v7"));
    }

    [Fact]
    public void ResolvePreview_CustomDockerfile_RejectsTraversalSiblingPrefixAndRootedPaths()
    {
        var siblingDir = _tempDir + "-sibling";
        Directory.CreateDirectory(siblingDir);
        try
        {
            var outsideDockerfile = Path.Combine(siblingDir, "Dockerfile");
            File.WriteAllText(outsideDockerfile, "FROM ubuntu:24.04\n");

            var traversal = WorkspaceContainerConfigStore.ResolvePreview(
                _tempDir,
                configuredContainerImage: "",
                new WorkspaceContainerConfig
                {
                    CustomDockerfile = Path.Combine("..", Path.GetFileName(siblingDir), "Dockerfile")
                });
            Assert.False(traversal.IsCustomDockerfile);

            var rooted = WorkspaceContainerConfigStore.ResolvePreview(
                _tempDir,
                configuredContainerImage: "",
                new WorkspaceContainerConfig
                {
                    CustomDockerfile = outsideDockerfile
                });
            Assert.False(rooted.IsCustomDockerfile);

            var insideDir = Path.Combine(_tempDir, "docker");
            Directory.CreateDirectory(insideDir);
            File.WriteAllText(Path.Combine(insideDir, "Dockerfile.dev"), "FROM ubuntu:24.04\n");

            var contained = WorkspaceContainerConfigStore.ResolvePreview(
                _tempDir,
                configuredContainerImage: "",
                new WorkspaceContainerConfig
                {
                    CustomDockerfile = Path.Combine("docker", "Dockerfile.dev")
                });
            Assert.True(contained.IsCustomDockerfile);
        }
        finally
        {
            if (Directory.Exists(siblingDir))
            {
                Directory.Delete(siblingDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ResolvePreview_CustomDockerfile_RejectsEscapingFileAndDirectorySymlinks()
    {
        var outsideDir = _tempDir + "-outside-link";
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsideDockerfile = Path.Combine(outsideDir, "Dockerfile");
            File.WriteAllText(outsideDockerfile, "FROM ubuntu:24.04\n");

            var fileLinkPath = Path.Combine(_tempDir, "Dockerfile.link");
            if (!TryCreateFileSymlink(fileLinkPath, outsideDockerfile))
            {
                return;
            }

            var fileLinkPreview = WorkspaceContainerConfigStore.ResolvePreview(
                _tempDir,
                configuredContainerImage: "",
                new WorkspaceContainerConfig { CustomDockerfile = "Dockerfile.link" });
            Assert.False(fileLinkPreview.IsCustomDockerfile);

            var dirLinkPath = Path.Combine(_tempDir, "linked-docker");
            if (!TryCreateDirectorySymlink(dirLinkPath, outsideDir))
            {
                return;
            }

            var dirLinkPreview = WorkspaceContainerConfigStore.ResolvePreview(
                _tempDir,
                configuredContainerImage: "",
                new WorkspaceContainerConfig { CustomDockerfile = Path.Combine("linked-docker", "Dockerfile") });
            Assert.False(dirLinkPreview.IsCustomDockerfile);
        }
        finally
        {
            if (Directory.Exists(outsideDir))
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    private static bool TryCreateFileSymlink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymlink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
