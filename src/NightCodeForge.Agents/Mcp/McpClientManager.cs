using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Agents.Mcp;

public class McpServerDefinition
{
    [JsonPropertyName("command")]
    public string Command { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = new();

    [JsonPropertyName("env")]
    public Dictionary<string, string> Env { get; set; } = new();

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

public class McpConfigurationFile
{
    [JsonPropertyName("mcpServers")]
    public Dictionary<string, McpServerDefinition> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public interface IMcpClientManager
{
    Task<IReadOnlyDictionary<string, McpServerDefinition>> GetConfiguredServersAsync(string workspaceRoot, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<object>> GetAcpMcpServersAsync(int? workspaceId, string? workspaceRoot = null, CancellationToken cancellationToken = default);
}

public class McpClientManager : IMcpClientManager
{
    private readonly ILogger<McpClientManager> _logger;
    private readonly IOptionsMonitor<SecurityOptions> _securityOptions;

    public McpClientManager(
        ILogger<McpClientManager> logger,
        IOptionsMonitor<SecurityOptions> securityOptions)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _securityOptions = securityOptions ?? throw new ArgumentNullException(nameof(securityOptions));
    }

    public async Task<IReadOnlyDictionary<string, McpServerDefinition>> GetConfiguredServersAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        var candidates = new[]
        {
            Path.Combine(workspaceRoot, "mcp_config.json"),
            Path.Combine(workspaceRoot, ".nightcodeforge", "mcp_config.json"),
            Path.Combine(workspaceRoot, ".agents", "mcp_config.json")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(path, cancellationToken);
                    var config = JsonSerializer.Deserialize<McpConfigurationFile>(json);
                    if (config?.McpServers != null)
                    {
                        return _securityOptions.CurrentValue.AirGappedMode
                            ? FilterAirGappedServers(config.McpServers)
                            : config.McpServers;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Failed to load MCP configuration from '{ConfigPath}'; ignoring and checking remaining candidates.", path);
                }
            }
        }

        return new Dictionary<string, McpServerDefinition>();
    }

    public async Task<IReadOnlyList<object>> GetAcpMcpServersAsync(int? workspaceId, string? workspaceRoot = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return Array.Empty<object>();
        }

        var servers = await GetConfiguredServersAsync(workspaceRoot, cancellationToken);
        var result = new List<object>();

        foreach (var (name, def) in servers)
        {
            result.Add(new
            {
                name = name,
                command = def.Command,
                args = def.Args,
                env = def.Env,
                url = def.Url
            });
        }

        return result;
    }

    private IReadOnlyDictionary<string, McpServerDefinition> FilterAirGappedServers(
        IReadOnlyDictionary<string, McpServerDefinition> servers)
    {
        var filtered = new Dictionary<string, McpServerDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, def) in servers)
        {
            if (def == null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(def.Url))
            {
                if (!string.IsNullOrWhiteSpace(def.Command))
                {
                    filtered[name] = def;
                }
                else
                {
                    _logger.LogWarning(
                        "Air-Gapped mode excluded MCP server '{ServerName}' because neither a local command nor a valid loopback URL was specified.",
                        name);
                }

                continue;
            }

            if (SecurityOptions.IsExplicitLoopbackHttpUrl(def.Url))
            {
                filtered[name] = def;
                continue;
            }

            _logger.LogWarning(
                "Air-Gapped mode blocked remote MCP server '{ServerName}' with non-loopback or unsupported URL '{Url}'.",
                name,
                def.Url);
        }

        return filtered;
    }
}
