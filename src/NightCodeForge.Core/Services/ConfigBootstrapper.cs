namespace NightCodeForge.Core.Services;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NightCodeForge.Core.Domain;

/// <summary>
/// Generates and bootstraps <c>.nightcodeforge/config.json</c> with deterministic LF line endings.
/// </summary>
public static class ConfigBootstrapper
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string GenerateConfigJson(CodeStackPreset preset, string baseBranch, string? existingJson = null)
    {
        WorkspaceProjectConfig config;

        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            try
            {
                config = JsonSerializer.Deserialize<WorkspaceProjectConfig>(existingJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                         ?? new WorkspaceProjectConfig();
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Existing .nightcodeforge/config.json is corrupted or invalid JSON: {ex.Message}", ex);
            }
        }
        else
        {
            config = new WorkspaceProjectConfig();
        }

        config.CodeStack = preset.Name;
        config.BuildCommand ??= preset.BuildCommand;
        config.TestCommand ??= preset.TestCommand;
        config.FormatCommand ??= preset.FormatCommand;
        config.IgnoreFormatFailures ??= true;
        config.BuildTimeoutSeconds ??= NcfConstants.DefaultCliCommandTimeoutSeconds;
        config.TestTimeoutSeconds ??= NcfConstants.DefaultCliCommandTimeoutSeconds;
        config.NcfVersion = NcfConstants.NcfVersion;
        config.BaseBranch = baseBranch;

        return JsonSerializer.Serialize(config, JsonOptions).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    public static void BootstrapConfig(string workspaceRoot, CodeStackPreset preset, string baseBranch, bool dryRun = false, Action<string>? log = null)
    {
        var configDir = Path.Combine(workspaceRoot, ".nightcodeforge");
        var configPath = Path.Combine(configDir, "config.json");

        string? existingContent = null;
        if (File.Exists(configPath))
        {
            existingContent = File.ReadAllText(configPath);
        }

        var json = GenerateConfigJson(preset, baseBranch, existingContent);

        if (dryRun)
        {
            log?.Invoke($"[dry-run] Would write {configPath}:\n{json}");
        }
        else
        {
            if (!Directory.Exists(configDir))
            {
                Directory.CreateDirectory(configDir);
            }
            File.WriteAllText(configPath, json, Utf8NoBom);
            log?.Invoke($"[ncf] Bootstrapped configuration at {configPath}");
        }
    }
}
