using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NightCodeForge.Agents.Mcp;
using NightCodeForge.Core.Security;

namespace NightCodeForge.Agents.Tests;

public class McpClientManagerTests
{
    [Fact]
    public async Task GetAcpMcpServersAsync_ParsesMcpConfigFile_AndMapsToAcpServerDescriptors()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ncf_mcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var configContent = @"{
  ""mcpServers"": {
    ""sqlite"": {
      ""command"": ""uvx"",
      ""args"": [""mcp-server-sqlite"", ""--db-path"", ""test.db""],
      ""env"": { ""DEBUG"": ""1"" }
    }
  }
}";
            await File.WriteAllTextAsync(Path.Combine(tempDir, "mcp_config.json"), configContent);

            var securityMonitor = new Mock<IOptionsMonitor<SecurityOptions>>();
            securityMonitor.SetupGet(m => m.CurrentValue).Returns(new SecurityOptions());

            var manager = new McpClientManager(NullLogger<McpClientManager>.Instance, securityMonitor.Object);
            var acpServers = await manager.GetAcpMcpServersAsync(1, tempDir);

            Assert.NotNull(acpServers);
            Assert.Single(acpServers);

            var server = acpServers[0];
            var json = JsonSerializer.Serialize(server);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            Assert.Equal("sqlite", root.GetProperty("name").GetString());
            Assert.Equal("uvx", root.GetProperty("command").GetString());
            Assert.Equal("mcp-server-sqlite", root.GetProperty("args")[0].GetString());
            Assert.Equal("1", root.GetProperty("env").GetProperty("DEBUG").GetString());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task GetConfiguredServersAsync_AndGetAcpMcpServersAsync_WhenAirGappedModeEnabled_FilterNonLoopbackAndInvalidUrls()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "ncf_mcp_airgap_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var configContent = """
            {
              "mcpServers": {
                "local-stdio": {
                  "command": "uvx",
                  "args": ["mcp-server-sqlite"]
                },
                "loopback-localhost": {
                  "url": "http://localhost:3100/sse"
                },
                "loopback-ipv4": {
                  "url": "https://127.0.0.1:8443/mcp"
                },
                "loopback-ipv6": {
                  "url": "http://[::1]:9000/mcp"
                },
                "remote-cloud": {
                  "url": "https://mcp.example.com/sse"
                },
                "non-loopback-127": {
                  "url": "http://127.0.0.2:3100/sse"
                },
                "file-scheme": {
                  "url": "file:///etc/passwd"
                },
                "ws-scheme": {
                  "url": "ws://localhost:3100/ws"
                },
                "malformed-url": {
                  "url": "not a valid url"
                },
                "command-and-remote-url": {
                  "command": "npx",
                  "args": ["-y", "some-mcp"],
                  "url": "https://mcp.example.com/sse"
                },
                "empty-definition": {
                  "command": "   ",
                  "url": ""
                }
              }
            }
            """;
            await File.WriteAllTextAsync(Path.Combine(tempDir, "mcp_config.json"), configContent);

            var securityOptions = new SecurityOptions { AirGappedMode = true };
            var securityMonitor = new Mock<IOptionsMonitor<SecurityOptions>>();
            securityMonitor.SetupGet(m => m.CurrentValue).Returns(() => securityOptions);

            var manager = new McpClientManager(NullLogger<McpClientManager>.Instance, securityMonitor.Object);

            var configured = await manager.GetConfiguredServersAsync(tempDir);
            Assert.Equal(4, configured.Count);
            Assert.True(configured.ContainsKey("local-stdio"));
            Assert.True(configured.ContainsKey("loopback-localhost"));
            Assert.True(configured.ContainsKey("loopback-ipv4"));
            Assert.True(configured.ContainsKey("loopback-ipv6"));
            Assert.False(configured.ContainsKey("remote-cloud"));
            Assert.False(configured.ContainsKey("non-loopback-127"));
            Assert.False(configured.ContainsKey("file-scheme"));
            Assert.False(configured.ContainsKey("ws-scheme"));
            Assert.False(configured.ContainsKey("malformed-url"));
            Assert.False(configured.ContainsKey("command-and-remote-url"));
            Assert.False(configured.ContainsKey("empty-definition"));

            var acpServers = await manager.GetAcpMcpServersAsync(1, tempDir);
            Assert.Equal(4, acpServers.Count);

            // When AirGappedMode is disabled, all entries are returned
            securityOptions = new SecurityOptions { AirGappedMode = false };
            var unfiltered = await manager.GetConfiguredServersAsync(tempDir);
            Assert.Equal(11, unfiltered.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}
