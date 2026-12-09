using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Exceptions;
using NightCodeForge.Core.Interfaces;
using NightCodeForge.Core.Security;
using NightCodeForge.Core.Workflow;
using NightCodeForge.Core.Workflow.Configuration;
using NightCodeForge.Infrastructure.Data;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Data;

public class SecuritySettingsServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _serviceProvider;

    public SecuritySettingsServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opt => opt.UseSqlite(_connection));
        _serviceProvider = services.BuildServiceProvider();

        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        _connection.Dispose();
    }

    private SecuritySettingsService CreateService() =>
        new(_serviceProvider.GetRequiredService<IServiceScopeFactory>(), NullLogger<SecuritySettingsService>.Instance);

    [Fact]
    public async Task GlobalAndWorkspaceOverrides_PersistAndReloadFromSystemSettings()
    {
        var service1 = CreateService();
        Assert.False(service1.HasWorkspaceOverride(7));

        await service1.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                Enabled = true,
                FailSeverity = SecurityFindingSeverity.Medium,
                IgnoreRules = ["DS100001"],
                TimeoutSeconds = 210
            }
        });

        await service1.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                Enabled = false,
                FailSeverity = SecurityFindingSeverity.Critical,
                IgnoreRules = ["DS200002"],
                AllowMissingTool = true,
                TimeoutSeconds = 90
            }
        }, workspaceId: 7);

        Assert.True(service1.HasWorkspaceOverride(7));
        Assert.False(service1.HasWorkspaceOverride(8));

        // Reload in a fresh service instance to verify SQLite persistence
        var service2 = CreateService();
        await service2.LoadSettingsAsync();

        var global = service2.GetSettings();
        Assert.True(global.Sast.Enabled);
        Assert.Equal(SecurityFindingSeverity.Medium, global.Sast.FailSeverity);
        Assert.Equal(["DS100001"], global.Sast.IgnoreRules);
        Assert.Equal(210, global.Sast.TimeoutSeconds);

        var ws7 = service2.GetSettings(7);
        Assert.False(ws7.Sast.Enabled);
        Assert.Equal(SecurityFindingSeverity.Critical, ws7.Sast.FailSeverity);
        Assert.Equal(["DS200002"], ws7.Sast.IgnoreRules);
        Assert.True(ws7.Sast.AllowMissingTool);
        Assert.Equal(90, ws7.Sast.TimeoutSeconds);

        // Unoverridden workspace inherits global
        var ws8 = service2.GetSettings(8);
        Assert.True(ws8.Sast.Enabled);
        Assert.Equal(SecurityFindingSeverity.Medium, ws8.Sast.FailSeverity);
    }

    [Fact]
    public async Task AddSastIgnoredRuleAsync_And_ResetToDefaultsAsync_BehaveCorrectly()
    {
        var service = CreateService();
        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.Low }
        });

        await service.AddSastIgnoredRuleAsync("DS126858", workspaceId: 3);
        await service.AddSastIgnoredRuleAsync("ds126858", workspaceId: 3); // duplicate case-insensitive

        Assert.True(service.HasWorkspaceOverride(3));
        var ws3 = service.GetSettings(3);
        Assert.Single(ws3.Sast.IgnoreRules);
        Assert.Equal("DS126858", ws3.Sast.IgnoreRules[0]);

        // Reset workspace 3: deletes override row and restores inheritance from global
        await service.ResetToDefaultsAsync(workspaceId: 3);
        Assert.False(service.HasWorkspaceOverride(3));
        Assert.Equal(SecurityFindingSeverity.Low, service.GetSettings(3).Sast.FailSeverity);
        Assert.Empty(service.GetSettings(3).Sast.IgnoreRules);

        // Reset global: restores code defaults
        await service.ResetToDefaultsAsync(workspaceId: null);
        Assert.Equal(SecurityFindingSeverity.High, service.GetSettings().Sast.FailSeverity);
    }

    [Fact]
    public async Task ResolveEffectiveSastOptions_EnforcesPrecedenceAndValidatesRepoConfig()
    {
        var service = CreateService();

        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                Enabled = true,
                FailSeverity = SecurityFindingSeverity.Low,
                IgnoreRules = ["GLOBAL1"],
                TimeoutSeconds = 120
            }
        });

        var repoConfig = new WorkspaceProjectConfig
        {
            SastEnabled = true,
            SastFailSeverity = "Moderate", // DevSkim alias -> Medium
            SastIgnoreRules = ["REPO1"],
            SastIgnoreGlobs = ["**/Generated/**"],
            SastAllowMissingTool = false,
            SastTimeoutSeconds = 150,
            SastCommand = "repo-sast-cmd"
        };

        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                Enabled = false,
                FailSeverity = SecurityFindingSeverity.Critical,
                IgnoreRules = ["WS1"],
                IgnoreGlobs = ["**/Temp/**"],
                AllowMissingTool = true,
                TimeoutSeconds = 240
            }
        }, workspaceId: 5);

        var stageConfig = new DeterministicStageConfig
        {
            ExtraParameters = new Dictionary<string, string>
            {
                ["Enabled"] = "true",
                ["FailSeverity"] = "Important", // DevSkim alias -> High
                ["TimeoutSeconds"] = "300"
            }
        };

        var bag = new PipelineDataBag();
        bag.Set(PipelineDataBagKeys.SastCommand, "databag-sast-cmd");

        var resolved = service.ResolveEffectiveSastOptions(5, repoConfig, stageConfig, bag);

        Assert.True(resolved.Enabled); // Stage ExtraParameters overrode workspace false
        Assert.Equal(SecurityFindingSeverity.High, resolved.FailSeverity); // Important -> High
        Assert.True(resolved.AllowMissingTool); // Workspace override beat repoConfig false
        Assert.Equal(300, resolved.TimeoutSeconds); // Stage ExtraParameters overrode workspace 240
        Assert.Equal("databag-sast-cmd", resolved.CustomCommand); // DataBag beat repoConfig.SastCommand
        Assert.Contains("REPO1", resolved.IgnoreRules);
        Assert.Contains("WS1", resolved.IgnoreRules);
        Assert.DoesNotContain("GLOBAL1", resolved.IgnoreRules);
        Assert.Contains("**/Generated/**", resolved.IgnoreGlobs);
        Assert.Contains("**/Temp/**", resolved.IgnoreGlobs);

        // Invalid severity fails fast
        var invalidRepoConfig = new WorkspaceProjectConfig { SastFailSeverity = "NotARealSeverity" };
        Assert.Throws<SecurityConfigurationException>(() =>
            service.ResolveEffectiveSastOptions(null, invalidRepoConfig));
    }

    [Fact]
    public async Task WorkspaceOverrideWithNullCustomCommand_ClearsGlobalCustomCommand_WhilePreservingRepoCommand()
    {
        var service = CreateService();

        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                CustomCommand = "global-custom-sast"
            }
        });

        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions
            {
                CustomCommand = null
            }
        }, workspaceId: 12);

        // Workspace override with CustomCommand=null clears global CustomCommand back to built-in DevSkim
        var resolvedWithoutRepo = service.ResolveEffectiveSastOptions(12);
        Assert.Null(resolvedWithoutRepo.CustomCommand);

        // When repoConfig defines SastCommand and workspace override leaves CustomCommand=null, repoConfig.SastCommand applies
        var resolvedWithRepo = service.ResolveEffectiveSastOptions(12, new WorkspaceProjectConfig { SastCommand = "repo-sast" });
        Assert.Equal("repo-sast", resolvedWithRepo.CustomCommand);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RejectsInvalidTimeoutOrSeverity_WithoutMutatingState()
    {
        var service = CreateService();
        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.Medium, TimeoutSeconds = 120 }
        });

        await Assert.ThrowsAsync<SecurityConfigurationException>(() => service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { TimeoutSeconds = 0 }
        }));

        await Assert.ThrowsAsync<SecurityConfigurationException>(() => service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = (SecurityFindingSeverity)999, TimeoutSeconds = 120 }
        }));

        var current = service.GetSettings();
        Assert.Equal(SecurityFindingSeverity.Medium, current.Sast.FailSeverity);
        Assert.Equal(120, current.Sast.TimeoutSeconds);
    }

    [Fact]
    public async Task AddSastIgnoredRuleAsync_ConcurrentCalls_PersistAllRulesWithoutLostUpdates()
    {
        var service = CreateService();
        var ruleIds = Enumerable.Range(1, 15).Select(i => $"DS{100000 + i}").ToList();

        await Task.WhenAll(ruleIds.Select(r => service.AddSastIgnoredRuleAsync(r, workspaceId: 21)));

        var settings = service.GetSettings(21);
        Assert.Equal(ruleIds.Count, settings.Sast.IgnoreRules.Count);
        foreach (var rule in ruleIds)
        {
            Assert.Contains(rule, settings.Sast.IgnoreRules);
        }

        var reloaded = CreateService();
        await reloaded.LoadSettingsAsync();
        Assert.Equal(ruleIds.Count, reloaded.GetSettings(21).Sast.IgnoreRules.Count);
    }

    [Fact]
    public async Task LoadSettingsAsync_SkipsCorruptedJsonRow_AndLoadsValidRows()
    {
        var service = CreateService();
        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.Low, TimeoutSeconds = 180 }
        });
        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.Critical, TimeoutSeconds = 240 }
        }, workspaceId: 9);

        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityConstants.WorkspaceSecuritySettingsKey(10),
                Value = "{ invalid json",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var reloaded = CreateService();
        await reloaded.LoadSettingsAsync();

        Assert.Equal(SecurityFindingSeverity.Low, reloaded.GetSettings().Sast.FailSeverity);
        Assert.True(reloaded.HasWorkspaceOverride(9));
        Assert.Equal(SecurityFindingSeverity.Critical, reloaded.GetSettings(9).Sast.FailSeverity);
        Assert.False(reloaded.HasWorkspaceOverride(10));
    }

    [Fact]
    public async Task GuardrailSettings_AddWellKnownDomain_AddWellKnownPackage_AndResetToDefaults_PersistCorrectly()
    {
        var service = CreateService();

        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Guardrail = new SecurityGuardrailOptions
            {
                MinimumRiskSeverity = SecurityFindingSeverity.High,
                TimeoutSeconds = 420,
                ExplicitJudgeModelId = "jetelain/Flint"
            }
        });

        await service.AddWellKnownDomainAsync("API.Contoso.COM", workspaceId: 4);
        await service.AddWellKnownDomainAsync("api.contoso.com", workspaceId: 4); // deduped
        await service.AddWellKnownPackageAsync("Serilog.*", workspaceId: 4);
        await service.AddWellKnownPackageAsync("serilog.*", workspaceId: 4); // deduped

        var ws4 = service.GetSettings(4);
        Assert.Contains("api.contoso.com", ws4.Guardrail.WellKnownSafeDomains);
        Assert.Equal(1, ws4.Guardrail.WellKnownSafeDomains.Count(d => string.Equals(d, "api.contoso.com", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("Serilog.*", ws4.Guardrail.WellKnownSafePackages);
        Assert.Equal(1, ws4.Guardrail.WellKnownSafePackages.Count(p => string.Equals(p, "Serilog.*", StringComparison.OrdinalIgnoreCase)));

        var reloaded = CreateService();
        await reloaded.LoadSettingsAsync();
        Assert.Equal(SecurityFindingSeverity.High, reloaded.GetSettings().Guardrail.MinimumRiskSeverity);
        Assert.Equal(420, reloaded.GetSettings().Guardrail.TimeoutSeconds);
        Assert.Contains("api.contoso.com", reloaded.GetSettings(4).Guardrail.WellKnownSafeDomains);

        await reloaded.ResetToDefaultsAsync(workspaceId: 4);
        Assert.False(reloaded.HasWorkspaceOverride(4));
        Assert.DoesNotContain("api.contoso.com", reloaded.GetSettings(4).Guardrail.WellKnownSafeDomains);

        await reloaded.ResetToDefaultsAsync(workspaceId: null);
        Assert.Equal(SecurityFindingSeverity.Medium, reloaded.GetSettings().Guardrail.MinimumRiskSeverity);
        Assert.Equal(WorkflowDefaults.DefaultSecurityGuardrailTimeoutSeconds, reloaded.GetSettings().Guardrail.TimeoutSeconds);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RejectsInvalidGuardrailThresholdsOrTimeout()
    {
        var service = CreateService();

        await Assert.ThrowsAsync<SecurityConfigurationException>(() => service.UpdateSettingsAsync(new SecuritySettings
        {
            Guardrail = new SecurityGuardrailOptions { TimeoutSeconds = 0 }
        }));

        await Assert.ThrowsAsync<SecurityConfigurationException>(() => service.UpdateSettingsAsync(new SecuritySettings
        {
            Guardrail = new SecurityGuardrailOptions { MaxCodebaseImpactPercent = 150 }
        }));

        await Assert.ThrowsAsync<SecurityConfigurationException>(() => service.UpdateSettingsAsync(new SecuritySettings
        {
            Guardrail = new SecurityGuardrailOptions { MaxJudgeChunkBytes = 0 }
        }));
    }

    [Fact]
    public async Task AddWellKnownDomainAsync_WithNonPositiveWorkspaceId_ThrowsArgumentOutOfRangeExceptionImmediately()
    {
        var service = CreateService();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.AddWellKnownDomainAsync("localhost", workspaceId: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            service.AddWellKnownPackageAsync("Pmad.*", workspaceId: -1));
    }

    [Fact]
    public async Task AddAllowlistEntries_WithoutWorkspaceOverride_PreservesRepoConfigScalarsAndGlobalInheritance()
    {
        var service = CreateService();

        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.Medium, TimeoutSeconds = 180 },
            Guardrail = new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.High, TimeoutSeconds = 360 }
        });

        await service.AddSastIgnoredRuleAsync("DS126858", workspaceId: 15);
        await service.AddWellKnownDomainAsync("internal.example.org", workspaceId: 15);
        await service.AddWellKnownPackageAsync("Contoso.*", workspaceId: 15);

        Assert.True(service.HasWorkspaceOverride(15));

        var repoConfig = new WorkspaceProjectConfig
        {
            SastEnabled = true,
            SastFailSeverity = "Critical",
            SastTimeoutSeconds = 240,
            SastIgnoreRules = ["DS999999"]
        };

        // Sparse allowlist additions must NOT clobber repoConfig scalars
        var effectiveSast = service.ResolveEffectiveSastOptions(15, repoConfig);
        Assert.Equal(SecurityFindingSeverity.Critical, effectiveSast.FailSeverity);
        Assert.Equal(240, effectiveSast.TimeoutSeconds);
        Assert.Contains("DS126858", effectiveSast.IgnoreRules);
        Assert.Contains("DS999999", effectiveSast.IgnoreRules);

        // Updating global scalars still propagates to workspace 15
        await service.UpdateSettingsAsync(new SecuritySettings
        {
            Sast = new SecuritySastOptions { FailSeverity = SecurityFindingSeverity.Low, TimeoutSeconds = 200 },
            Guardrail = new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Low, TimeoutSeconds = 420 }
        });

        var ws15 = service.GetSettings(15);
        Assert.Equal(SecurityFindingSeverity.Low, ws15.Sast.FailSeverity);
        Assert.Equal(SecurityFindingSeverity.Low, ws15.Guardrail.MinimumRiskSeverity);
        Assert.Equal(420, ws15.Guardrail.TimeoutSeconds);
        Assert.Contains("DS126858", ws15.Sast.IgnoreRules);
        Assert.Contains("internal.example.org", ws15.Guardrail.WellKnownSafeDomains);
        Assert.Contains("Contoso.*", ws15.Guardrail.WellKnownSafePackages);

        // Reloading from DB preserves sparse allowlists
        var reloaded = CreateService();
        await reloaded.LoadSettingsAsync();
        Assert.True(reloaded.HasWorkspaceOverride(15));
        Assert.Contains("DS126858", reloaded.GetSettings(15).Sast.IgnoreRules);
        Assert.Contains("internal.example.org", reloaded.GetSettings(15).Guardrail.WellKnownSafeDomains);

        // Reset clears sparse allowlists too
        await reloaded.ResetToDefaultsAsync(15);
        Assert.False(reloaded.HasWorkspaceOverride(15));
        Assert.DoesNotContain("DS126858", reloaded.GetSettings(15).Sast.IgnoreRules);
    }

    [Fact]
    public async Task UpdateSettingsAsync_RejectsGuardrailInfoSeverity()
    {
        var service = CreateService();

        await Assert.ThrowsAsync<SecurityConfigurationException>(() => service.UpdateSettingsAsync(new SecuritySettings
        {
            Guardrail = new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.Info }
        }));
    }

    [Fact]
    public async Task LoadSettingsAsync_SkipsInvalidPersistedValues_AndPropagatesCancellation()
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityConstants.GlobalSecuritySettingsKey,
                Value = """{"sast":{"timeoutSeconds":0},"guardrail":{"minimumRiskSeverity":"Info"}}""",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        await service.LoadSettingsAsync();

        // Invalid persisted global settings must be ignored, falling back to safe defaults
        var loaded = service.GetSettings();
        Assert.True(loaded.Sast.TimeoutSeconds > 0);
        Assert.Equal(SecurityFindingSeverity.Medium, loaded.Guardrail.MinimumRiskSeverity);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.LoadSettingsAsync(cts.Token));
    }

    [Fact]
    public async Task LoadSettingsAsync_WorkspaceAllowlistWithNullListProperties_LoadsCleanlyWithoutAbortingOtherSettings()
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityConstants.GlobalSecuritySettingsKey,
                Value = System.Text.Json.JsonSerializer.Serialize(new SecuritySettings
                {
                    Sast = new SecuritySastOptions { TimeoutSeconds = 222 },
                    Guardrail = new SecurityGuardrailOptions { MinimumRiskSeverity = SecurityFindingSeverity.High }
                }),
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.SystemSettings.Add(new SystemSetting
            {
                Key = SecurityConstants.WorkspaceSecurityAllowlistsKey(5),
                Value = """{"SastIgnoreRules":null,"WellKnownSafeDomains":["trusted.example"],"WellKnownSafePackages":null}""",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var service = CreateService();
        await service.LoadSettingsAsync();

        var global = service.GetSettings();
        Assert.Equal(222, global.Sast.TimeoutSeconds);
        Assert.Equal(SecurityFindingSeverity.High, global.Guardrail.MinimumRiskSeverity);

        var ws5 = service.GetSettings(5);
        Assert.True(service.HasWorkspaceOverride(5));
        Assert.Equal(222, ws5.Sast.TimeoutSeconds);
        Assert.Contains("trusted.example", ws5.Guardrail.WellKnownSafeDomains);
    }
}
