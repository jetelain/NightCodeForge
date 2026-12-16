using System.Net;
using System.Net.Sockets;

namespace NightCodeForge.Core.Security;

/// <summary>
/// Classifies HTTP/HTTPS endpoints as loopback or private/local-network endpoints
/// where unauthenticated OpenAI-compatible inference servers (LM Studio, vLLM, LocalAI)
/// are permitted when reachable without an API key.
/// </summary>
public static class PrivateNetworkEndpointClassifier
{
    private const string LocalhostHost = "localhost";
    private const string LocalhostSuffix = ".localhost";
    private const string HostDockerInternal = "host.docker.internal";
    private const string GatewayDockerInternal = "gateway.docker.internal";
    private static readonly string[] LocalDomainSuffixes =
    [
        ".local",
        ".lan",
        ".internal",
        ".home.arpa"
    ];

    public static bool IsLoopbackOrPrivateNetworkUri(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true })
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsLoopbackOrPrivateNetworkHost(uri.DnsSafeHost);
    }

    public static bool IsLoopbackOrPrivateNetworkHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var normalized = host.Trim().Trim('[', ']').TrimEnd('.');
        if (normalized.Length == 0)
        {
            return false;
        }

        if (string.Equals(normalized, LocalhostHost, StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(LocalhostSuffix, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, HostDockerInternal, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, GatewayDockerInternal, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(normalized, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                var b0 = bytes[0];
                var b1 = bytes[1];

                // 10.0.0.0/8 (RFC1918)
                if (b0 == 10)
                {
                    return true;
                }

                // 172.16.0.0/12 (RFC1918)
                if (b0 == 172 && b1 is >= 16 and <= 31)
                {
                    return true;
                }

                // 192.168.0.0/16 (RFC1918)
                if (b0 == 192 && b1 == 168)
                {
                    return true;
                }

                // 169.254.0.0/16 (Link-local)
                if (b0 == 169 && b1 == 254)
                {
                    return true;
                }

                // 100.64.0.0/10 (Carrier-grade NAT / Tailscale)
                if (b0 == 100 && b1 is >= 64 and <= 127)
                {
                    return true;
                }

                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal)
                {
                    return true;
                }

                // fc00::/7 (Unique Local Addresses)
                var bytes = ip.GetAddressBytes();
                return (bytes[0] & 0xFE) == 0xFC;
            }

            return false;
        }

        // Single-label DNS hostnames (no dots) or known local domain suffixes
        if (!normalized.Contains('.', StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var suffix in LocalDomainSuffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
