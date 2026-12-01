using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Capture;
using NightCodeForge.Showcase.Cli.Cli;
using NightCodeForge.Showcase.Cli.Models;
using NightCodeForge.Showcase.Cli.Snapshot;

namespace NightCodeForge.Showcase.Cli.Tests.E2E;

[Trait("Category", "E2E")]
[Collection("HangfireGlobalState")]
public class ShowcasePlaywrightCaptureE2ETests : IDisposable
{
    private readonly string _tempDir;

    public ShowcasePlaywrightCaptureE2ETests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-sc-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Capture_DefaultShotCatalog_ProducesHiDpiPngsAndReportWithZeroErrors()
    {
        var sourceDbPath = Path.Combine(_tempDir, "source.db");
        var bundleDir = Path.Combine(_tempDir, "bundle");
        var assetsDir = Path.Combine(_tempDir, "assets");

        await SeedPausedSourceDatabaseAsync(sourceDbPath);

        // 1. Run 'snapshot' via CLI entrypoint
        var snapOut = new StringWriter();
        var snapErr = new StringWriter();
        var snapExit = await Program.ExecuteAsync(
            ["snapshot", "--source-db", sourceDbPath, "--out-dir", bundleDir],
            snapOut,
            snapErr);
        Assert.Equal(ShowcaseCliConstants.ExitSuccess, snapExit);

        // 2. Run 'capture' via CLI entrypoint using the built-in 9-shot catalog
        var capOut = new StringWriter();
        var capErr = new StringWriter();
        var capExit = await Program.ExecuteAsync(
            ["capture", "--bundle", bundleDir, "--out", assetsDir, "--timeout", "45"],
            capOut,
            capErr);

        Assert.True(capExit == ShowcaseCliConstants.ExitSuccess,
            $"capture exited with {capExit}.\nSTDOUT:\n{capOut}\nSTDERR:\n{capErr}");
        Assert.Equal(string.Empty, capErr.ToString());

        var reportPath = Path.Combine(assetsDir, ShowcaseCliConstants.DefaultCaptureReportFileName);
        Assert.True(File.Exists(reportPath), "capture-report.json was not generated.");

        var report = JsonSerializer.Deserialize<ShowcaseCaptureReport>(
            await File.ReadAllTextAsync(reportPath),
            ShowcaseShotManifestLoader.SerializerOptions);
        Assert.NotNull(report);
        Assert.Equal(12, report.Shots.Count);

        var expectedDesktopFiles = new[]
        {
            "home-overview-desktop.png",
            "backlog-kanban-desktop.png",
            "backlog-dag.png",
            "review-room.png",
            "question-inbox-desktop.png",
            "task-inspector.png",
            "monitoring-live.png",
            "dev-queue.png",
            "ideation-chat.png"
        };

        foreach (var fileName in expectedDesktopFiles)
        {
            var fullPath = Path.Combine(assetsDir, fileName);
            Assert.True(File.Exists(fullPath), $"Expected desktop screenshot '{fileName}' missing.");
            Assert.True(new FileInfo(fullPath).Length > 1000, $"Desktop screenshot '{fileName}' appears empty.");
            var (w, h) = ImageDimensionReader.ReadDimensions(fullPath);
            Assert.Equal((3840, 2160), (w, h));
        }

        var expectedMobileFiles = new[]
        {
            "home-overview-mobile.png",
            "backlog-kanban-mobile.png",
            "question-inbox-mobile.png"
        };

        foreach (var fileName in expectedMobileFiles)
        {
            var fullPath = Path.Combine(assetsDir, fileName);
            Assert.True(File.Exists(fullPath), $"Expected mobile screenshot '{fileName}' missing.");
            Assert.True(new FileInfo(fullPath).Length > 1000, $"Mobile screenshot '{fileName}' appears empty.");
            var (w, h) = ImageDimensionReader.ReadDimensions(fullPath);
            Assert.Equal((780, 1688), (w, h));
        }
    }

