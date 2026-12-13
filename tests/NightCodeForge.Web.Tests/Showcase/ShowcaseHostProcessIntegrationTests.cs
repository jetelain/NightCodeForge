using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Hangfire;
using Hangfire.Storage.SQLite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.BackgroundJobs;
using NightCodeForge.Infrastructure.Data;
using Xunit;

namespace NightCodeForge.Web.Tests.Showcase;

[Collection("HangfireGlobalState")]
public class ShowcaseHostProcessIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseHostProcessIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-showcase-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Directory.Delete(_tempDir, recursive: true);
                    break;
                }
                catch (IOException) when (i < 4)
                {
                    Thread.Sleep(150);
                }
            }
        }
    }

    [Fact]
    public async Task ShowcaseProcess_WithoutIsolatedDatabase_FailsFastAtStartup()
    {
        var webDllPath = typeof(NightCodeForge.Web.Components.App).Assembly.Location;
        var webDir = Path.GetDirectoryName(webDllPath)!;
        var liveDbInDllDir = Path.Combine(webDir, ShowcaseOptions.DefaultMainDbFileName);
        var existedBefore = File.Exists(liveDbInDllDir);
        var port = GetFreePort();

        var psi = new ProcessStartInfo("dotnet", $"\"{webDllPath}\" --showcase --urls http://127.0.0.1:{port}")
        {
            WorkingDirectory = _tempDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

        using var process = Process.Start(psi)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        string output;
        try
        {
            await process.WaitForExitAsync(cts.Token);
            output = (await stdoutTask) + "\n" + (await stderrTask);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("Showcase mode refused to start", output);
        if (!existedBefore)
        {
            Assert.False(File.Exists(liveDbInDllDir));
        }
    }

    [Fact]
    public async Task ShowcaseProcess_WithIsolatedBundle_BootsCleanlyPreservesRunningStateAndIsolatesArtifacts()
    {
        var bundleDir = Path.Combine(_tempDir, "bundle");
        var contentRootDir = Path.Combine(_tempDir, "content-root");
        Directory.CreateDirectory(bundleDir);
        Directory.CreateDirectory(Path.Combine(contentRootDir, "config"));

        // Poisoned live user config in contentRoot that must be ignored in showcase mode
        File.WriteAllText(Path.Combine(contentRootDir, "config", "config.json"), """
        {
          "ConnectionStrings": {
            "DefaultConnection": "Data Source=poisoned_live.db;"
          },
          "LlmProvider": {
            "Endpoint": "http://poisoned.invalid:9999"
          }
        }
        """);

        var mainDbPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultMainDbFileName);
        var hangfireDbPath = Path.Combine(bundleDir, ShowcaseOptions.DefaultHangfireDbFileName);

        int runningTaskId;
        int runningStageId;
        int runningConvId;

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={mainDbPath};Pooling=False;")
            .Options;
        await using (var db = new AppDbContext(dbOptions))
        {
            await db.EnsureDatabaseCreatedAndWalAsync();
            db.SystemSettings.Add(new SystemSetting { Key = "Operations.IsPaused", Value = "true" });

            var ws = new Workspace
            {
                Name = "Frozen Showcase Workspace",
                RepositoryPath = Path.Combine(_tempDir, "nonexistent-repo")
            };
            db.Workspaces.Add(ws);
            await db.SaveChangesAsync();

            var runningTask = new ForgeTask
            {
                WorkspaceId = ws.Id,
                Title = "Frozen Running Task",
                Status = TaskOverallStatus.Implemented,
                HasExecutionRun = true,
                CurrentStageId = "implementation",
                IsDeferredByPause = true
            };
            db.Tasks.Add(runningTask);
            await db.SaveChangesAsync();
            runningTaskId = runningTask.Id;

            var stage = new StageExecutionRecord
            {
                TaskId = runningTask.Id,
                StageId = "implementation",
                StageKind = nameof(WorkflowStageKind.Agentic),
                ModelName = "qwen3-coder:32b",
                Status = StageExecutionStatus.Running,
                StartedAt = DateTime.UtcNow.AddMinutes(-2)
            };
            var conv = new Conversation
            {
                WorkspaceId = ws.Id,
                TaskId = runningTask.Id,
                ConversationType = ConversationType.StageRun,
                StageId = "implementation",
                Status = StageExecutionStatus.Running,
                ModelName = "qwen3-coder:32b",
                StartedAt = DateTime.UtcNow.AddMinutes(-2)
            };
            db.StageExecutionRecords.Add(stage);
            db.Conversations.Add(conv);
            await db.SaveChangesAsync();
            runningStageId = stage.Id;
            runningConvId = conv.Id;
        }

        // Seed Hangfire storage with one enqueued job, then dispose so SQLite file handles are released
        using (var hgStorage = new SQLiteStorage(hangfireDbPath, HangfireConfigurationExtensions.CreateDefaultStorageOptions()))
        {
            var hgClient = new BackgroundJobClient(hgStorage);
            hgClient.Create<ITaskOrchestrator>(o => o.ProcessTaskAsync(runningTaskId, CancellationToken.None), new Hangfire.States.EnqueuedState(HangfireQueues.LlmImplementation));
        }
        SqliteConnection.ClearAllPools();

        File.WriteAllText(Path.Combine(bundleDir, ShowcaseOptions.DefaultOverlayFileName), $$"""
        {
          "schemaVersion": 1,
          "activeTasks": [
            {
              "taskId": {{runningTaskId}},
              "taskTitle": "Frozen Running Task",
              "currentStageId": "implementation",
              "priority": 1,
              "queueType": "llm-urgent",
              "startedAt": "-2m",
              "hardwareTarget": "Showcase GPU"
            }
          ],
          "gateway": {
            "providerType": "OllamaRouter",
            "isConnected": true,
            "baseUrl": "http://localhost:11434",
            "fleetTargets": [
              {
                "name": "showcase-node",
                "liveness": "Online",
                "latencyMs": 3
              }
            ]
          }
        }
        """);

        var webDllPath = typeof(NightCodeForge.Web.Components.App).Assembly.Location;
        var port = GetFreePort();
        var baseUrl = $"http://127.0.0.1:{port}";

        var psi = new ProcessStartInfo("dotnet", $"\"{webDllPath}\" --showcase --showcase-dir \"{bundleDir}\" --urls {baseUrl} --contentRoot \"{contentRootDir}\"")
        {
            WorkingDirectory = _tempDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";

        using var process = Process.Start(psi)!;
        var logs = new System.Text.StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (logs) logs.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (logs) logs.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            await WaitForHttpReadyAsync(http, baseUrl, process, logs);

            var homeResponse = await http.GetAsync(baseUrl);
            Assert.Equal(HttpStatusCode.OK, homeResponse.StatusCode);

            var monitoringResponse = await http.GetAsync($"{baseUrl}/monitoring");
            Assert.Equal(HttpStatusCode.OK, monitoringResponse.StatusCode);

            var devQueueResponse = await http.GetAsync($"{baseUrl}/dev-queue");
            Assert.Equal(HttpStatusCode.OK, devQueueResponse.StatusCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        // Verify artifact isolation: logs & lifecycle marker live in bundleDir/logs, NOT contentRootDir
        var bundleLogsDir = Path.Combine(bundleDir, ShowcaseOptions.DefaultLogsDirectoryName);
        Assert.True(Directory.Exists(bundleLogsDir));
        Assert.True(File.Exists(Path.Combine(bundleLogsDir, "instance-lifecycle.json")));
        Assert.False(Directory.Exists(Path.Combine(contentRootDir, "logs")));
        Assert.False(File.Exists(Path.Combine(contentRootDir, "config", "default-key.dat")));
        Assert.False(File.Exists(Path.Combine(contentRootDir, "poisoned_live.db")));

        // Verify Running DB records were preserved (never transitioned to Interrupted)
        await using (var dbVerify = new AppDbContext(dbOptions))
        {
            var stage = await dbVerify.StageExecutionRecords.AsNoTracking().SingleAsync(r => r.Id == runningStageId);
            var conv = await dbVerify.Conversations.AsNoTracking().SingleAsync(c => c.Id == runningConvId);
            Assert.Equal(StageExecutionStatus.Running, stage.Status);
            Assert.Equal(StageExecutionStatus.Running, conv.Status);
        }

        // Verify zero Hangfire servers were registered
        using (var hgVerifyStorage = new SQLiteStorage(hangfireDbPath, HangfireConfigurationExtensions.CreateDefaultStorageOptions()))
        {
            var servers = hgVerifyStorage.GetMonitoringApi().Servers();
            Assert.Empty(servers);
        }
        SqliteConnection.ClearAllPools();
    }

    private static async Task WaitForHttpReadyAsync(HttpClient http, string baseUrl, Process process, System.Text.StringBuilder logs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(90))
        {
            if (process.HasExited)
            {
                string logText;
                lock (logs) logText = logs.ToString();
                throw new InvalidOperationException($"Showcase host exited prematurely with code {process.ExitCode}.\nLogs:\n{logText}");
            }

            try
            {
                var response = await http.GetAsync(baseUrl);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Host still starting up
            }

            await Task.Delay(250);
        }

        string timeoutLogs;
        lock (logs) timeoutLogs = logs.ToString();
        throw new TimeoutException($"Timed out waiting for showcase host at {baseUrl}.\nLogs:\n{timeoutLogs}");
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
