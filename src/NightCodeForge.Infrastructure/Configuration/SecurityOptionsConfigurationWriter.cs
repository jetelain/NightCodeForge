using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Infrastructure.Configuration;

/// <summary>
/// Persists mutated <see cref="SecurityOptions"/> into <c>config/config.json</c> via <see cref="UserConfigJsonFile"/>,
/// preserving unrelated root sections.
/// </summary>
public sealed class SecurityOptionsConfigurationWriter : ISecurityOptionsConfigurationWriter
{
    private readonly IHostEnvironment _hostEnvironment;
    private readonly IOptionsMonitor<SecurityOptions> _options;
    private readonly ILogger<SecurityOptionsConfigurationWriter> _logger;

    public SecurityOptionsConfigurationWriter(
        IHostEnvironment hostEnvironment,
        IOptionsMonitor<SecurityOptions> options,
        ILogger<SecurityOptionsConfigurationWriter> logger)
    {
        _hostEnvironment = hostEnvironment ?? throw new ArgumentNullException(nameof(hostEnvironment));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task SaveSecurityOptionsAsync(Action<SecurityOptions> updateAction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updateAction);

        var configFilePath = await UserConfigJsonFile.UpdateAsync(
            _hostEnvironment.ContentRootPath,
            _logger,
            root =>
            {
                var current = _options.CurrentValue;
                var working = new SecurityOptions
                {
                    AirGappedMode = current.AirGappedMode,
                    EnableContentSecurityPolicy = current.EnableContentSecurityPolicy,
                    AllowUnauthenticatedLoopback = current.AllowUnauthenticatedLoopback
                };

                var existingNode = UserConfigJsonFile.FindAndNormalizeSection(root, SecurityOptions.SectionName);
                if (existingNode is not null)
                {
                    if (existingNode[nameof(SecurityOptions.AirGappedMode)] is JsonValue agVal && agVal.TryGetValue<bool>(out var ag))
                    {
                        working.AirGappedMode = ag;
                    }
                    if (existingNode[nameof(SecurityOptions.EnableContentSecurityPolicy)] is JsonValue cspVal && cspVal.TryGetValue<bool>(out var csp))
                    {
                        working.EnableContentSecurityPolicy = csp;
                    }
                    if (existingNode[nameof(SecurityOptions.AllowUnauthenticatedLoopback)] is JsonValue lbVal && lbVal.TryGetValue<bool>(out var lb))
                    {
                        working.AllowUnauthenticatedLoopback = lb;
                    }
                }

                updateAction(working);

                var keysToRemove = root
                    .Select(kvp => kvp.Key)
                    .Where(key => string.Equals(key, SecurityOptions.SectionName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var key in keysToRemove)
                {
                    root.Remove(key);
                }

                var securityNode = JsonSerializer.SerializeToNode(working, UserConfigJsonFile.JsonOptions) as JsonObject
                    ?? new JsonObject();
                root[SecurityOptions.SectionName] = securityNode;
            },
            cancellationToken);

        _logger.LogInformation("Updated Security options configuration saved to {Path}", configFilePath);
    }
}
