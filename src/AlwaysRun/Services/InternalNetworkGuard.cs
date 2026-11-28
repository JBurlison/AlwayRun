using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AlwaysRun.Services;

/// <summary>
/// Enforces internal/private-network-only isolation for the embedded Web UI:
/// - Only loopback and RFC 1918 / RFC 6598 / link-local / IPv6 ULA addresses may be bound.
/// - Wildcards (0.0.0.0, ::, *, +) and public/WAN IP addresses are always rejected.
/// - Incoming client IPs, Host headers, and mutating request Origins are verified to
///   block WAN access, DNS rebinding, and cross-site browser CSRF.
/// </summary>
public static class InternalNetworkGuard
{
    /// <summary>
    /// Returns true if <paramref name="address"/> is a loopback, RFC 1918 private LAN,
    /// RFC 6598 CGNAT/VPN, link-local, or IPv6 ULA address — never a public/WAN or wildcard IP.
    /// </summary>
    public static bool IsInternalIpAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.None) ||
            address.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] switch
            {
                127 => true,                                            // 127.0.0.0/8 (Loopback)
                10 => true,                                             // 10.0.0.0/8 (RFC 1918)
                172 => bytes[1] is >= 16 and <= 31,                     // 172.16.0.0/12 (RFC 1918)
                192 => bytes[1] == 168,                                 // 192.168.0.0/16 (RFC 1918)
                169 => bytes[1] == 254,                                 // 169.254.0.0/16 (Link-local)
                100 => bytes[1] is >= 64 and <= 127,                    // 100.64.0.0/10 (CGNAT / Tailscale)
                _ => false
            };
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback))
            {
                return true;
            }

            var bytes = address.GetAddressBytes();
            var isUniqueLocal = (bytes[0] & 0xFE) == 0xFC;              // fc00::/7
            var isLinkLocal = bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80; // fe80::/10
            return isUniqueLocal || isLinkLocal;
        }

        return false;
    }

    /// <summary>
    /// Parses a configured bind address and ensures it is a literal internal IP address
    /// (never a wildcard, hostname, or public IP).
    /// </summary>
    public static bool TryParseAllowedBindIp(string? raw, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed is "*" or "+" or "0.0.0.0" or "::" or "[::]")
        {
            return false;
        }

        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            trimmed = trimmed[1..^1];
        }

        if (!IPAddress.TryParse(trimmed, out var parsed))
        {
            return false;
        }

        if (parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }

        if (!IsInternalIpAddress(parsed))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    /// <summary>
    /// Discovers 127.0.0.1 and all active local private IPv4 addresses (RFC 1918 and
    /// RFC 6598/Tailscale) on operational network interfaces, excluding public/WAN and APIPA IPs.
    /// </summary>
    public static IReadOnlyList<IPAddress> DiscoverLocalInternalIpv4Addresses()
    {
        var result = new List<IPAddress> { IPAddress.Loopback };
        var seen = new HashSet<IPAddress> { IPAddress.Loopback };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                foreach (var unicast in props.UnicastAddresses)
                {
                    var ip = unicast.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    // Exclude APIPA (169.254.x.x) from automatic binding while keeping
                    // RFC 1918 and RFC 6598/VPN private addresses.
                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }

                    if (IsInternalIpAddress(ip) && seen.Add(ip))
                    {
                        result.Add(ip);
                    }
                }
            }
        }
        catch
        {
            // Fall back to loopback only if NIC enumeration fails.
        }

        return result;
    }

    /// <summary>
    /// Resolves the final list of internal IP addresses to bind. If explicit addresses are
    /// configured, only valid internal IPs from that list are returned; otherwise active local
    /// internal IPv4 addresses are discovered automatically.
    /// </summary>
    public static IReadOnlyList<IPAddress> ResolveBindAddresses(
        IReadOnlyList<string>? configuredAddresses,
        Func<IReadOnlyList<IPAddress>>? localDiscovery = null,
        Action<string>? onWarning = null)
    {
        if (configuredAddresses is null || configuredAddresses.Count == 0)
        {
            return (localDiscovery ?? DiscoverLocalInternalIpv4Addresses)();
        }

        var result = new List<IPAddress>();
        var seen = new HashSet<IPAddress>();

        foreach (var raw in configuredAddresses)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (TryParseAllowedBindIp(raw, out var ip) && ip is not null)
            {
                if (seen.Add(ip))
                {
                    result.Add(ip);
                }
            }
            else
            {
                onWarning?.Invoke($"Rejected non-internal or invalid Web UI bind address: '{raw}'");
            }
        }

        return result;
    }

    /// <summary>
    /// Formats an HttpListener prefix for an internal IP address and port.
    /// </summary>
    public static string FormatListenerPrefix(IPAddress address, int port) =>
        address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"http://[{address}]:{port}/"
            : $"http://{address}:{port}/";

    /// <summary>
    /// Formats a clickable browser URL for an internal IP address and port.
    /// </summary>
    public static string FormatDisplayUrl(IPAddress address, int port) =>
        address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"http://[{address}]:{port}"
            : $"http://{address}:{port}";

    /// <summary>
    /// Builds the set of allowed Host/Origin hostnames for DNS-rebinding and CSRF defense.
    /// </summary>
    public static HashSet<string> BuildAllowedHosts(IEnumerable<IPAddress> boundAddresses, string? machineName = null)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "127.0.0.1",
            "::1"
        };

        var host = machineName ?? Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(host))
        {
            allowed.Add(host);
            allowed.Add($"{host}.local");
        }

        foreach (var ip in boundAddresses)
        {
            allowed.Add(ip.ToString());
        }

        return allowed;
    }

    /// <summary>
    /// Validates the HTTP Host header against allowed internal hosts to block DNS rebinding.
    /// </summary>
    public static bool IsAllowedHostHeader(string? hostHeader, IReadOnlySet<string> allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        var host = ExtractHost(hostHeader);
        return !string.IsNullOrEmpty(host) && allowedHosts.Contains(host);
    }

    /// <summary>
    /// Validates Origin and Sec-Fetch-Site headers on mutating requests (POST/PUT/DELETE)
    /// to block cross-site CSRF from external web pages while preserving same-origin browser
    /// requests and local CLI/API clients.
    /// </summary>
    public static bool IsAllowedMutationOrigin(
        string? originHeader,
        string? secFetchSite,
        IReadOnlySet<string> allowedHosts)
    {
        if (!string.IsNullOrWhiteSpace(secFetchSite) &&
            string.Equals(secFetchSite.Trim(), "cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(originHeader))
        {
            return true;
        }

        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var originUri))
        {
            return false;
        }

        if (originUri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var originHost = originUri.Host.Trim('[', ']');
        return allowedHosts.Contains(originHost);
    }

    private static string ExtractHost(string hostHeader)
    {
        var trimmed = hostHeader.Trim();
        if (trimmed.StartsWith('['))
        {
            var closingBracket = trimmed.IndexOf(']');
            return closingBracket > 1 ? trimmed[1..closingBracket] : string.Empty;
        }

        var colonIndex = trimmed.IndexOf(':');
        return colonIndex >= 0 ? trimmed[..colonIndex] : trimmed;
    }
}
