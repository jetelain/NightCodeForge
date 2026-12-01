using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Showcase;
using NightCodeForge.Core.Workflow;
using Xunit;

namespace NightCodeForge.Core.Tests.Showcase;

public class ShowcaseOverlayLoaderTests : IDisposable
{
    private readonly string _tempDir;

    public ShowcaseOverlayLoaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ncf-overlay-tests-{Guid.NewGuid():N}");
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
    public void LoadIfExists_WhenFileMissingOrPathEmpty_ReturnsNull()
    {
        Assert.Null(ShowcaseOverlayLoader.LoadIfExists(null));
        Assert.Null(ShowcaseOverlayLoader.LoadIfExists("   "));
        Assert.Null(ShowcaseOverlayLoader.LoadIfExists(Path.Combine(_tempDir, "missing.json")));
    }

    [Fact]
    public void LoadIfExists_WithFullOverlayJson_ParsesAllSectionsAndForwardCompatiblePricingFields()
    {
        var path = Path.Combine(_tempDir, ShowcaseOptions.DefaultOverlayFileName);
        File.WriteAllText(path, """
        {
          "schemaVersion": 1,
          "activeTasks": [
            {
              "taskId": 42,
              "taskTitle": "Implement Showcase Mode",
              "currentStageId": "implementation",
              "priority": 1,
              "queueType": "llm-urgent",
              "startedAtOffsetSeconds": -180,
              "hardwareTarget": "RTX-4090-Node"
            }
          ],
          "worker": {
            "configuredWorkerCount": 4,
            "branchName": "feature/task-42",
            "harness": "Crucible",
            "model": "qwen3-coder:32b",
            "pendingQuestionCount": 2,
            "pendingReviewCount": 3,
            "hardwareTarget": "RTX-4090-Node"
          },
          "activeLlmCalls": [
            {
              "callId": "call-live-1",
              "model": "qwen3-coder:32b",
              "targetBackend": "Local",
              "startTime": "-12s",
              "durationMs": 12000,
              "promptTokens": 18400,
              "completionTokens": 640,
              "tokensPerSecond": 53.3,
              "promptPreview": "Implement TelemetryHydrator",
              "status": "running",
              "reasoningTokens": 210,
              "endpoint": "http://localhost:11434",
              "thinkingEffort": "high",
              "taskId": 42,
              "stageId": "implementation",
              "cost": 0.042,
              "cachedInputTokens": 12000
            }
          ],
          "recentLlmCalls": [
            {
              "callId": "call-done-1",
              "model": "gpt-4.1",
              "targetBackend": "Cloud",
              "startTime": "-5m",
              "durationMs": 3200,
              "promptTokens": 4000,
              "completionTokens": 300,
              "tokensPerSecond": 93.7,
              "promptPreview": "Review architecture",
              "completionPreview": "Looks solid",
              "status": "completed",
              "cost": 0.018,
              "cachedInputTokens": 2500
            }
          ],
          "activeShellCommands": [
            {
              "commandId": "cmd-live-1",
              "commandLine": "dotnet test",
              "workingDirectory": "/workspace",
              "startTime": "-8s",
              "durationMs": 8000,
              "status": "running",
              "outputPreview": "Running tests..."
            }
          ],
          "recentShellCommands": [
            {
              "commandId": "cmd-done-1",
              "commandLine": "dotnet build",
              "workingDirectory": "/workspace",
              "startTime": "-4m",
              "durationMs": 4200,
              "exitCode": 0,
              "status": "completed",
              "outputPreview": "Build succeeded."
            }
          ],
          "latestModelPreload": {
            "model": "qwen3-coder:32b",
            "selectedTarget": "RTX-4090-Node",
            "success": true,
            "numCtx": 65536,
            "keepAliveSeconds": 1800,
            "durationMs": 950,
            "reason": "JIT warmup",
            "timestamp": "-2m",
            "isActive": false
          },
          "gateway": {
            "providerType": "ollamaRouter",
            "isConnected": true,
            "baseUrl": "http://router.local:11434",
            "version": "1.5.0",
            "fleetTargets": [
              {
                "name": "rtx-4090-host",
                "url": "http://192.168.1.10:11434",
                "enabled": true,
                "liveness": "Online",
                "latencyMs": 4,
                "hardware": {
                  "hardwareHint": "RTX 4090",
                  "gpuVendor": "NVIDIA",
                  "devices": ["GPU 0"],
                  "maxVramMB": 24576,
                  "maxParallel": 2,
                  "speedFactor": 1.0
                },
                "execution": {
                  "inFlightRequests": 1,
                  "activeModel": "qwen3-coder:32b",
                  "contextAllocation": "64k"
                }
              }
            ],
            "residentModels": [
              {
                "name": "qwen3-coder:32b",
                "model": "qwen3-coder:32b",
                "size": 21474836480,
                "sizeVram": 21474836480,
                "expiresAt": "+30m",
                "digest": "sha256:abc"
              }
            ]
          },
          "devQueue": {
            "processingJobs": [
              {
                "jobId": "42",
                "queueName": "processing",
                "taskId": 42,
                "taskTitle": "Implement Showcase Mode",
                "stageId": "implementation",
                "startedAt": "-3m",
                "status": "Running",
                "priority": 1
              }
            ],
            "activeLocks": [
              {
                "workspaceId": 7,
                "taskId": 42,
                "lockType": "TaskExclusive",
                "acquiredAt": "-3m",
                "durationHeldSeconds": 180
              }
            ]
          }
        }
        """);

        var overlay = ShowcaseOverlayLoader.LoadIfExists(path);

        Assert.NotNull(overlay);
        Assert.Equal(1, overlay.SchemaVersion);
        Assert.Single(overlay.ActiveTasks!);
        Assert.Equal(42, overlay.ActiveTasks![0].TaskId);
        Assert.Equal(4, overlay.Worker!.ConfiguredWorkerCount);
        Assert.Single(overlay.ActiveLlmCalls!);
        Assert.Equal(LlmCallStatus.Running, overlay.ActiveLlmCalls![0].Status);
        Assert.Equal(0.042, overlay.ActiveLlmCalls![0].Cost);
        Assert.Equal(12000, overlay.ActiveLlmCalls![0].CachedInputTokens);
        Assert.Single(overlay.RecentLlmCalls!);
        Assert.Equal(0.018, overlay.RecentLlmCalls![0].Cost);
        Assert.Equal(2500, overlay.RecentLlmCalls![0].CachedInputTokens);
        Assert.Single(overlay.ActiveShellCommands!);
        Assert.Equal(ShellCommandStatus.Running, overlay.ActiveShellCommands![0].Status);
        Assert.Single(overlay.RecentShellCommands!);
        Assert.NotNull(overlay.LatestModelPreload);
        Assert.Equal(LlmProviderType.OllamaRouter, overlay.Gateway!.ProviderType);
        Assert.Single(overlay.Gateway.FleetTargets!);
        Assert.Single(overlay.Gateway.ResidentModels!);
        Assert.Single(overlay.DevQueue!.ProcessingJobs!);
        Assert.Single(overlay.DevQueue.ActiveLocks!);
    }

    [Fact]
    public void LoadIfExists_WithInvalidJsonOrUnsupportedSchemaVersion_ThrowsInvalidDataException()
    {
        var invalidJsonPath = Path.Combine(_tempDir, "bad.json");
        File.WriteAllText(invalidJsonPath, "{ not valid json");
        Assert.Throws<InvalidDataException>(() => ShowcaseOverlayLoader.LoadIfExists(invalidJsonPath));

        var badVersionPath = Path.Combine(_tempDir, "bad-version.json");
        File.WriteAllText(badVersionPath, """{ "schemaVersion": 99 }""");
        Assert.Throws<InvalidDataException>(() => ShowcaseOverlayLoader.LoadIfExists(badVersionPath));
    }
}
