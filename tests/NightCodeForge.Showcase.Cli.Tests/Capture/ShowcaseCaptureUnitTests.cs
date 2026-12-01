using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Showcase.Cli.Capture;
using NightCodeForge.Showcase.Cli.Exceptions;
using NightCodeForge.Showcase.Cli.Hosting;
using NightCodeForge.Showcase.Cli.Models;

namespace NightCodeForge.Showcase.Cli.Tests.Capture;

public class ShowcaseCaptureUnitTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseCaptureUnitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-sc-capunit-{Guid.NewGuid():N}");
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
    public async Task BundleTokenResolver_SubstitutesAllTokensAndFailsFastOnMissingToken()
    {
        var bundleDir = Path.Combine(_tempDir, "bundle");
        Directory.CreateDirectory(bundleDir);
        var dbPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultMainDbFileName);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False;")
            .Options;

        int wsId, readyId, runningId, closedId, waitingId, failedId;
        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var ws = new Workspace { Name = "Token Ws", RepositoryPath = "/repo/token" };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();
            wsId = ws.Id;

            var ready = new ForgeTask { WorkspaceId = wsId, Title = "Ready", Status = TaskOverallStatus.Ready, HasExecutionRun = true };
            var running = new ForgeTask { WorkspaceId = wsId, Title = "Running", Status = TaskOverallStatus.Implemented, HasExecutionRun = true };
            var closed = new ForgeTask { WorkspaceId = wsId, Title = "Closed", Status = TaskOverallStatus.Closed, HasExecutionRun = true };
            var waiting = new ForgeTask { WorkspaceId = wsId, Title = "Waiting", Status = TaskOverallStatus.Reviewed, IsWaitingForHuman = true };
            var failed = new ForgeTask { WorkspaceId = wsId, Title = "Failed", Status = TaskOverallStatus.Failed, HasExecutionRun = true };
            db.Tasks.AddRange(ready, running, closed, waiting, failed);
            await db.SaveChangesAsync();

            readyId = ready.Id;
            runningId = running.Id;
            closedId = closed.Id;
            waitingId = waiting.Id;
            failedId = failed.Id;

            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = runningId,
                StageId = StandardStageIds.Implementation,
                StageKind = nameof(WorkflowStageKind.Agentic),
                AgentProfileId = "a",
                HarnessId = StandardHarnessIds.Crucible,
                ModelName = "m",
                Status = StageExecutionStatus.Running
            });
            db.Questions.Add(new Question
            {
                TaskId = waitingId,
                StageId = StandardStageIds.TaskReview,
                Prompt = "Choose?",
                Status = QuestionStatus.Pending
            });
            await db.SaveChangesAsync();
        }

        var tokens = await ShowcaseBundleTokenResolver.ResolveFromBundleAsync(bundleDir);
        Assert.Equal(wsId, tokens.WorkspaceId);
        Assert.Equal(readyId, tokens.ReadyTaskId);
        Assert.Equal(runningId, tokens.RunningTaskId);
        Assert.Equal(closedId, tokens.ClosedTaskId);
        Assert.Equal(waitingId, tokens.WaitingTaskId);
        Assert.Equal(failedId, tokens.FailedTaskId);

        Assert.Equal($"/w/{wsId}/review/{readyId}", ShowcaseBundleTokenResolver.SubstituteRoute("/w/{workspaceId}/review/{readyTaskId}", tokens));
        Assert.Throws<ShowcaseCliException>(() => ShowcaseBundleTokenResolver.SubstituteRoute("/w/{unknownToken}", tokens));
    }

    [Fact]
    public async Task BundleTokenResolver_MultiWorkspace_PicksCuratedPrimaryAndScopesTasksStrictly()
    {
        var bundleDir = Path.Combine(_tempDir, "bundle-multi");
        Directory.CreateDirectory(bundleDir);
        var dbPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultMainDbFileName);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False;")
            .Options;

        int curatedWsId;
        int curatedRunningId;
        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            var primaryWs = new Workspace { Name = "Curated Primary", RepositoryPath = "/repo/p" };
            var secondaryWs = new Workspace { Name = "Secondary Overflow", RepositoryPath = "/repo/s" };
            db.Workspaces.AddRange(primaryWs, secondaryWs);
            await db.SaveChangesAsync();
            curatedWsId = primaryWs.Id;

            var runningPrimary = new ForgeTask { WorkspaceId = primaryWs.Id, Title = "Running Primary", Status = TaskOverallStatus.Implemented, HasExecutionRun = true };
            var readyPrimary = new ForgeTask { WorkspaceId = primaryWs.Id, Title = "Ready Primary", Status = TaskOverallStatus.Ready, HasExecutionRun = true };
            db.Tasks.AddRange(runningPrimary, readyPrimary);

            // Secondary workspace has more raw tasks (all Closed) and a Failed task,
            // which must NOT be paired with primaryWs.Id!
            for (int i = 0; i < 6; i++)
            {
                db.Tasks.Add(new ForgeTask { WorkspaceId = secondaryWs.Id, Title = $"Closed {i}", Status = TaskOverallStatus.Closed, HasExecutionRun = true });
            }
            db.Tasks.Add(new ForgeTask { WorkspaceId = secondaryWs.Id, Title = "Secondary Failed", Status = TaskOverallStatus.Failed, HasExecutionRun = true });
            await db.SaveChangesAsync();
            curatedRunningId = runningPrimary.Id;

            db.StageExecutionRecords.Add(new StageExecutionRecord
            {
                TaskId = runningPrimary.Id,
                StageId = StandardStageIds.Implementation,
                StageKind = nameof(WorkflowStageKind.Agentic),
                Status = StageExecutionStatus.Running
            });
            db.Conversations.Add(new Conversation
            {
                WorkspaceId = primaryWs.Id,
                ConversationType = ConversationType.Ideation,
                Status = StageExecutionStatus.Running
            });
            await db.SaveChangesAsync();
        }

        var tokens = await ShowcaseBundleTokenResolver.ResolveFromBundleAsync(bundleDir);
        Assert.Equal(curatedWsId, tokens.WorkspaceId);
        Assert.Equal(curatedRunningId, tokens.RunningTaskId);
        Assert.Null(tokens.FailedTaskId);
    }

    [Fact]
    public void ImageDimensionReader_ReadsPngWebpAndJpegHeaders_AndRejectsMalformed()
    {
        // Valid PNG (full 8-byte signature)
        var pngPath = Path.Combine(_tempDir, "test.png");
        var pngBytes = new byte[24];
        pngBytes[0] = 0x89; pngBytes[1] = 0x50; pngBytes[2] = 0x4E; pngBytes[3] = 0x47;
        pngBytes[4] = 0x0D; pngBytes[5] = 0x0A; pngBytes[6] = 0x1A; pngBytes[7] = 0x0A;
        pngBytes[12] = (byte)'I'; pngBytes[13] = (byte)'H'; pngBytes[14] = (byte)'D'; pngBytes[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(pngBytes.AsSpan(16, 4), 2880);
        BinaryPrimitives.WriteInt32BigEndian(pngBytes.AsSpan(20, 4), 1800);
        File.WriteAllBytes(pngPath, pngBytes);

        var (pw, ph) = ImageDimensionReader.ReadDimensions(pngPath);
        Assert.Equal((2880, 1800), (pw, ph));

        // Corrupt PNG bytes 4..7 rejected
        var badPng = (byte[])pngBytes.Clone();
        badPng[4] = 0x00;
        Assert.Throws<InvalidDataException>(() => ImageDimensionReader.ReadDimensions(badPng));

        // Zero-dimension PNG rejected
        var zeroPng = (byte[])pngBytes.Clone();
        BinaryPrimitives.WriteInt32BigEndian(zeroPng.AsSpan(16, 4), 0);
        Assert.Throws<InvalidDataException>(() => ImageDimensionReader.ReadDimensions(zeroPng));

        // WebP VP8X
        var webpBytes = new byte[30];
        webpBytes[0] = (byte)'R'; webpBytes[1] = (byte)'I'; webpBytes[2] = (byte)'F'; webpBytes[3] = (byte)'F';
        webpBytes[8] = (byte)'W'; webpBytes[9] = (byte)'E'; webpBytes[10] = (byte)'B'; webpBytes[11] = (byte)'P';
        webpBytes[12] = (byte)'V'; webpBytes[13] = (byte)'P'; webpBytes[14] = (byte)'8'; webpBytes[15] = (byte)'X';
        webpBytes[24] = 0x9F; webpBytes[25] = 0x05; webpBytes[26] = 0x00;
        webpBytes[27] = 0x83; webpBytes[28] = 0x03; webpBytes[29] = 0x00;
        Assert.Equal((1440, 900), ImageDimensionReader.ReadDimensions(webpBytes));

        // WebP VP8L minimal 25 bytes (1920x1080 -> 1919 | (1079 << 14))
        var vp8lBytes = new byte[25];
        vp8lBytes[0] = (byte)'R'; vp8lBytes[1] = (byte)'I'; vp8lBytes[2] = (byte)'F'; vp8lBytes[3] = (byte)'F';
        vp8lBytes[8] = (byte)'W'; vp8lBytes[9] = (byte)'E'; vp8lBytes[10] = (byte)'B'; vp8lBytes[11] = (byte)'P';
        vp8lBytes[12] = (byte)'V'; vp8lBytes[13] = (byte)'P'; vp8lBytes[14] = (byte)'8'; vp8lBytes[15] = (byte)'L';
        vp8lBytes[20] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(vp8lBytes.AsSpan(21, 4), 1919u | (1079u << 14));
        Assert.Equal((1920, 1080), ImageDimensionReader.ReadDimensions(vp8lBytes));

        // WebP VP8L missing 0x2F signature rejected
        var badVp8l = (byte[])vp8lBytes.Clone();
        badVp8l[20] = 0x00;
        Assert.Throws<InvalidDataException>(() => ImageDimensionReader.ReadDimensions(badVp8l));

        // WebP VP8 lossy
        var vp8Bytes = new byte[30];
        vp8Bytes[0] = (byte)'R'; vp8Bytes[1] = (byte)'I'; vp8Bytes[2] = (byte)'F'; vp8Bytes[3] = (byte)'F';
        vp8Bytes[8] = (byte)'W'; vp8Bytes[9] = (byte)'E'; vp8Bytes[10] = (byte)'B'; vp8Bytes[11] = (byte)'P';
        vp8Bytes[12] = (byte)'V'; vp8Bytes[13] = (byte)'P'; vp8Bytes[14] = (byte)'8'; vp8Bytes[15] = (byte)' ';
        vp8Bytes[23] = 0x9D; vp8Bytes[24] = 0x01; vp8Bytes[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(vp8Bytes.AsSpan(26, 2), 800);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8Bytes.AsSpan(28, 2), 600);
        Assert.Equal((800, 600), ImageDimensionReader.ReadDimensions(vp8Bytes));

        // JPEG with APP0 + SOF2 (progressive)
        var jpegPath = Path.Combine(_tempDir, "test.jpg");
        var jpegBytes = new byte[]
        {
            0xFF, 0xD8,                         // SOI
            0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, // APP0 (length 4)
            0xFF, 0xC2, 0x00, 0x0B, 0x08,       // SOF2 (length 11, 8-bit)
            0x04, 0x38,                         // height = 1080
            0x07, 0x80,                         // width = 1920
            0x03, 0x01, 0x11, 0x00              // components
        };
        File.WriteAllBytes(jpegPath, jpegBytes);
        Assert.Equal((1920, 1080), ImageDimensionReader.ReadDimensions(jpegPath));
        Assert.Equal((1920, 1080), ImageDimensionReader.ReadDimensions(jpegBytes));
    }

    [Fact]
    public void ShotManifestLoader_SupportsStringAndInlineViewports_AndRejectsNullOrInvalidFields()
    {
        var manifestPath = Path.Combine(_tempDir, "shots.json");
        File.WriteAllText(manifestPath, """
        {
          "shots": [
            {
              "id": "custom",
              "route": "/",
              "output": "custom-{viewport}.webp",
              "viewports": [
                "desktop",
                { "name": "wide", "width": 1600, "height": 900, "deviceScaleFactor": 2 }
              ],
              "capture": { "mode": "Selector", "selector": ".home-dashboard", "paddingPx": 12 }
            }
          ]
        }
        """);

        var manifest = ShowcaseShotManifestLoader.Load(manifestPath);
        Assert.Single(manifest.Shots);
        Assert.Equal(2, manifest.Shots[0].Viewports.Count);
        Assert.Equal("desktop", manifest.Shots[0].Viewports[0].Name);
        Assert.Equal("wide", manifest.Shots[0].Viewports[1].Name);
        Assert.Equal(1600, manifest.Shots[0].Viewports[1].Inline!.Width);
        Assert.Equal(ShowcaseCaptureMode.Selector, manifest.Shots[0].Capture.Mode);
        Assert.Equal(12, manifest.Shots[0].Capture.PaddingPx);

        // Explicit null fields & invalid named viewport profiles fail cleanly with ShowcaseCliException
        var badCases = new[]
        {
            """{ "shots": null }""",
            """{ "shots": [{ "id": "s1", "route": "/", "capture": null }] }""",
            """{ "shots": [{ "id": "s1", "route": "/", "viewports": null }] }""",
            """{ "viewports": { "bad": { "width": 0, "height": 900, "deviceScaleFactor": 2 } }, "shots": [{ "id": "s1", "route": "/" }] }""",
            """{ "shots": [{ "id": "s1", "route": "/", "capture": { "quality": 200 } }] }"""
        };

        foreach (var badJson in badCases)
        {
            var badPath = Path.Combine(_tempDir, $"bad-{Guid.NewGuid():N}.json");
            File.WriteAllText(badPath, badJson);
            Assert.Throws<ShowcaseCliException>(() => ShowcaseShotManifestLoader.Load(badPath));
        }
    }

    [Fact]
    public void PlaywrightCaptureRunner_ResolveAndValidateOutputPath_BlocksTraversalAndNormalizesExtension()
    {
        var outDir = Path.Combine(_tempDir, "assets");
        Directory.CreateDirectory(outDir);

        var traversalShot = new ShowcaseShotDefinition { Id = "evil", Route = "/", Output = "../../outside.png" };
        Assert.Throws<ShowcaseCliException>(() =>
            PlaywrightCaptureRunner.ResolveAndValidateOutputPath(outDir, traversalShot, "desktop", hasMultipleViewports: false));

        var rootedShot = new ShowcaseShotDefinition { Id = "evil2", Route = "/", Output = Path.Combine(_tempDir, "root.png") };
        Assert.Throws<ShowcaseCliException>(() =>
            PlaywrightCaptureRunner.ResolveAndValidateOutputPath(outDir, rootedShot, "desktop", hasMultipleViewports: false));

        var badIdShot = new ShowcaseShotDefinition { Id = "../bad", Route = "/" };
        Assert.Throws<ShowcaseCliException>(() =>
            PlaywrightCaptureRunner.ResolveAndValidateOutputPath(outDir, badIdShot, "desktop", hasMultipleViewports: false));

        var extensionlessShot = new ShowcaseShotDefinition { Id = "ok", Route = "/", Output = "snap" };
        var (rel, _) = PlaywrightCaptureRunner.ResolveAndValidateOutputPath(outDir, extensionlessShot, "desktop", hasMultipleViewports: false);
        Assert.Equal("snap.png", rel);
    }

    [Fact]
    public void WebHostLocatorAndRecipeLoader_ValidateCsprojFilenameAndRecipeBounds()
    {
        var wrongProj = Path.Combine(_tempDir, "Other.csproj");
        File.WriteAllText(wrongProj, "<Project />");
        Assert.Throws<ShowcaseCliException>(() => ShowcaseWebHostLocator.Resolve(null, wrongProj));

        var badRecipePath = Path.Combine(_tempDir, "bad-recipe.json");
        File.WriteAllText(badRecipePath, """{ "workspaceSelection": { "maxWorkspaces": 0 } }""");
        Assert.Throws<ShowcaseCliException>(() => ShowcaseRecipeLoader.Load(badRecipePath));

        var badRegexRecipePath = Path.Combine(_tempDir, "bad-regex.json");
        File.WriteAllText(badRegexRecipePath, """{ "anonymization": { "stringReplacements": [{ "pattern": "[unclosed", "replacement": "x", "isRegex": true }] } }""");
        Assert.Throws<ShowcaseCliException>(() => ShowcaseRecipeLoader.Load(badRegexRecipePath));
    }

    [Fact]
    public void DefaultShotCatalog_IncludesAllNineRequiredWebsiteShots()
    {
        var catalog = DefaultShowcaseShotCatalog.CreateDefaultManifest();
        var ids = catalog.Shots.Select(s => s.Id).ToList();

        Assert.Equal(9, ids.Count);
        Assert.Contains("home-overview", ids);
        Assert.Contains("backlog-kanban", ids);
        Assert.Contains("backlog-dag", ids);
        Assert.Contains("review-room", ids);
        Assert.Contains("question-inbox", ids);
        Assert.Contains("task-inspector", ids);
        Assert.Contains("monitoring-live", ids);
        Assert.Contains("dev-queue", ids);
        Assert.Contains("ideation-chat", ids);
    }
}
