namespace MultiDnstt.Core.Configuration;

public enum ResolverAssignmentMode
{
    Manual = 0,
    Evenly = 1,
    Randomly = 2,
}

/// <summary>How the SSH session authenticates.</summary>
public enum SshAuthMode
{
    Password = 0,
    PrivateKey = 1,
    PasswordAndKey = 2,
}

/// <summary>Round-robin is the default strategy; the others are selectable in the GUI.</summary>
public enum LoadBalancingStrategy
{
    RoundRobin = 0,
    LeastConnections = 1,
    Random = 2,
}

/// <summary>How Windows routing is configured once the tunnel is up.</summary>
public enum TunnelMode
{
    /// <summary>All IPv4 traffic is routed through Wintun.</summary>
    FullTunnel = 0,

    /// <summary>Only the configured CIDR list is routed through Wintun.</summary>
    SplitTunnel = 1,

    /// <summary>Only the SOCKS5 endpoint is exposed; Windows routing is untouched.</summary>
    SocksOnly = 2,
}

/// <summary>IPv6 handling. IPv6 leaks are a common failure mode for DNS tunnels.</summary>
public enum Ipv6Mode
{
    /// <summary>Block outbound IPv6 while routed mode is active.</summary>
    Block = 0,

    /// <summary>Route IPv6 default traffic through the Wintun adapter.</summary>
    Tunnel = 1,

    /// <summary>Leave IPv6 configuration untouched.</summary>
    Allow = 2,
}

public static class CloneLimits
{
    public const int Default = 8;
    public const int Minimum = 1;
    public const int Maximum = 64;

    public static int Clamp(int value) => Math.Clamp(value, Minimum, Maximum);
}

/// <summary>DNSTT tunnel settings. See `dnstt-client -h` for the supported arguments.</summary>
public sealed record DnsttSettings
{
    /// <summary>DNSTT domain (the `DOMAIN` positional argument), e.g. `t.example.com`.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>UDP DNS resolver in host:port form, e.g. `8.8.8.8:53`.</summary>
    public string ResolverAddress { get; set; } = "8.8.8.8:53";

    /// <summary>Server public key as 64 hex digits (-pubkey). Takes precedence over <see cref="PublicKeyFile"/>.</summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>Path to a file containing the server public key (-pubkey-file).</summary>
    public string PublicKeyFile { get; set; } = string.Empty;
}

public sealed record SshSettings
{
    /// <summary>SSH server host or IP as reachable from the far end of the DNSTT tunnel.</summary>
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 22;

    public string Username { get; set; } = string.Empty;

    /// <summary>May be stored DPAPI-protected as `enc:<base64>`.</summary>
    public string Password { get; set; } = string.Empty;

    public SshAuthMode AuthMode { get; set; } = SshAuthMode.Password;

    /// <summary>Optional path to an OpenSSH private key.</summary>
    public string PrivateKeyFile { get; set; } = string.Empty;

    /// <summary>Optional passphrase for <see cref="PrivateKeyFile"/>, may be `enc:` protected.</summary>
    public string PrivateKeyPassphrase { get; set; } = string.Empty;

    public int KeepAliveSeconds { get; set; } = 15;

    /// <summary>Optional OpenSSH SHA256 fingerprint of the provider's SSH host key.</summary>
    public string HostKeyFingerprint { get; set; } = string.Empty;

    // Do not include credentials in the record's string representation.
    public override string ToString() => $"{Username}@{Host}:{Port}";
}

public sealed class PortSettings
{
    public const int CentralSocksPort = 10808;

    /// <summary>First local port used by dnstt-client (one port per clone).</summary>
    public int DnsttLocalPortBase { get; set; } = 20000;

    /// <summary>First SOCKS5 port used by the per-clone SSH dynamic forward (one port per clone).</summary>
    public int CloneSocksPortBase { get; set; } = 30000;

    /// <summary>Central SOCKS5 load balancer port. Fixed to 10808 by project requirement.</summary>
    public int LoadBalancerPort { get; set; } = CentralSocksPort;
}

