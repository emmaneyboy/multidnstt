using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace MultiDnstt.Core.Configuration;

/// <summary>Validates a profile before it is used to start clones.</summary>
public static class ProfileValidator
{
    private static readonly Regex HexKey = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);
    private static readonly Regex HostKey = new(@"^SHA256:[A-Za-z0-9+/]{43}=?$", RegexOptions.Compiled);

    public static ValidationResult Validate(Profile profile)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            errors.Add("Profile name is required.");
        }

        if (profile.CloneCount < CloneLimits.Minimum || profile.CloneCount > CloneLimits.Maximum)
        {
            errors.Add($"Clone count must be between {CloneLimits.Minimum} and {CloneLimits.Maximum}.");
        }

        ValidateResolverList(profile.ResolverList, errors);
        var validateManualResolvers = profile.ResolverList.Mode == ResolverAssignmentMode.Manual;
        var transports = new HashSet<DnsttSettings>();
        var credentials = new HashSet<SshSettings>();
        for (var id = 0; id < CloneLimits.Clamp(profile.CloneCount); id++)
        {
            var clone = profile.ForClone(id);
            var cloneErrors = new List<string>();
            ValidateEndpoint(transports.Add(clone.Dnstt) ? clone.Dnstt : null, credentials.Add(clone.Ssh) ? clone.Ssh : null,
                cloneErrors, validateManualResolvers);
            errors.AddRange(cloneErrors.Select(error => $"Clone #{id}: {error}"));
        }

        foreach (var id in profile.CloneOverrides.Keys)
        {
            if (id is < 0 or >= CloneLimits.Maximum)
            {
                errors.Add($"Clone override index {id} is outside 0–{CloneLimits.Maximum - 1}.");
            }
        }

        ValidatePorts(profile.Ports, profile.CloneCount, errors);

        var lb = profile.LoadBalancer;
        if (lb.MaxConnections < 1 || lb.ConnectTimeoutSeconds is < 1 or > 86400 ||
            lb.IdleTimeoutSeconds is < 1 or > 86400 || lb.UpstreamRetries < 1 || !Enum.IsDefined(lb.Strategy))
        {
            errors.Add("Check the load balancer strategy, connection limit, timeouts and retries (timeouts: 1–86400 seconds).");
        }

        var t = profile.Timeouts;
        if (t.ConnectionTimeoutSeconds is < 1 or > 86400 || t.ReconnectIntervalSeconds < 1 ||
            t.MaxBackoffSeconds < t.ReconnectIntervalSeconds || t.MaxBackoffSeconds > 86400 ||
            t.HealthIntervalSeconds is < 1 or > 86400 || t.TunnelReadyTimeoutSeconds is < 1 or > 86400 ||
            t.HealthFailureThreshold < 1)
        {
            errors.Add("Check the reconnect, backoff and health settings (timeouts: 1–86400 seconds).");
        }

        ValidateNetwork(profile.Network, errors);
        if (profile.HevSocks5Tunnel.LogLevel is not ("debug" or "info" or "warn" or "error"))
        {
            errors.Add("hev-socks5-tunnel log level must be one of debug, info, warn or error.");
        }

        return errors.Count == 0 ? ValidationResult.Success : ValidationResult.Failure(errors);
    }

    internal static void ValidatePorts(PortSettings ports, int count, List<string> errors)
    {
        if (ports.LoadBalancerPort != PortSettings.CentralSocksPort)
        {
            errors.Add($"The load balancer port is fixed to {PortSettings.CentralSocksPort}.");
        }

        ValidatePortRange(ports.DnsttLocalPortBase, count, "DNSTT local port base", errors);
        ValidatePortRange(ports.CloneSocksPortBase, count, "Clone SOCKS5 port base", errors);

        var dnsttEnd = (long)ports.DnsttLocalPortBase + count - 1;
        var socksEnd = (long)ports.CloneSocksPortBase + count - 1;
        if (ports.DnsttLocalPortBase <= socksEnd && ports.CloneSocksPortBase <= dnsttEnd)
        {
            errors.Add("DNSTT local port range and clone SOCKS5 port range must not overlap.");
        }

        if ((PortSettings.CentralSocksPort >= ports.DnsttLocalPortBase && PortSettings.CentralSocksPort <= dnsttEnd) ||
            (PortSettings.CentralSocksPort >= ports.CloneSocksPortBase && PortSettings.CentralSocksPort <= socksEnd))
        {
            errors.Add("Load balancer port collides with a clone port range.");
        }
    }

    private static void ValidateResolverList(ResolverListSettings list, List<string> errors)
    {
        if (list.Mode == ResolverAssignmentMode.Manual)
        {
            return;
        }

        if (!Enum.IsDefined(list.Mode))
        {
            errors.Add("Select Manual, Evenly or Randomly for resolver assignment.");
            return;
        }

        if (list.Addresses.Length == 0)
        {
            errors.Add("Add at least one address to the resolver list.");
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < list.Addresses.Length; i++)
        {
            var address = list.Addresses[i]?.Trim() ?? string.Empty;
            if (ResolverError(address) is { } error)
            {
                errors.Add($"Resolver list entry #{i + 1}: {error}");
            }
            else if (!seen.Add(address))
            {
                errors.Add($"Resolver list entry #{i + 1} repeats '{address}'.");
            }
        }
    }

    internal static void ValidateEndpoint(DnsttSettings? dnstt, SshSettings? ssh, List<string> errors, bool validateResolver = true)
    {
        if (dnstt is not null)
        {
            ValidateDnstt(dnstt, errors, validateResolver);
        }

        if (ssh is not null)
        {
            ValidateSsh(ssh, errors);
        }
    }

    private static void ValidateDnstt(DnsttSettings d, List<string> errors, bool validateResolver)
    {
        if (string.IsNullOrWhiteSpace(d.Domain))
        {
            errors.Add("DNSTT domain is required.");
        }

        if (validateResolver && ResolverError(d.ResolverAddress) is { } resolverError)
        {
            errors.Add(resolverError);
        }

        if (string.IsNullOrWhiteSpace(d.PublicKey) && string.IsNullOrWhiteSpace(d.PublicKeyFile))
        {
            errors.Add("DNSTT server public key (-pubkey) or public key file (-pubkey-file) is required.");
        }
        else if (!string.IsNullOrWhiteSpace(d.PublicKey) && !HexKey.IsMatch(d.PublicKey.Trim()))
        {
            errors.Add("DNSTT public key must be exactly 64 hexadecimal digits.");
        }
    }

    public static string? ResolverError(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return "UDP DNS resolver address is required.";
        }

        return TryParseHostPort(address.Trim(), out _, out _) ? null
            : "UDP resolver must be in host:port form, for example 8.8.8.8:53.";
    }

    private static void ValidateSsh(SshSettings s, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(s.Host))
        {
            errors.Add("SSH host is required.");
        }

        if (s.Port is < 1 or > 65535)
        {
            errors.Add("SSH port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(s.Username))
        {
            errors.Add("SSH username is required.");
        }

        if (!Enum.IsDefined(s.AuthMode))
        {
            errors.Add("Select a supported SSH authentication mode.");
        }

        if (!string.IsNullOrWhiteSpace(s.HostKeyFingerprint) && !HostKey.IsMatch(s.HostKeyFingerprint.Trim()))
        {
            errors.Add("SSH host-key fingerprint must be an OpenSSH SHA256 fingerprint.");
        }

        var usesPassword = s.AuthMode is SshAuthMode.Password or SshAuthMode.PasswordAndKey;
        var usesKey = s.AuthMode is SshAuthMode.PrivateKey or SshAuthMode.PasswordAndKey;
        if (usesPassword && string.IsNullOrEmpty(s.Password))
        {
            errors.Add("SSH password is required for the selected authentication mode.");
        }

        if (usesKey && string.IsNullOrWhiteSpace(s.PrivateKeyFile))
        {
            errors.Add("SSH private key file is required for the selected authentication mode.");
        }

    }

    private static void ValidateNetwork(NetworkSettings n, List<string> errors)
    {
        if (!Enum.IsDefined(n.Mode) || !Enum.IsDefined(n.Ipv6))
        {
            errors.Add("Select a supported routing mode and IPv6 policy.");
        }

        if (!IPAddress.TryParse(n.VerificationAddress, out var probe) || n.VerificationPort is < 1 or > 65535)
        {
            errors.Add("Forwarding verification requires an IP address and a TCP port from 1 to 65535.");
        }

        if (n.Mode == TunnelMode.SocksOnly)
        {
            return;
        }

        if (n.Mtu is < 576 or > 9000)
        {
            errors.Add("MTU must be between 576 and 9000.");
        }

        if (n.Ipv6 == Ipv6Mode.Tunnel && n.Mtu < 1280)
        {
            errors.Add("IPv6 tunneling requires an MTU of at least 1280.");
        }

        if (!IPAddress.TryParse(n.TunnelAddress, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            errors.Add("Tunnel adapter address must be a valid IPv4 address.");
        }

        if (n.TunnelPrefixLength is < 1 or > 32)
        {
            errors.Add("Tunnel prefix length must be between 1 and 32.");
        }

        if (!IPAddress.TryParse(n.TunnelGateway, out var gateway) || gateway.AddressFamily != AddressFamily.InterNetwork)
        {
            errors.Add("The tunnel gateway must be an IPv4 address (0.0.0.0 for on-link).");
        }
        else if (!gateway.Equals(IPAddress.Any) && address?.AddressFamily == AddressFamily.InterNetwork &&
                 n.TunnelPrefixLength is >= 1 and <= 32 && !SameIpv4Subnet(address, gateway, n.TunnelPrefixLength))
        {
            errors.Add("The tunnel gateway must be in the adapter's subnet, or 0.0.0.0 for on-link.");
        }

        foreach (var server in n.TunnelDnsServers)
        {
            if (!IPAddress.TryParse(server, out _))
            {
                errors.Add($"Tunnel DNS server '{server}' is not a valid IP address.");
            }
        }

        if (n.Mode == TunnelMode.SplitTunnel && n.SplitRoutes.Count == 0)
        {
            errors.Add("Split-tunnel mode requires at least one CIDR route.");
        }

        var splitNetworks = new List<IPNetwork>();
        foreach (var cidr in n.Mode == TunnelMode.SplitTunnel ? n.SplitRoutes : [])
        {
            if (!IPNetwork.TryParse(cidr, out var range) ||
                (range.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 && n.Ipv6 != Ipv6Mode.Tunnel))
            {
                errors.Add($"Split route '{cidr}' needs a canonical CIDR block and IPv6 Tunnel mode for IPv6 routes.");
            }
            else
            {
                splitNetworks.Add(range);
            }
        }

        if (probe is not null && (IPAddress.IsLoopback(probe) || probe.Equals(address) || probe.IsIPv4MappedToIPv6 ||
            (probe.AddressFamily == AddressFamily.InterNetworkV6 && n.Ipv6 != Ipv6Mode.Tunnel)))
        {
            errors.Add("The verification address must be reachable through Wintun; IPv6 addresses require IPv6 Tunnel mode.");
        }

        if (n.Mode == TunnelMode.SplitTunnel && probe is not null && !splitNetworks.Any(range => range.Contains(probe)))
        {
            errors.Add("The verification address must be covered by a configured split route.");
        }
    }

    private static bool SameIpv4Subnet(IPAddress first, IPAddress second, int prefixLength)
    {
        var hostBits = 32 - prefixLength;
        return (BinaryPrimitives.ReadUInt32BigEndian(first.GetAddressBytes()) >> hostBits) ==
            (BinaryPrimitives.ReadUInt32BigEndian(second.GetAddressBytes()) >> hostBits);
    }

    private static void ValidatePortRange(int start, int count, string label, List<string> errors)
    {
        if (start is < 1 or > 65535)
        {
            errors.Add($"{label} must be between 1 and 65535.");
            return;
        }

        if ((long)start + count - 1 > 65535)
        {
            errors.Add($"{label} plus {count} clones exceeds the valid port range.");
        }
    }

    public static bool TryParseHostPort(string value, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var index = value.LastIndexOf(':');
        if (index <= 0 || index == value.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(value[(index + 1)..], out var parsedPort) || parsedPort is < 1 or > 65535)
        {
            return false;
        }

        var parsedHost = value[..index];
        if (parsedHost.StartsWith('[') && parsedHost.EndsWith(']'))
        {
            parsedHost = parsedHost[1..^1];
        }
        else if (parsedHost.Contains(':'))
        {
            return false; // DNSTT requires brackets around IPv6 literals with a port.
        }

        if (Uri.CheckHostName(parsedHost) == UriHostNameType.Unknown)
        {
            return false;
        }

        host = parsedHost;
        port = parsedPort;
        return true;
    }

}