    [Fact]
    public async Task Capture_CustomManifest_SupportsWebpExportAndSelectorCrop()
    {
        var sourceDbPath = Path.Combine(_tempDir, "source-webp.db");
        var bundleDir = Path.Combine(_tempDir, "bundle-webp");
        var assetsDir = Path.Combine(_tempDir, "assets-webp");
        var shotsPath = Path.Combine(_tempDir, "showcase-shots.json");

        await SeedPausedSourceDatabaseAsync(sourceDbPath);

        var snapOut = new StringWriter();
        var snapErr = new StringWriter();
        Assert.Equal(ShowcaseCliConstants.ExitSuccess, await Program.ExecuteAsync(
            ["snapshot", "--source-db", sourceDbPath, "--out-dir", bundleDir],
            snapOut,
            snapErr));

        await File.WriteAllTextAsync(shotsPath, """
        {
          "shots": [
            {
              "id": "hero-card",
              "route": "/",
              "output": "hero-card.webp",
              "viewports": ["desktop"],
              "capture": {
                "mode": "Selector",
                "selector": ".home-hero-banner",
                "paddingPx": 8,
                "waitForSelector": ".home-hero-banner",
                "quality": 90
              }
            }
          ]
        }
        """);

        var capOut = new StringWriter();
        var capErr = new StringWriter();
        var capExit = await Program.ExecuteAsync(
            ["capture", "--bundle", bundleDir, "--shots", shotsPath, "--out", assetsDir, "--timeout", "45"],
            capOut,
            capErr);

        Assert.True(capExit == ShowcaseCliConstants.ExitSuccess,
            $"WebP capture failed ({capExit}).\nSTDOUT:\n{capOut}\nSTDERR:\n{capErr}");

        var webpPath = Path.Combine(assetsDir, "hero-card.webp");
        Assert.True(File.Exists(webpPath));
        var header = await File.ReadAllBytesAsync(webpPath);
        Assert.True(header.Length > 100);
        Assert.Equal((byte)'R', header[0]);
        Assert.Equal((byte)'I', header[1]);
        Assert.Equal((byte)'F', header[2]);
        Assert.Equal((byte)'F', header[3]);
        Assert.Equal((byte)'W', header[8]);
        Assert.Equal((byte)'E', header[9]);
        Assert.Equal((byte)'B', header[10]);
        Assert.Equal((byte)'P', header[11]);

        var (w, h) = ImageDimensionReader.ReadDimensions(header);
        Assert.True(w > 200 && h > 50, $"Unexpected WebP selector crop dimensions {w}x{h}.");
    }

    [Fact]
    public async Task Capture_CustomManifest_SupportsJpegExportAndScrolledSelectorWebpCrop()
    {
        var sourceDbPath = Path.Combine(_tempDir, "source-jpg.db");
        var bundleDir = Path.Combine(_tempDir, "bundle-jpg");
        var assetsDir = Path.Combine(_tempDir, "assets-jpg");
        var shotsPath = Path.Combine(_tempDir, "showcase-shots-jpg.json");

        await SeedPausedSourceDatabaseAsync(sourceDbPath);

        var snapOut = new StringWriter();
        var snapErr = new StringWriter();
        Assert.Equal(ShowcaseCliConstants.ExitSuccess, await Program.ExecuteAsync(
            ["snapshot", "--source-db", sourceDbPath, "--out-dir", bundleDir],
            snapOut,
            snapErr));

        await File.WriteAllTextAsync(shotsPath, """
        {
          "shots": [
            {
              "id": "home-jpeg",
              "route": "/",
              "output": "home.jpg",
              "viewports": ["desktop"],
              "capture": {
                "mode": "Viewport",
                "waitForSelector": ".home-dashboard",
                "quality": 88
              }
            },
            {
              "id": "below-fold-webp",
              "route": "/",
              "output": "below-fold.webp",
              "viewports": ["mobile"],
              "capture": {
                "mode": "Selector",
                "selector": "#home-workspaces-section",
                "paddingPx": 8,
                "waitForSelector": "#home-workspaces-section",
                "quality": 90
              }
            }
          ]
        }
        """);

        var capOut = new StringWriter();
        var capErr = new StringWriter();
        var capExit = await Program.ExecuteAsync(
            ["capture", "--bundle", bundleDir, "--shots", shotsPath, "--out", assetsDir, "--timeout", "45"],
            capOut,
            capErr);

        Assert.True(capExit == ShowcaseCliConstants.ExitSuccess,
            $"JPEG/scrolled-WebP capture failed ({capExit}).\nSTDOUT:\n{capOut}\nSTDERR:\n{capErr}");

        var jpgPath = Path.Combine(assetsDir, "home.jpg");
        Assert.True(File.Exists(jpgPath));
        var (jw, jh) = ImageDimensionReader.ReadDimensions(jpgPath);
        Assert.Equal((3840, 2160), (jw, jh));

        var webpPath = Path.Combine(assetsDir, "below-fold.webp");
        Assert.True(File.Exists(webpPath));
        var (ww, wh) = ImageDimensionReader.ReadDimensions(webpPath);
        Assert.True(ww > 200 && wh > 50, $"Unexpected scrolled selector WebP dimensions {ww}x{wh}.");
    }

    private static async Task SeedPausedSourceDatabaseAsync(string sourceDbPath)
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={sourceDbPath};Pooling=False;")
            .Options;

        await using var db = new AppDbContext(dbOptions);
        await db.EnsureDatabaseCreatedAndWalAsync();
        db.SystemSettings.Add(new SystemSetting { Key = ShowcaseScrubber.OperationsPausedSettingKey, Value = "true" });

        var ws = new Workspace
        {
            Name = "NightCodeForge Showcase",
            Emoji = "🔥",
            ColorCode = "#6366f1",
            RepositoryPath = "/nonexistent/showcase-repo",
            DefaultBaseBranch = "main"
        };
        db.Workspaces.Add(ws);
        await db.SaveChangesAsync();

        db.Tasks.Add(new ForgeTask
        {
            WorkspaceId = ws.Id,
            Title = "Seeded Paused Task",
            Description = "Task seeded with pause flag to verify curation resets pause banners.",
            Status = TaskOverallStatus.Open,
            IsDeferredByPause = true,
            Priority = TaskPriority.High
        });
        await db.SaveChangesAsync();
    }
}
