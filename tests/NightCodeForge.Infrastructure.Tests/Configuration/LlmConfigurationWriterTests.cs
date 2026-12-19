using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Inference;
using NightCodeForge.Core.Domain;
using NightCodeForge.Core.Inference;
using NightCodeForge.Infrastructure.Configuration;
using Xunit;

namespace NightCodeForge.Infrastructure.Tests.Configuration;

public class LlmConfigurationWriterTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly Mock<IHostEnvironment> _hostEnvMock;

    public LlmConfigurationWriterTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "ncf_writer_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);

        _hostEnvMock = new Mock<IHostEnvironment>();
        _hostEnvMock.Setup(e => e.ContentRootPath).Returns(_tempDirectory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDirectory))
            {
                Directory.Delete(_tempDirectory, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup in test temp folder
        }
    }

    private static IOptionsMonitor<LlmProviderOptions> WrapMonitor(LlmProviderOptions options) =>
        new StaticOptionsMonitor<LlmProviderOptions>(options);

    [Fact]
    public async Task SaveProviderConfigurationAsync_CreatesFileAndDirectory_WhenAbsent()
    {
        var options = WrapMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OllamaRouter,
            Endpoint = "http://localhost:11434"
        });

        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
            opts.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Assert.True(File.Exists(configFilePath));

        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);
        Assert.NotNull(root["LlmProvider"]);

        var llm = root["LlmProvider"] as JsonObject;
        Assert.NotNull(llm);
        Assert.Equal("OpenAiCompatible", llm["ProviderType"]?.ToString());

        var openAi = llm["OpenAiCompatible"] as JsonObject;
        Assert.NotNull(openAi);
        Assert.Equal("https://api.openai.com/v1", openAi["Endpoint"]?.ToString());
        Assert.False(openAi.ContainsKey("ApiKey"));
        Assert.False(openAi.ContainsKey("apiKey"));
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_And_SaveAllowedModelsAsync_ScrubLegacyApiKeyProperties()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);

        var legacyJson = """
        {
          "LlmProvider": {
            "ProviderType": "OpenAiCompatible",
            "OpenAiCompatible": {
              "Endpoint": "https://api.openai.com/v1",
              "ApiKey": "sk-legacy-plaintext-1",
              "apiKey": "sk-legacy-plaintext-2"
            }
          }
        }
        """;
        await File.WriteAllTextAsync(configFilePath, legacyJson);

        var options = WrapMonitor(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible });
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveAllowedModelsAsync([new OpenAiAllowedModel { ModelId = "gpt-4o" }]);

        var afterModelsText = await File.ReadAllTextAsync(configFilePath);
        Assert.DoesNotContain("sk-legacy-plaintext", afterModelsText);
        var afterModelsOpenAi = (JsonNode.Parse(afterModelsText) as JsonObject)?["LlmProvider"]?["OpenAiCompatible"] as JsonObject;
        Assert.NotNull(afterModelsOpenAi);
        Assert.False(afterModelsOpenAi.ContainsKey("ApiKey"));
        Assert.False(afterModelsOpenAi.ContainsKey("apiKey"));

        // Re-seed legacy key and verify SaveProviderConfigurationAsync scrubs it as well
        await File.WriteAllTextAsync(configFilePath, legacyJson);
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
            opts.OpenAiCompatible.Endpoint = "https://openrouter.ai/api/v1";
        });

        var afterProviderText = await File.ReadAllTextAsync(configFilePath);
        Assert.DoesNotContain("sk-legacy-plaintext", afterProviderText);
        var afterProviderOpenAi = (JsonNode.Parse(afterProviderText) as JsonObject)?["LlmProvider"]?["OpenAiCompatible"] as JsonObject;
        Assert.NotNull(afterProviderOpenAi);
        Assert.False(afterProviderOpenAi.ContainsKey("ApiKey"));
        Assert.False(afterProviderOpenAi.ContainsKey("apiKey"));
        Assert.Equal("https://openrouter.ai/api/v1", afterProviderOpenAi["Endpoint"]?.ToString());
    }

    [Fact]
    public async Task SaveMethods_ScrubLegacyApiKeysAcrossCamelCaseAndDuplicateCasingSections()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);

        var duplicateSectionJson = """
        {
          "LlmProvider": {
            "ProviderType": "OpenAiCompatible",
            "OpenAiCompatible": {
              "Endpoint": "https://api.openai.com/v1"
            }
          },
          "llmProvider": {
            "openAiCompatible": {
              "apiKey": "sk-legacy-camel-duplicate"
            }
          }
        }
        """;
        await File.WriteAllTextAsync(configFilePath, duplicateSectionJson);

        var options = WrapMonitor(new LlmProviderOptions { ProviderType = LlmProviderType.OpenAiCompatible });
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveAllowedModelsAsync([new OpenAiAllowedModel { ModelId = "gpt-4o" }]);
        var afterModelsText = await File.ReadAllTextAsync(configFilePath);
        Assert.DoesNotContain("sk-legacy-camel-duplicate", afterModelsText);

        await File.WriteAllTextAsync(configFilePath, duplicateSectionJson);
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
            opts.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        });

        var afterProviderText = await File.ReadAllTextAsync(configFilePath);
        Assert.DoesNotContain("sk-legacy-camel-duplicate", afterProviderText);
        var root = JsonNode.Parse(afterProviderText) as JsonObject;
        Assert.NotNull(root);
        Assert.NotNull(root["LlmProvider"]);
        Assert.Null(root["llmProvider"]);
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_PreservesOtherConfigurationSections()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);

        var existingJson = """
        {
          "Logging": {
            "LogLevel": {
              "Default": "Debug"
            }
          },
          "ConnectionStrings": {
            "DefaultConnection": "Data Source=test.db;"
          },
          "LlmProvider": {
            "ProviderType": "Ollama",
            "Endpoint": "http://original:11434"
          }
        }
        """;
        await File.WriteAllTextAsync(configFilePath, existingJson);

        var options = WrapMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.Ollama,
            Endpoint = "http://original:11434"
        });

        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
        });

        var updatedText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(updatedText) as JsonObject;
        Assert.NotNull(root);

        // Verify other sections preserved intact
        Assert.NotNull(root["Logging"]);
        Assert.Equal("Debug", root["Logging"]?["LogLevel"]?["Default"]?.ToString());
        Assert.NotNull(root["ConnectionStrings"]);
        Assert.Equal("Data Source=test.db;", root["ConnectionStrings"]?["DefaultConnection"]?.ToString());

        // Verify LlmProvider updated
        Assert.Equal("OpenAiCompatible", root["LlmProvider"]?["ProviderType"]?.ToString());
    }

    [Fact]
    public async Task SaveAllowedModelsAsync_WritesAllowedModelsCorrectly()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var models = new List<OpenAiAllowedModel>
        {
            new()
            {
                ModelId = "deepseek/deepseek-chat",
                DisplayName = "DeepSeek Chat",
                ContextWindowTokens = 65536,
                SupportsReasoning = true,
                DefaultThinkingEffort = ThinkingEffort.High,
                PromptCostPerMillion = 0.14m,
                CompletionCostPerMillion = 0.28m
            }
        };

        await writer.SaveAllowedModelsAsync(models);

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Assert.True(File.Exists(configFilePath));

        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);

        var allowedModels = root["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowedModels);
        Assert.Single(allowedModels);

        var first = allowedModels[0] as JsonObject;
        Assert.NotNull(first);
        Assert.Equal("deepseek/deepseek-chat", first["ModelId"]?.ToString());
        Assert.Equal("DeepSeek Chat", first["DisplayName"]?.ToString());
        Assert.Equal(65536, first["ContextWindowTokens"]?.GetValue<int>());
        Assert.False(first.ContainsKey("MaxOutputTokens"));
        Assert.True(first["SupportsReasoning"]?.GetValue<bool>());
        Assert.Equal("High", first["DefaultThinkingEffort"]?.ToString());
        Assert.Equal(0.14m, first["PromptCostPerMillion"]?.GetValue<decimal>());
        Assert.Equal(0.28m, first["CompletionCostPerMillion"]?.GetValue<decimal>());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_IsThreadSafeUnderConcurrency()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var tasks = Enumerable.Range(0, 10).Select(i =>
            Task.Run(async () =>
            {
                await writer.SaveProviderConfigurationAsync(opts =>
                {
                    opts.RequestTimeoutMinutes = 10 + i;
                });
            }));

        await Task.WhenAll(tasks);

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Assert.True(File.Exists(configFilePath));
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_PreservesExistingAllowedModels()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var models = new List<OpenAiAllowedModel>
        {
            new() { ModelId = "deepseek/deepseek-chat", DisplayName = "DeepSeek Chat" }
        };
        await writer.SaveAllowedModelsAsync(models);

        // Mutate provider configuration
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
            opts.OpenAiCompatible.Endpoint = "https://api.openai.com/v1";
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);

        // AllowedModels must be preserved intact
        var allowed = root["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);
        Assert.Equal("deepseek/deepseek-chat", allowed[0]?["ModelId"]?.ToString());

        // And provider changes applied
        Assert.Equal("OpenAiCompatible", root["LlmProvider"]?["ProviderType"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_PreservesSequentialMutations()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        // Mutation 1
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.Endpoint = "http://custom-node:11434";
        });

        // Mutation 2 (different property)
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.DefaultModelId = "custom-model:latest";
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);

        // Both mutations must persist
        Assert.Equal("http://custom-node:11434", root["LlmProvider"]?["Endpoint"]?.ToString());
        Assert.Equal("custom-model:latest", root["LlmProvider"]?["DefaultModelId"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_WhenFileContainsInvalidJson_ThrowsAndPreservesFile()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);
        var invalidJson = "{ invalid json content: [";
        await File.WriteAllTextAsync(configFilePath, invalidJson);

        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.SaveProviderConfigurationAsync(opts => opts.ProviderType = LlmProviderType.OpenAiCompatible));

        Assert.Contains("invalid JSON", ex.Message);

        // Verify file was NOT overwritten
        var content = await File.ReadAllTextAsync(configFilePath);
        Assert.Equal(invalidJson, content);
    }

    [Fact]
    public async Task SaveAllowedModelsAsync_FiltersNullEntries()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var models = new List<OpenAiAllowedModel?>
        {
            null,
            new() { ModelId = "valid-model" }
        };

        await writer.SaveAllowedModelsAsync(models!);

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        var allowed = root?["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);
        Assert.Equal("valid-model", allowed[0]?["ModelId"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_PreservesBaseOptionsFromMemory_WhenConfigJsonOnlyHasPartialSection()
    {
        var options = WrapMonitor(new LlmProviderOptions
        {
            Endpoint = "http://my-ollama:11434",
            CoderModelId = "coder-special:latest",
            RequestTimeoutMinutes = 25
        });
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        // First, save only AllowedModels (so config.json only has OpenAiCompatible.AllowedModels)
        await writer.SaveAllowedModelsAsync([new OpenAiAllowedModel { ModelId = "deepseek/deepseek-chat" }]);

        // Now mutate provider type
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);

        var llm = root["LlmProvider"] as JsonObject;
        Assert.NotNull(llm);
        Assert.Equal("OpenAiCompatible", llm["ProviderType"]?.ToString());
        Assert.Equal("http://my-ollama:11434", llm["Endpoint"]?.ToString());
        Assert.Equal("coder-special:latest", llm["CoderModelId"]?.ToString());

        var allowed = llm["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);
        Assert.Equal("deepseek/deepseek-chat", allowed[0]?["ModelId"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_DoesNotResurrectAllowedModels_WhenExplicitlyCleared()
    {
        var options = WrapMonitor(new LlmProviderOptions
        {
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                AllowedModels = [new OpenAiAllowedModel { ModelId = "initial-model" }]
            }
        });
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        // User explicitly clears allowed models
        await writer.SaveAllowedModelsAsync([]);

        // Subsequent provider config mutation must not resurrect initial-model
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.RequestTimeoutMinutes = 30;
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);

        var allowed = root["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Empty(allowed);
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_WritesExplicitNullForClearableFields_AndOmitsOtherNullProperties()
    {
        var options = WrapMonitor(new LlmProviderOptions
        {
            DefaultModelId = null,
            CoderModelId = null,
            ArchitectModelId = null,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                OrganizationId = null
            }
        });
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        Assert.NotNull(root);

        var llm = root["LlmProvider"] as JsonObject;
        Assert.NotNull(llm);
        Assert.True(llm.ContainsKey("DefaultModelId"));
        Assert.Null(llm["DefaultModelId"]);
        Assert.True(llm.ContainsKey("CoderModelId"));
        Assert.Null(llm["CoderModelId"]);
        Assert.True(llm.ContainsKey("ArchitectModelId"));
        Assert.Null(llm["ArchitectModelId"]);
        Assert.False(llm.ContainsKey("ExpertModelId"));
        Assert.False(llm.ContainsKey("ExpertHarnessId"));

        var openAi = llm["OpenAiCompatible"] as JsonObject;
        Assert.NotNull(openAi);
        Assert.True(openAi.ContainsKey("OrganizationId"));
        Assert.Null(openAi["OrganizationId"]);
    }

    [Fact]
    public async Task SaveAllowedModelsAsync_FiltersWhitespaceAndEmptyModelIds_AndTrimsValidIds()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var models = new List<OpenAiAllowedModel?>
        {
            null,
            new() { ModelId = "" },
            new() { ModelId = "   " },
            new() { ModelId = "  deepseek-chat  ", DisplayName = "DeepSeek" }
        };

        await writer.SaveAllowedModelsAsync(models!);

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        var allowed = root?["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);
        Assert.Equal("deepseek-chat", allowed[0]?["ModelId"]?.ToString());
    }

    [Fact]
    public async Task SaveAllowedModelsAsync_DeduplicatesByModelId_CaseInsensitive()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var models = new List<OpenAiAllowedModel>
        {
            new() { ModelId = "deepseek/deepseek-chat", DisplayName = "First" },
            new() { ModelId = "DEEPSEEK/DEEPSEEK-CHAT", DisplayName = "Duplicate" },
            new() { ModelId = "  deepseek/deepseek-chat  ", DisplayName = "Duplicate With Spaces" }
        };

        await writer.SaveAllowedModelsAsync(models);

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        var allowed = root?["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);
        Assert.Equal("deepseek/deepseek-chat", allowed[0]?["ModelId"]?.ToString());
        Assert.Equal("First", allowed[0]?["DisplayName"]?.ToString());
    }

    [Fact]
    public async Task SaveAllowedModelsAsync_NormalizesNonPositiveContextTokens_AndOmitsMaxOutputTokens()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        var models = new List<OpenAiAllowedModel>
        {
            new()
            {
                ModelId = "gpt-4o",
                ContextWindowTokens = 0
            }
        };

        await writer.SaveAllowedModelsAsync(models);

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        var allowed = root?["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);

        var first = allowed[0] as JsonObject;
        Assert.NotNull(first);
        Assert.Equal(LlmProviderOptions.DefaultContextWindowTokens, first["ContextWindowTokens"]?.GetValue<int>());
        Assert.False(first.ContainsKey("MaxOutputTokens"));
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_SanitizesAllowedModels_WhenMutatedViaProviderUpdate()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
            opts.OpenAiCompatible.AllowedModels =
            [
                new() { ModelId = "  model-a  " },
                new() { ModelId = "model-a" },
                new() { ModelId = "   " }
            ];
        });

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        var jsonText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(jsonText) as JsonObject;
        var allowed = root?["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"] as JsonArray;
        Assert.NotNull(allowed);
        Assert.Single(allowed);
        Assert.Equal("model-a", allowed[0]?["ModelId"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_NormalizesCase_WhenConfigJsonHadCamelCaseLlmProvider()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);

        var existingJson = """
        {
          "llmProvider": {
            "endpoint": "http://camel-case:11434"
          }
        }
        """;
        await File.WriteAllTextAsync(configFilePath, existingJson);

        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
        });

        var updatedText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(updatedText) as JsonObject;
        Assert.NotNull(root);

        // Normalized PascalCase exists, camelCase removed, and camelCase value preserved
        Assert.NotNull(root["LlmProvider"]);
        Assert.Null(root["llmProvider"]);
        Assert.Equal("http://camel-case:11434", root["LlmProvider"]?["Endpoint"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_PreservesCamelCaseValuesAndExplicitCamelCaseNulls()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);

        var existingJson = """
        {
          "llmProvider": {
            "endpoint": "http://camel-endpoint:11434",
            "defaultModelId": "camel-default",
            "openAiCompatible": {
              "organizationId": null
            }
          }
        }
        """;
        await File.WriteAllTextAsync(configFilePath, existingJson);

        // Memory baseline has DefaultModelId = null and OrganizationId = "org-baseline"
        var options = WrapMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = null,
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1",
                OrganizationId = "org-baseline"
            }
        });

        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        LlmProviderOptions? observed = null;
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            observed = opts;
        });

        Assert.NotNull(observed);
        Assert.Equal("http://camel-endpoint:11434", observed!.Endpoint);
        Assert.Equal("camel-default", observed.DefaultModelId);
        Assert.Null(observed.OpenAiCompatible.OrganizationId);

        var updatedText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(updatedText) as JsonObject;
        var providerNode = root?["LlmProvider"] as JsonObject;
        Assert.NotNull(providerNode);
        Assert.Equal("http://camel-endpoint:11434", providerNode!["Endpoint"]?.ToString());
        Assert.Equal("camel-default", providerNode["DefaultModelId"]?.ToString());

        var openAiNode = providerNode["OpenAiCompatible"] as JsonObject;
        Assert.NotNull(openAiNode);
        Assert.True(openAiNode!.ContainsKey("OrganizationId"));
        Assert.Null(openAiNode["OrganizationId"]);
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_PreservesLegacyModelId_WhenDefaultModelIdAbsent()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);

        var existingJson = """
        {
          "LlmProvider": {
            "ModelId": "legacy-custom:latest"
          }
        }
        """;
        await File.WriteAllTextAsync(configFilePath, existingJson);

        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        string? observedDefaultModel = null;
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            observedDefaultModel = opts.DefaultModelId;
        });

        Assert.Equal("legacy-custom:latest", observedDefaultModel);

        var updatedText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(updatedText) as JsonObject;
        Assert.NotNull(root);
        Assert.Equal("legacy-custom:latest", root["LlmProvider"]?["DefaultModelId"]?.ToString());
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_CleansUpTempFileOnCompletion()
    {
        var options = WrapMonitor(new LlmProviderOptions());
        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);

        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.ProviderType = LlmProviderType.OpenAiCompatible;
        });

        var configDir = Path.GetDirectoryName(HostConfigurationSources.GetFullPath(_tempDirectory))!;
        var tempFiles = Directory.GetFiles(configDir, "*.tmp");
        Assert.Empty(tempFiles);
    }

    [Fact]
    public async Task SaveProviderConfigurationAsync_ClearsNullableFieldsExplicitlyAsNull_AndPreventsAppSettingsResurrection()
    {
        var baselineJson = """
        {
          "LlmProvider": {
            "ProviderType": "OpenAiCompatible",
            "DefaultModelId": "baseline-default",
            "CoderModelId": "baseline-coder",
            "ArchitectModelId": "baseline-architect",
            "OpenAiCompatible": {
              "Endpoint": "https://api.openai.com/v1",
              "OrganizationId": "org-baseline"
            }
          }
        }
        """;

        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);
        await File.WriteAllTextAsync(configFilePath, """
        {
          "LlmProvider": {
            "ProviderType": "OpenAiCompatible",
            "DefaultModelId": "saved-default",
            "CoderModelId": "saved-coder",
            "ArchitectModelId": "saved-architect",
            "OpenAiCompatible": {
              "Endpoint": "https://api.openai.com/v1",
              "OrganizationId": "org-saved"
            }
          }
        }
        """);

        // Monitor still holds non-null values from startup snapshot while user clears fields in form
        var options = WrapMonitor(new LlmProviderOptions
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            DefaultModelId = "saved-default",
            CoderModelId = "saved-coder",
            ArchitectModelId = "saved-architect",
            OpenAiCompatible = new OpenAiCompatibleOptions
            {
                Endpoint = "https://api.openai.com/v1",
                OrganizationId = "org-saved"
            }
        });

        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, options, NullLogger<LlmConfigurationWriter>.Instance);
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            opts.DefaultModelId = null;
            opts.CoderModelId = null;
            opts.ArchitectModelId = null;
            opts.OpenAiCompatible.OrganizationId = null;
        });

        var updatedText = await File.ReadAllTextAsync(configFilePath);
        var root = JsonNode.Parse(updatedText) as JsonObject;
        var providerNode = root?["LlmProvider"] as JsonObject;
        Assert.NotNull(providerNode);
        Assert.True(providerNode!.ContainsKey("DefaultModelId"));
        Assert.Null(providerNode["DefaultModelId"]);
        Assert.True(providerNode.ContainsKey("CoderModelId"));
        Assert.Null(providerNode["CoderModelId"]);
        Assert.True(providerNode.ContainsKey("ArchitectModelId"));
        Assert.Null(providerNode["ArchitectModelId"]);

        var openAiNode = providerNode["OpenAiCompatible"] as JsonObject;
        Assert.NotNull(openAiNode);
        Assert.True(openAiNode!.ContainsKey("OrganizationId"));
        Assert.Null(openAiNode["OrganizationId"]);

        // Re-save without touching the cleared fields must not resurrect values from _optionsMonitor.CurrentValue
        await writer.SaveProviderConfigurationAsync(opts =>
        {
            Assert.Null(opts.DefaultModelId);
            Assert.Null(opts.CoderModelId);
            Assert.Null(opts.ArchitectModelId);
            Assert.Null(opts.OpenAiCompatible.OrganizationId);
        });

        // Overlaying config/config.json over appsettings.json baseline must keep cleared values null
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(baselineJson)))
            .AddJsonFile(configFilePath, optional: false, reloadOnChange: false)
            .Build();

        var reloaded = config.GetSection(LlmProviderOptions.SectionName).Get<LlmProviderOptions>()!;
        Assert.Null(reloaded.DefaultModelId);
        Assert.Null(reloaded.CoderModelId);
        Assert.Null(reloaded.ArchitectModelId);
        Assert.Null(reloaded.OpenAiCompatible.OrganizationId);
    }

    [Fact]
    public async Task HostConfigurationSources_And_LlmConfigurationWriter_MigrateLegacyCustomBudgetToExtraHigh()
    {
        var configFilePath = HostConfigurationSources.GetFullPath(_tempDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(configFilePath)!);
        await File.WriteAllTextAsync(configFilePath, """
            {
              "LlmProvider": {
                "DefaultThinkingEffort": "CustomBudget",
                "CoderThinkingEffort": "custombudget",
                "ArchitectThinkingEffort": "High",
                "OpenAiCompatible": {
                  "AllowedModels": [
                    { "ModelId": "o3", "ContextWindowTokens": 200000, "DefaultThinkingEffort": "CustomBudget" }
                  ]
                }
              }
            }
            """);

        var configBuilder = new ConfigurationBuilder().SetBasePath(_tempDirectory);
        var status = HostConfigurationSources.AddUserConfiguration(
            configBuilder,
            _tempDirectory,
            environment: null,
            logger: null,
            reloadOnChange: false);
        Assert.Equal(UserConfigLoadStatus.Loaded, status);

        var config = configBuilder.Build();
        var bound = config.GetSection(LlmProviderOptions.SectionName).Get<LlmProviderOptions>()!;
        Assert.Equal(ThinkingEffort.ExtraHigh, bound.DefaultThinkingEffort);
        Assert.Equal(ThinkingEffort.ExtraHigh, bound.CoderThinkingEffort);
        Assert.Equal(ThinkingEffort.High, bound.ArchitectThinkingEffort);
        Assert.Equal(ThinkingEffort.ExtraHigh, Assert.Single(bound.OpenAiCompatible.AllowedModels).DefaultThinkingEffort);

        var writer = new LlmConfigurationWriter(_hostEnvMock.Object, WrapMonitor(new LlmProviderOptions()), NullLogger<LlmConfigurationWriter>.Instance);
        await writer.SaveProviderConfigurationAsync(_ => { });

        var persistedJson = await File.ReadAllTextAsync(configFilePath);
        Assert.DoesNotContain("CustomBudget", persistedJson, StringComparison.OrdinalIgnoreCase);
        var root = JsonNode.Parse(persistedJson) as JsonObject;
        Assert.Equal("ExtraHigh", root?["LlmProvider"]?["DefaultThinkingEffort"]?.ToString());
        Assert.Equal("ExtraHigh", root?["LlmProvider"]?["CoderThinkingEffort"]?.ToString());
        Assert.Equal("ExtraHigh", root?["LlmProvider"]?["OpenAiCompatible"]?["AllowedModels"]?[0]?["DefaultThinkingEffort"]?.ToString());
    }
}