public sealed class LoadBalancerSettings
{
    public LoadBalancingStrategy Strategy { get; set; } = LoadBalancingStrategy.RoundRobin;

    public int MaxConnections { get; set; } = 2048;

    /// <summary>Time allowed for local SOCKS5 negotiation.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 10;

    public int IdleTimeoutSeconds { get; set; } = 300;

    /// <summary>How many healthy endpoints may be tried before a new client session is rejected.</summary>
    public int UpstreamRetries { get; set; } = 2;
}

public sealed class TimeoutSettings
{
    /// <summary>Time allowed for transport startup or for opening an SSH TCP forwarding channel.</summary>
    public int ConnectionTimeoutSeconds { get; set; } = 30;

    public int ReconnectIntervalSeconds { get; set; } = 5;

    public int MaxBackoffSeconds { get; set; } = 60;

    public int HealthIntervalSeconds { get; set; } = 10;

    public int TunnelReadyTimeoutSeconds { get; set; } = 45;

    /// <summary>Consecutive health failures before an unhealthy clone is restarted.</summary>
    public int HealthFailureThreshold { get; set; } = 2;
}

public sealed class NetworkSettings
{
    public TunnelMode Mode { get; set; } = TunnelMode.FullTunnel;

    public int Mtu { get; set; } = 1400;

    /// <summary>IPv4 address assigned to the Wintun adapter.</summary>
    public string TunnelAddress { get; set; } = "10.66.0.2";

    public int TunnelPrefixLength { get; set; } = 24;

    /// <summary>IPv4 next hop used for routes installed on the layer-3 Wintun interface.</summary>
    public string TunnelGateway { get; set; } = "10.66.0.1";

    public List<string> TunnelDnsServers { get; set; } = new() { "1.1.1.1", "8.8.8.8" };

    /// <summary>CIDR list used when <see cref="Mode"/> is <see cref="TunnelMode.SplitTunnel"/>.</summary>
    public List<string> SplitRoutes { get; set; } = new();

    /// <summary>Reachable TCP destination used to verify forwarding. Must be inside a split route in split mode.</summary>
    public string VerificationAddress { get; set; } = "1.1.1.1";

    public int VerificationPort { get; set; } = 443;

    public Ipv6Mode Ipv6 { get; set; } = Ipv6Mode.Block;

    /// <summary>Legacy profile field. Routed mode always prevents DNSTT transport loops.</summary>
    public bool PreventRoutingLoops { get; set; } = true;
}

public sealed class HevSocks5TunnelSettings
{
    public string LogLevel { get; set; } = "info";
}

public sealed record ResolverSettings(string Address);

public sealed record ResolverListSettings
{
    public ResolverAssignmentMode Mode { get; set; } = ResolverAssignmentMode.Manual;

    public string[] Addresses { get; set; } = [];

    internal string? AddressForClone(int id)
    {
        if (Mode == ResolverAssignmentMode.Manual || Addresses.Length == 0)
        {
            return null;
        }

        return Addresses[id % Addresses.Length]?.Trim() ?? string.Empty;
    }
}

public sealed class CloneSettings
{
    public DnsttSettings? Dnstt { get; set; }

    public SshSettings? Ssh { get; set; }

    /// <summary>Overrides only the resolver, leaving the other DNSTT fields inherited.</summary>
    public ResolverSettings? Resolver { get; set; }
}

/// <summary>A complete, user editable configuration set. Profiles are stored as JSON files.</summary>
public sealed class Profile
{
    public string Name { get; set; } = "Default";

    public int CloneCount { get; set; } = CloneLimits.Default;

    public DnsttSettings Dnstt { get; set; } = new();

    /// <summary>Optional profile-wide assignment of DNSTT resolvers to clones.</summary>
    public ResolverListSettings ResolverList { get; set; } = new()
    {
        Addresses = ["208.67.222.222:53", "10.159.83.26:53", "10.159.83.25:53", "8.8.8.8:53", "10.238.56.108:53"],
    };

