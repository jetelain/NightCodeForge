using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NightCodeForge.Core.Tailscale;

namespace NightCodeForge.Infrastructure.Tailscale;

/// <summary>Parses <c>tailscale status --json</c> for node, service, and tailnet peer metadata.</summary>
public static class TailscaleStatusParser
{
    public const string RunningBackendState = "Running";
    private const string ServicePrefix = "svc:";
    private const string SelfPropertyName = "Self";
    private const string TagsPropertyName = "Tags";

    public static bool IsAuthenticated(string statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("BackendState", out var state)
                && state.ValueKind == JsonValueKind.String
                && state.GetString() == RunningBackendState;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Returns this node's ACL tags (e.g. <c>tag:ncf</c>) from <c>Self.Tags</c>, or empty if untagged.</summary>
    public static IReadOnlyList<string> GetNodeTags(string statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty(SelfPropertyName, out var self)
                || self.ValueKind != JsonValueKind.Object
                || !self.TryGetProperty(TagsPropertyName, out var tagsElement)
                || tagsElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var tags = new List<string>();
            foreach (var item in tagsElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && item.GetString()?.Trim() is { Length: > 0 } tag)
                {
                    tags.Add(tag);
                }
            }

            return tags;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Returns whether this node has at least one ACL tag assigned in <c>Self.Tags</c>.</summary>
    public static bool IsNodeTagged(string statusJson) => GetNodeTags(statusJson).Count > 0;

    /// <summary>Returns this node's MagicDNS name without trailing dot, or null if unknown.</summary>
    public static string? GetNodeDnsName(string statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(SelfPropertyName, out var self)
                && self.ValueKind == JsonValueKind.Object
                && self.TryGetProperty("DNSName", out var dns)
                && dns.ValueKind == JsonValueKind.String
                && dns.GetString() is { Length: > 0 } name)
            {
                return name.TrimEnd('.');
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>
    /// Builds the public hostname: the node name in Device Mode, or <c>&lt;service&gt;.&lt;tailnet&gt;</c> in Service Mode.
    /// </summary>
    public static string? GetServeHostName(string statusJson, string? serviceName)
    {
        var node = GetNodeDnsName(statusJson);
        if (node is null || string.IsNullOrWhiteSpace(serviceName))
        {
            return node;
        }

        var separator = node.IndexOf('.');
        var tailnetSuffix = separator >= 0 ? node[(separator + 1)..] : string.Empty;
        var shortName = serviceName.StartsWith(ServicePrefix, StringComparison.OrdinalIgnoreCase)
            ? serviceName[ServicePrefix.Length..]
            : serviceName;
        return tailnetSuffix.Length > 0 ? $"{shortName}.{tailnetSuffix}" : shortName;
    }

    /// <summary>Returns this node's primary IPv4 WireGuard address (100.x.y.z), or null if absent.</summary>
    public static string? GetTailscaleIpv4(string statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(SelfPropertyName, out var self)
                && self.ValueKind == JsonValueKind.Object
                && self.TryGetProperty("TailscaleIPs", out var ips)
                && ips.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ips.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        && IPAddress.TryParse(item.GetString(), out var address)
                        && address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return address.ToString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>Returns the tailnet domain suffix (e.g. <c>tail1234.ts.net</c>), or null if unknown.</summary>
    public static string? GetTailnetDomain(string statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("CurrentTailnet", out var ct)
                && ct.ValueKind == JsonValueKind.Object
                && ct.TryGetProperty("Name", out var name)
                && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 } tailnetName)
            {
                return tailnetName.TrimEnd('.');
            }
        }
        catch (JsonException)
        {
            // Fall back to node suffix parsing below
        }

        var node = GetNodeDnsName(statusJson);
        if (string.IsNullOrWhiteSpace(node))
        {
            return null;
        }

        var separator = node.IndexOf('.');
        return separator >= 0 && separator < node.Length - 1
            ? node[(separator + 1)..]
            : null;
    }

    /// <summary>
    /// Enumerates peers from <c>tailscale status --json</c>, sorting online peers first and alphabetically by hostname.
    /// </summary>
    public static IReadOnlyList<TailscalePeerInfo> GetPeers(string statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(statusJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("Peer", out var peersElement) ||
                peersElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var peers = new List<TailscalePeerInfo>();
            foreach (var property in peersElement.EnumerateObject())
            {
                var peerObj = property.Value;
                if (peerObj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var hostName = ReadStringProperty(peerObj, "HostName") ?? string.Empty;
                var rawDns = ReadStringProperty(peerObj, "DNSName") ?? string.Empty;
                var dnsName = rawDns.TrimEnd('.');
                var os = ReadStringProperty(peerObj, "OS") ?? string.Empty;
                var online = peerObj.TryGetProperty("Online", out var onlineProp) &&
                             onlineProp.ValueKind == JsonValueKind.True;

                var ips = new List<string>();
                if (peerObj.TryGetProperty("TailscaleIPs", out var ipsProp) && ipsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ipItem in ipsProp.EnumerateArray())
                    {
                        if (ipItem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ipItem.GetString()))
                        {
                            ips.Add(ipItem.GetString()!.Trim());
                        }
                    }
                }

                var preferredIp = ips.FirstOrDefault(static ip =>
                    IPAddress.TryParse(ip, out var addr) && addr.AddressFamily == AddressFamily.InterNetwork)
                    ?? ips.FirstOrDefault()
                    ?? string.Empty;

                var targetName = !string.IsNullOrWhiteSpace(dnsName)
                    ? dnsName
                    : (!string.IsNullOrWhiteSpace(hostName) ? hostName : preferredIp);

                if (string.IsNullOrWhiteSpace(targetName))
                {
                    continue;
                }

                peers.Add(new TailscalePeerInfo(
                    HostName: string.IsNullOrWhiteSpace(hostName) ? targetName : hostName,
                    DnsName: dnsName,
                    Os: os,
                    Online: online,
                    TailscaleIps: ips,
                    TargetName: targetName));
            }

            return peers
                .OrderByDescending(static p => p.Online)
                .ThenBy(static p => p.HostName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static p => p.DnsName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? ReadStringProperty(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;
}
