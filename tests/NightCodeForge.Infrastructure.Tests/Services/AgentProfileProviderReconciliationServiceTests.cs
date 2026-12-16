using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Infrastructure.Data;
using NightCodeForge.Infrastructure.Inference;
using NightCodeForge.Infrastructure.Services;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Services;

public sealed class AgentProfileProviderReconciliationServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly SqliteDbContextFactory _dbContextFactory;

    public AgentProfileProviderReconciliationServiceTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        _dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var db = new AppDbContext(_dbOptions);
        db.Database.EnsureCreated();

        _dbContextFactory = new SqliteDbContextFactory(_dbOptions);
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    [Fact]
    public async Task ReconcileAsync_OnProviderSwitchToOpenAi_UpdatesGlobalAndWorkspaceCrucibleProfiles_PreservesTriageAutoAndSkipsAcp()
    {
        await using (var seedDb = new AppDbContext(_dbOptions))
        {
            await seedDb.EnsureDefaultGlobalAgentProfilesAsync(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OllamaRouter,
                DefaultModelId = "qwen3.8:27b",
                CoderModelId = "qwen3-coder:30b",
                ArchitectModelId = "deepseek-r1:32b"
            });

            seedDb.Workspaces.Add(new Workspace
            {
                Id = 7,
                Name = "ws-reconcile",
                RepositoryPath = "C:\\repos\\ws-reconcile"
            });

            var wsProfiles = AgentProfile.CreateStandardGlobalProfiles(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OllamaRouter,
                DefaultModelId = "qwen3.8:27b",
                CoderModelId = "qwen3-coder:30b",
                ArchitectModelId = "deepseek-r1:32b"
            }).ToList();
            foreach (var wsProfile in wsProfiles)
            {
                wsProfile.Id = $"ws-7:{wsProfile.Id}";
                wsProfile.WorkspaceId = 7;
            }

            // Explicitly set one non-crucible ACP profile that must NEVER be overwritten
            wsProfiles.Add(new AgentProfile
            {
                Id = "acp-implementer",
                WorkspaceId = 7,
                Name = "ACP Implementer",
                HarnessId = "acp",
                ModelName = "qwen3-coder:30b",
                RoutingTarget = OllamaRoutingTarget.Local,
                DifficultyOverrides = new Dictionary<TaskDifficulty, DifficultyStageOverride>
                {
                    [TaskDifficulty.Difficult] = new()
                    {
                        HarnessId = "acp",
                        ModelName = "custom-acp-model",
                        RoutingTarget = OllamaRoutingTarget.Local
                    }
                }
            });

            seedDb.AgentProfiles.AddRange(wsProfiles);
            await seedDb.SaveChangesAsync();
        }

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("openai/gpt-4o", "GPT-4o", 128000),
            new AvailableModelInfo("anthropic/claude-sonnet-4", "Claude Sonnet 4", 200000),
            new AvailableModelInfo("openai/o3", "o3", 200000)
        ]);

        var service = new AgentProfileProviderReconciliationService(
            _dbContextFactory,
            cache,
            NullLogger<AgentProfileProviderReconciliationService>.Instance);

        var openAiOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o",
            CoderModelId = "anthropic/claude-sonnet-4",
            ArchitectModelId = "openai/o3",
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://openrouter.ai/api/v1"
            }
        };

        var result = await service.ReconcileAsync(new AgentProfileReconciliationRequest(
            TargetOptions: openAiOptions,
            Mode: AgentProfileReconciliationMode.Startup));

        Assert.True(result.ProfilesUpdatedCount >= 10);
        Assert.DoesNotContain("acp-implementer", result.UpdatedProfileIds);

        await using var verifyDb = new AppDbContext(_dbOptions);
        var globalDev = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
        var globalReview = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.TaskReview);
        var globalTriage = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Triage);
        var wsDev = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == 7 && p.Id == $"ws-7:{StandardStageIds.Implementation}");
        var wsAcp = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == 7 && p.Id == "acp-implementer");

        Assert.Equal("anthropic/claude-sonnet-4", globalDev.ModelName);
        Assert.Equal(OllamaRoutingTarget.Auto, globalDev.RoutingTarget);
        Assert.Equal("openai/o3", globalReview.ModelName);
        Assert.Equal("openai/o3", globalReview.DifficultyOverrides![TaskDifficulty.Expert].ModelName);
        Assert.Equal(OllamaRoutingTarget.Auto, globalReview.DifficultyOverrides![TaskDifficulty.Expert].RoutingTarget);

        Assert.Equal("openai/o3", globalTriage.ModelName);
        Assert.Equal(OllamaRoutingTarget.Auto, globalTriage.RoutingTarget);

        Assert.Equal("anthropic/claude-sonnet-4", wsDev.ModelName);
        Assert.Equal(OllamaRoutingTarget.Auto, wsDev.RoutingTarget);

        // Non-crucible ACP profile untouched
        Assert.Equal("qwen3-coder:30b", wsAcp.ModelName);
        Assert.Equal(OllamaRoutingTarget.Local, wsAcp.RoutingTarget);
        Assert.Equal("custom-acp-model", wsAcp.DifficultyOverrides![TaskDifficulty.Difficult].ModelName);

        var lastProviderSetting = await verifyDb.SystemSettings.SingleAsync(
            s => s.Key == AgentProfileProviderReconciliationService.LastReconciledProviderTypeSettingKey);
        Assert.Equal(nameof(LlmProviderType.OpenAiCompatible), lastProviderSetting.Value);
    }

    [Fact]
    public async Task ReconcileAsync_SyncRecommendedModelsAndGatewaySave_UpdatesDefaultsWhilePreservingValidCustomizations()
    {
        await using (var seedDb = new AppDbContext(_dbOptions))
        {
            await seedDb.EnsureDefaultGlobalAgentProfilesAsync(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OllamaRouter,
                DefaultModelId = "qwen3.8:27b",
                CoderModelId = "qwen3-coder:30b",
                ArchitectModelId = "deepseek-r1:32b"
            });

            // Custom profile overriding Implementation to an allowed custom OpenAI model
            seedDb.AgentProfiles.Add(new AgentProfile
            {
                Id = "custom-reviewer",
                WorkspaceId = null,
                Name = "Custom Reviewer",
                HarnessId = "crucible",
                ModelName = "openai/gpt-4.1",
                RoutingTarget = OllamaRoutingTarget.Auto
            });
            await seedDb.SaveChangesAsync();
        }

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("openai/gpt-4o", "GPT-4o"),
            new AvailableModelInfo("openai/gpt-4.1", "GPT-4.1"),
            new AvailableModelInfo("anthropic/claude-sonnet-4", "Claude Sonnet 4")
        ]);

        var service = new AgentProfileProviderReconciliationService(
            _dbContextFactory,
            cache,
            NullLogger<AgentProfileProviderReconciliationService>.Instance);

        var prevOllama = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OllamaRouter,
            DefaultModelId = "qwen3.8:27b",
            CoderModelId = "qwen3-coder:30b",
            ArchitectModelId = "deepseek-r1:32b"
        };
        var syncedRouter = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OllamaRouter,
            DefaultModelId = "qwen3.8:35b",
            CoderModelId = "qwen3-coder:48b",
            ArchitectModelId = "deepseek-r1:70b"
        };

        await service.ReconcileAsync(new AgentProfileReconciliationRequest(
            TargetOptions: syncedRouter,
            Mode: AgentProfileReconciliationMode.SyncRecommendedModels,
            PreviousOptions: prevOllama));

        await using (var db = new AppDbContext(_dbOptions))
        {
            var dev = await db.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
            var triage = await db.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Triage);
            Assert.Equal("qwen3-coder:48b", dev.ModelName);
            Assert.Equal("deepseek-r1:70b", triage.ModelName);
        }

        // Now switch to OpenAI-compatible with openai/gpt-4.1 already valid in custom profile
        var openAiTarget = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o",
            CoderModelId = "anthropic/claude-sonnet-4",
            ArchitectModelId = "openai/gpt-4o"
        };
        await service.ReconcileAsync(new AgentProfileReconciliationRequest(
            TargetOptions: openAiTarget,
            Mode: AgentProfileReconciliationMode.GatewaySave,
            PreviousOptions: syncedRouter));

        // Simulate user customizing custom-reviewer to a valid allowlisted OpenAI model
        await using (var customDb = new AppDbContext(_dbOptions))
        {
            var customProfile = await customDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == "custom-reviewer");
            customProfile.ModelName = "openai/gpt-4.1";
            await customDb.SaveChangesAsync();
        }

        // Subsequent GatewaySave changing DefaultModelId preserves valid customized "openai/gpt-4.1" while updating default-tracking profiles
        var updatedOpenAiTarget = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "anthropic/claude-sonnet-4",
            CoderModelId = "anthropic/claude-sonnet-4",
            ArchitectModelId = "anthropic/claude-sonnet-4"
        };
        await service.ReconcileAsync(new AgentProfileReconciliationRequest(
            TargetOptions: updatedOpenAiTarget,
            Mode: AgentProfileReconciliationMode.GatewaySave,
            PreviousOptions: openAiTarget));

        await using (var verifyDb = new AppDbContext(_dbOptions))
        {
            var custom = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == "custom-reviewer");
            var triage = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Triage);
            Assert.Equal("openai/gpt-4.1", custom.ModelName);
            Assert.Equal("anthropic/claude-sonnet-4", triage.ModelName);
        }
    }

    [Fact]
    public async Task ReconcileAsync_OpenAiEndpointSwitch_IgnoresStaleAllowlistCacheFromPreviousEndpoint()
    {
        await using (var seedDb = new AppDbContext(_dbOptions))
        {
            await seedDb.EnsureDefaultGlobalAgentProfilesAsync(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OpenAiCompatible,
                DefaultModelId = "old-endpoint-only-model",
                CoderModelId = "old-endpoint-only-model",
                ArchitectModelId = "old-endpoint-only-model"
            });

            // Customized Implementation profile using a model valid on both endpoints
            var impl = await seedDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);
            impl.ModelName = "shared-model";
            await seedDb.SaveChangesAsync();
        }

        // Stale cache still contains models from the previous OpenAI endpoint
        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("old-endpoint-only-model", "Old Endpoint Only"),
            new AvailableModelInfo("shared-model", "Shared Model")
        ]);

        var service = new AgentProfileProviderReconciliationService(
            _dbContextFactory,
            cache,
            NullLogger<AgentProfileProviderReconciliationService>.Instance);

        var previousOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "old-endpoint-only-model",
            CoderModelId = "old-endpoint-only-model",
            ArchitectModelId = "old-endpoint-only-model",
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };

        var newOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "new-endpoint-model",
            CoderModelId = "new-endpoint-model",
            ArchitectModelId = "new-endpoint-model",
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "http://192.168.1.50:1234/v1" }
        };

        var knownNewModels = new List<AvailableModelInfo>
        {
            new("new-endpoint-model", "New Endpoint Model"),
            new("shared-model", "Shared Model")
        };

        await service.ReconcileAsync(new AgentProfileReconciliationRequest(
            TargetOptions: newOptions,
            Mode: AgentProfileReconciliationMode.GatewaySave,
            PreviousOptions: previousOptions,
            KnownAvailableModels: knownNewModels));

        await using var verifyDb = new AppDbContext(_dbOptions);
        var triage = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Triage);
        var dev = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.Implementation);

        // Old-endpoint-only model must be reconciled away even though it was still in _allowlistCache
        Assert.Equal("new-endpoint-model", triage.ModelName);
        // Model valid on the new endpoint is preserved
        Assert.Equal("shared-model", dev.ModelName);
    }

    [Fact]
    public async Task ReconcileAsync_OllamaToOpenAiSwitch_WhenExpertModelIdStillHasOllamaModel_FallsBackToArchitectModel()
    {
        await using (var seedDb = new AppDbContext(_dbOptions))
        {
            await seedDb.EnsureDefaultGlobalAgentProfilesAsync(new LlmProviderOptions
            {
                ProviderType = LlmProviderType.OllamaRouter,
                DefaultModelId = "qwen3.8:27b",
                CoderModelId = "qwen3-coder:30b",
                ArchitectModelId = "deepseek-r1:32b",
                ExpertModelId = "qwen3:32b"
            });
        }

        var cache = new OpenAiModelAllowlistCache();
        cache.SetDiscoveredModels([
            new AvailableModelInfo("openai/gpt-4o", "GPT-4o"),
            new AvailableModelInfo("openai/o3", "o3")
        ]);

        var service = new AgentProfileProviderReconciliationService(
            _dbContextFactory,
            cache,
            NullLogger<AgentProfileProviderReconciliationService>.Instance);

        var previousOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OllamaRouter,
            DefaultModelId = "qwen3.8:27b",
            CoderModelId = "qwen3-coder:30b",
            ArchitectModelId = "deepseek-r1:32b",
            ExpertModelId = "qwen3:32b"
        };

        // ExpertModelId still carries leftover Ollama model from configuration
        var targetOptions = new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "openai/gpt-4o",
            CoderModelId = "openai/gpt-4o",
            ArchitectModelId = "openai/o3",
            ExpertModelId = "qwen3:32b",
            OpenAiCompatible = new OpenAiCompatibleOptions { Endpoint = "https://openrouter.ai/api/v1" }
        };

        await service.ReconcileAsync(new AgentProfileReconciliationRequest(
            TargetOptions: targetOptions,
            Mode: AgentProfileReconciliationMode.GatewaySave,
            PreviousOptions: previousOptions));

        await using var verifyDb = new AppDbContext(_dbOptions);
        var review = await verifyDb.AgentProfiles.SingleAsync(p => p.WorkspaceId == null && p.Id == StandardStageIds.TaskReview);
        Assert.Equal("openai/o3", review.ModelName);
        Assert.Equal("openai/o3", review.DifficultyOverrides![TaskDifficulty.Expert].ModelName);
    }

    private sealed class SqliteDbContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