    public SshSettings Ssh { get; set; } = new();

    public PortSettings Ports { get; set; } = new();

    public LoadBalancerSettings LoadBalancer { get; set; } = new();

    public TimeoutSettings Timeouts { get; set; } = new();

    public NetworkSettings Network { get; set; } = new();

    public HevSocks5TunnelSettings HevSocks5Tunnel { get; set; } = new();

    /// <summary>Optional settings keyed by zero-based clone ID. Omitted sections inherit the profile defaults.</summary>
    public Dictionary<int, CloneSettings> CloneOverrides { get; set; } = new();

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime ModifiedUtc { get; set; } = DateTime.UtcNow;

    public Profile DeepClone()
    {
        var clone = (Profile)MemberwiseClone();
        clone.Dnstt = Dnstt with { };
        clone.ResolverList = ResolverList with { Addresses = [.. ResolverList.Addresses] };
        clone.Ssh = Ssh with { };
        clone.Ports = Copy(Ports);
        clone.LoadBalancer = Copy(LoadBalancer);
        clone.Timeouts = Copy(Timeouts);
        clone.Network = Copy(Network);
        clone.HevSocks5Tunnel = Copy(HevSocks5Tunnel);
        clone.Network.TunnelDnsServers = new List<string>(Network.TunnelDnsServers);
        clone.Network.SplitRoutes = new List<string>(Network.SplitRoutes);
        clone.CloneOverrides = CloneOverrides.ToDictionary(pair => pair.Key, pair => new CloneSettings
        {
            Dnstt = pair.Value.Dnstt is { } dnstt ? dnstt with { } : null,
            Ssh = pair.Value.Ssh is { } ssh ? ssh with { } : null,
            Resolver = pair.Value.Resolver,
        });
        return clone;
    }

    internal Profile ForClone(int id, Profile? endpointSource = null)
    {
        var clone = (Profile)MemberwiseClone();
        endpointSource ??= this;
        var overrides = endpointSource.CloneOverrides.GetValueOrDefault(id);
        clone.Dnstt = (overrides?.Dnstt ?? endpointSource.Dnstt) with { };
        // Use the connection's resolver list even when loading saved edits to an individual clone.
        if ((ResolverList.AddressForClone(id) ?? overrides?.Resolver?.Address) is { } address)
        {
            clone.Dnstt.ResolverAddress = address;
        }
        clone.Ssh = (overrides?.Ssh ?? endpointSource.Ssh) with { };
        return clone;
    }

    public void ApplyResolverToAll(string address)
    {
        Dnstt.ResolverAddress = address;
        for (var id = 0; id < CloneCount; id++)
        {
            if (!CloneOverrides.TryGetValue(id, out var settings)) { continue; }
            settings.Resolver = null;
            if (settings.Dnstt is { } transport)
            {
                transport.ResolverAddress = address;
            }
            else if (settings.Ssh is null)
            {
                CloneOverrides.Remove(id);
            }
        }
    }

    internal IEnumerable<SshSettings> AllSshSettings()
    {
        yield return Ssh;
        foreach (var settings in CloneOverrides.Values)
        {
            if (settings.Ssh is { } ssh)
            {
                yield return ssh;
            }
        }
    }

    private static T Copy<T>(T value) where T : class, new()
    {
        var clone = new T();
        foreach (var property in typeof(T).GetProperties())
        {
            property.SetValue(clone, property.GetValue(value));
        }

        return clone;
    }
}

/// <summary>Lightweight row shown in the profile list; never contains secrets.</summary>
public sealed record ProfileSummary(string Name, int CloneCount, string SshHost, DateTime ModifiedUtc);

public sealed record ProfileJoinSource(string Name, int CloneCount);

public sealed record ValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static ValidationResult Success { get; } = new(true, Array.Empty<string>());

    public static ValidationResult Failure(params string[] errors) => new(false, errors);

    public static ValidationResult Failure(IEnumerable<string> errors) => new(false, errors.ToList());
}
