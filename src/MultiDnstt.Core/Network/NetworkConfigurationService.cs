using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Proxy;
using MultiDnstt.Core.Services;

namespace MultiDnstt.Core.Network;

public sealed record NetworkVerification(bool RoutedThroughTunnel, bool DnsWorking, string Detail, bool RouteNeedsRepair = false)
{
    public bool Success => RoutedThroughTunnel && DnsWorking;
}

public interface INetworkConfigurationService
{
    bool IsApplied { get; }
    bool HasPendingChanges { get; }
    bool ResolverRoutesBlocked { get; }
    string AdapterName { get; }
    Task ApplyAsync(Profile profile, WintunDevice device, WintunAdapter adapter, CancellationToken cancellationToken,
        Func<IEnumerable<DnsttSettings>>? currentTransports = null);
    Task EnsureResolverAsync(Profile profile, CancellationToken cancellationToken);
    Task RestoreIfPendingAsync(CancellationToken cancellationToken);
    Task<NetworkVerification> VerifyAsync(CancellationToken cancellationToken);
}

public sealed class NetworkConfigurationService(IProcessRunner runner, ILogService log,
    IConfigurationService configuration, IHevSocks5TunnelService hev, IWintunService wintun,
    IBinaryLocator binaries, ISocksLoadBalancer balancer) : INetworkConfigurationService
{
    private const string TunnelAddress6 = "fd66:66::2";
    internal const string DnsProbeName = "example.com";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly ConditionalWeakTable<DnsttSettings, IPAddress[]> _preparedResolvers = new();
    private volatile AppliedNetwork? _applied;
    private DnsRelay? _relay;

    private string StatePath => Path.Combine(configuration.RootDirectory, "network-state.json");
    public bool IsApplied => _applied is not null;
    public bool HasPendingChanges => File.Exists(StatePath);
    public bool ResolverRoutesBlocked
    {
        get
        {
            if (_applied is not { } active)
            {
                return false;
            }
            var addresses = active.Transports().Select(ResolverHost).Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(host => active.Pins.GetValueOrDefault(host) ?? []).Distinct().ToArray();
            return addresses.Length > 0 && !addresses.Any(address => HasPhysicalRoute(address, active.Adapter));
        }
    }
    public string AdapterName => _applied?.Adapter.Name ?? string.Empty;

    private sealed record AppliedNetwork(NetworkState State, Profile Profile, DnsRelay? Relay,
        Dictionary<string, IPAddress[]> Pins, Func<IEnumerable<DnsttSettings>> Transports)
    {
        public WintunAdapter Adapter => State.Adapter;
    }
    private sealed record BypassRoute(string DestinationPrefix, uint InterfaceIndex, Guid InterfaceId, string NextHop);
    private sealed record NetworkSnapshot(string[] ResolverAddresses, BypassRoute[] BypassRoutes,
        JsonElement DefaultRoutes, JsonElement DnsServers);
    private sealed record NetworkState(int Version, Guid Owner, WintunAdapter Adapter, NetworkSnapshot Original,
        string[] TunnelRoutes, string[] DnsNamespaces, int BypassMetric, bool BlockIpv6);

    public async Task ApplyAsync(Profile profile, WintunDevice device, WintunAdapter adapter, CancellationToken cancellationToken,
        Func<IEnumerable<DnsttSettings>>? currentTransports = null)
    {
        if (currentTransports is null)
        {
            var transports = Enumerable.Range(0, profile.CloneCount).Select(id => profile.ForClone(id).Dnstt)
                .DistinctBy(ResolverHost, StringComparer.OrdinalIgnoreCase).ToArray();
            await Task.WhenAll(transports.Select(async transport => _preparedResolvers.AddOrUpdate(transport,
                await ResolveResolverAsync(profile, ResolverHost(transport), cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
            currentTransports = () => transports;
        }

        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasPendingChanges)
            {
                throw new InvalidOperationException("Restore the pending Windows network changes before starting routed mode.");
            }

            var network = profile.Network;
            // Clones prepare their own hostnames before launching. Pending lookups can add their routes after this setup.
            var pins = CollectPreparedResolvers(profile, currentTransports());
            var resolverAddresses = pins.Values.SelectMany(ips => ips).Where(ip => !IPAddress.IsLoopback(ip)).Distinct().ToArray();
            var dns = network.TunnelDnsServers.Select(IPAddress.Parse).ToArray();
            string[] dnsNamespaces = dns.Length > 0 ? ["."] : pins.Keys.Where(IsHostname).ToArray();
            var captured = await RunScriptAsync(CaptureScript, new
            {
                Adapter = adapter, Resolvers = resolverAddresses.Select(address => address.ToString()).ToArray(), DnsNamespaces = dnsNamespaces,
                KeepWindowsDns = dns.Length == 0, BlockIpv6 = network.Ipv6 == Ipv6Mode.Block,
            }, cancellationToken).ConfigureAwait(false);
            var snapshot = JsonSerializer.Deserialize<NetworkSnapshot>(captured, Json)
                           ?? throw new IOException("Windows did not return a network snapshot.");
            var reachable = snapshot.ResolverAddresses.Select(IPAddress.Parse).ToHashSet();
            foreach (var (host, addresses) in pins.ToArray())
            {
                var usable = addresses.Where(ip => IPAddress.IsLoopback(ip) || reachable.Contains(ip)).ToArray();
                if (usable.Length == 0) { pins.Remove(host); }
                else { pins[host] = usable; }
            }
            if (dns.Length == 0) { dnsNamespaces = pins.Keys.Where(IsHostname).ToArray(); }

            var transport = Path.GetFullPath(binaries.Resolve(BinaryKind.DnsttClient));
            var state = new NetworkState(2, device.DeviceId, adapter, snapshot, GetRoutes(network), dnsNamespaces,
                Random.Shared.Next(50000, 65000), network.Ipv6 == Ipv6Mode.Block);
            cancellationToken.ThrowIfCancellationRequested();
            WriteState(state);
            if (dnsNamespaces.Length > 0)
            {
                _relay = new DnsRelay(PortSettings.CentralSocksPort, dns, pins, log);
            }

            // Finish the bounded apply command before rollback so they cannot race on cancellation.
            await RunScriptAsync(ApplyScript, new
            {
                State = state, DnsttExecutable = transport, snapshot.BypassRoutes, snapshot.ResolverAddresses, DnsNamespaces = dnsNamespaces,
                Address = IPAddress.Parse(network.TunnelAddress).ToString(), network.TunnelPrefixLength,
                Gateway = IPAddress.Parse(network.TunnelGateway).ToString(), network.Mtu,
                Address6 = network.Ipv6 == Ipv6Mode.Tunnel ? TunnelAddress6 : string.Empty,
            }, CancellationToken.None).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            _applied = new AppliedNetwork(state, profile, _relay, pins, currentTransports);
            log.Info(LogCategories.Network, $"{network.Mode} applied to '{adapter.Name}', MTU {network.Mtu}, IPv6 {network.Ipv6}. " +
                $"{reachable.Count} resolver address(es) kept outside the tunnel. DNS: {(dns.Length > 0 ? "tunneled" : "Windows DNS")}.");
        }
        finally
        {
            _changes.Release();
        }
    }

    public async Task EnsureResolverAsync(Profile profile, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var transport = profile.Dnstt;
        var host = ResolverHost(transport);
        var active = _applied;
        var resolved = active?.Pins.GetValueOrDefault(host);
        if (active is not null && resolved is not null && resolved.All(ip => HasPhysicalRoute(ip, active.Adapter)))
        {
            _preparedResolvers.AddOrUpdate(transport, resolved);
            return;
        }

        // A slow DNS lookup must not hold up another clone or the Windows route transaction.
        resolved ??= await ResolveResolverAsync(profile, host, cancellationToken).ConfigureAwait(false);
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            active = _applied;
            if (active is not null && active.Pins.TryGetValue(host, out var known) && known.All(ip => HasPhysicalRoute(ip, active.Adapter)))
            {
                _preparedResolvers.AddOrUpdate(transport, known);
                return;
            }

            if (resolved.Length == 0)
            {
                throw new IOException($"No usable address for DNSTT resolver '{host}'.");
            }

            if (active is null)
            {
                if (HasPendingChanges)
                {
                    throw new IOException("Windows route recovery is pending.");
                }
                _preparedResolvers.AddOrUpdate(transport, resolved);
                return; // Before Wintun starts, Windows already uses the physical network.
            }

            var state = active.State;
            var needsNamespace = IsHostname(host) && active.Profile.Network.TunnelDnsServers.Count == 0;
            string[] namespaces = needsNamespace ? [host] : [];
            var captured = await RunScriptAsync(CaptureScript, new
            {
                active.Adapter, Live = true, Resolvers = resolved.Where(ip => !IPAddress.IsLoopback(ip)).Select(ip => ip.ToString()),
                DnsNamespaces = namespaces.Except(state.DnsNamespaces, StringComparer.OrdinalIgnoreCase),
            }, cancellationToken).ConfigureAwait(false);
            var delta = JsonSerializer.Deserialize<NetworkSnapshot>(captured, Json) ?? throw new IOException("Missing physical route snapshot.");
            var reachable = delta.ResolverAddresses.Select(IPAddress.Parse).ToHashSet();
            var usable = resolved.Where(ip => IPAddress.IsLoopback(ip) || reachable.Contains(ip)).ToArray();
            if (usable.Length == 0)
            {
                throw new IOException($"No physical route to DNSTT resolver '{host}'.");
            }

            var updated = state with
            {
                Original = state.Original with
                {
                    BypassRoutes = state.Original.BypassRoutes.Union(delta.BypassRoutes).ToArray(),
                    ResolverAddresses = state.Original.ResolverAddresses.Union(delta.ResolverAddresses).ToArray(),
                },
                DnsNamespaces = state.DnsNamespaces.Union(namespaces, StringComparer.OrdinalIgnoreCase).ToArray(),
            };
            cancellationToken.ThrowIfCancellationRequested();
            // Journal the union first: failed or interrupted additions must still be removable on disconnect.
            WriteState(updated, overwrite: true);
            active = active with { State = updated };
            _applied = active;
            await RunScriptAsync(ExtendResolverRoutes, new { State = updated, delta.BypassRoutes, delta.ResolverAddresses },
                CancellationToken.None).ConfigureAwait(false);
            if (IsHostname(host))
            {
                _relay ??= new DnsRelay(PortSettings.CentralSocksPort, [], active.Pins, log);
                // Publish only verified physical addresses, before redirecting Windows DNS for this name.
                _relay.SetBootstrap(host, usable);
                await RunScriptAsync(CheckAdapter + "\n" + ApplyDnsPolicy, new { State = updated, DnsNamespaces = namespaces, FlushDns = true },
                    CancellationToken.None).ConfigureAwait(false);
            }

            var pins = new Dictionary<string, IPAddress[]>(active.Pins, StringComparer.OrdinalIgnoreCase) { [host] = usable };
            _applied = active with { Relay = _relay, Pins = pins };
            _preparedResolvers.AddOrUpdate(transport, usable);
            log.Info(LogCategories.Network, $"Prepared DNSTT resolver '{host}' on the physical network.");
        }
        finally
        {
            _changes.Release();
        }
    }

    public async Task RestoreIfPendingAsync(CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _applied = null; // A partially restored adapter must not accept new resolver changes.
            NetworkState? state = null;
            if (HasPendingChanges)
            {
                state = JsonSerializer.Deserialize<NetworkState>(File.ReadAllText(StatePath), Json);
                if (state is not { Version: 2, Adapter: not null, Original.BypassRoutes: not null, TunnelRoutes: not null, DnsNamespaces: not null } ||
                    state.Owner == Guid.Empty ||
                    state.Adapter.Name != WintunDevice.NamePrefix + state.Owner.ToString("N")[..12] ||
                    state.Adapter.InterfaceId == Guid.Empty || state.BypassMetric is < 50000 or >= 65000)
                {
                    throw new InvalidDataException($"Cannot safely restore the network journal at '{StatePath}'. See Troubleshooting.");
                }

                await RunScriptAsync(RestoreScript, state, cancellationToken).ConfigureAwait(false);
                log.Info(LogCategories.Network, "Removed the tunnel's routes, DNS policy and firewall rules.");
            }

            if (_relay is { } relay)
            {
                _relay = null;
                await relay.DisposeAsync().ConfigureAwait(false);
            }

            if (state is not null)
            {
                if (hev.IsRunning)
                {
                    throw new IOException("hev-socks5-tunnel must exit before its Wintun device can be removed.");
                }

                await wintun.RemoveAsync(new WintunDevice(state.Adapter.Name, state.Owner), cancellationToken).ConfigureAwait(false);
                File.Delete(StatePath); // Retry on the next disconnect or startup if cleanup did not finish.
            }
        }
        finally
        {
            _changes.Release();
        }
    }

    public async Task<NetworkVerification> VerifyAsync(CancellationToken cancellationToken)
    {
        if (_applied is not { } active)
        {
            return new(false, false, "No routed connection is active.");
        }
        if (ResolverRoutesBlocked)
        {
            return new(false, false, "No DNSTT resolver has a route outside Wintun.");
        }

        var profile = active.Profile;
        var network = profile.Network;
        var destination = new IPEndPoint(IPAddress.Parse(network.VerificationAddress), network.VerificationPort);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Socks5Timeouts.ForProfile(profile).ClientTimeoutMilliseconds(profile.LoadBalancer.UpstreamRetries));
        var token = deadline.Token;
        try
        {
            if (BestInterface(destination.Address) != active.Adapter.InterfaceIndex)
            {
                return new(false, false, $"Windows does not select '{active.Adapter.Name}' for {destination.Address}.", RouteNeedsRepair: true);
            }

            var localAddress = destination.AddressFamily == AddressFamily.InterNetworkV6
                ? IPAddress.Parse(TunnelAddress6) : IPAddress.Parse(network.TunnelAddress);
            var processId = hev.ProcessId ?? throw new IOException("hev-socks5-tunnel is stopped.");
            await balancer.VerifyRoutedConnectionAsync(localAddress, destination, processId, token).ConfigureAwait(false);
            if (hev.ProcessId != processId)
            {
                throw new IOException("hev-socks5-tunnel exited during the forwarding check.");
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is SocketException or IOException or OperationCanceledException)
        {
            return new(false, false, $"Could not confirm routed TCP forwarding to {destination}: {ex.Message}");
        }

        if (network.TunnelDnsServers.Count == 0)
        {
            return new(true, true, $"TCP to {destination} verified through '{active.Adapter.Name}'. Windows DNS is unchanged.");
        }

        using var dnsDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        dnsDeadline.CancelAfter(TimeSpan.FromSeconds(profile.Timeouts.ConnectionTimeoutSeconds));
        try
        {
            var before = active.Relay!.Forwarded;
            var status = await Task.Run(QueryWindowsDns, dnsDeadline.Token).WaitAsync(dnsDeadline.Token).ConfigureAwait(false);
            if (status == 0 && active.Relay.Forwarded > before)
            {
                return new(true, true, $"TCP to {destination} and Windows DNS through the tunnel verified.");
            }

            return new(true, false, $"Windows DNS did not resolve {DnsProbeName} through the tunnel relay (status {status}).");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(true, false, "Windows DNS via the tunnel relay timed out.");
        }
    }

    private static string[] GetRoutes(NetworkSettings network)
    {
        if (network.Mode == TunnelMode.SplitTunnel)
        {
            return network.SplitRoutes.Select(cidr => IPNetwork.Parse(cidr).ToString()).Distinct().ToArray();
        }

        // More specific than an existing default, without rewriting any physical default routes.
        return network.Ipv6 == Ipv6Mode.Tunnel ? ["0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1"] : ["0.0.0.0/1", "128.0.0.0/1"];
    }

    private Dictionary<string, IPAddress[]> CollectPreparedResolvers(Profile profile, IEnumerable<DnsttSettings> transports)
    {
        var pins = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var transport in transports)
        {
            var host = ResolverHost(transport);
            if (!_preparedResolvers.TryGetValue(transport, out var addresses) && IPAddress.TryParse(host, out var literal) &&
                AllowsResolverAddress(profile, literal))
            {
                addresses = [literal];
            }
            if (addresses is { Length: > 0 })
            {
                pins[host] = pins.TryGetValue(host, out var previous) ? previous.Union(addresses).ToArray() : addresses;
            }
        }
        return pins;
    }

    private async Task<IPAddress[]> ResolveResolverAsync(Profile profile, string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return AllowsResolverAddress(profile, literal) ? [literal] : [];
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(profile.Timeouts.ConnectionTimeoutSeconds));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, deadline.Token).ConfigureAwait(false);
            return addresses.Where(address => AllowsResolverAddress(profile, address)).Distinct().ToArray();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SocketException or OperationCanceledException)
        {
            log.Warn(LogCategories.Network, $"Could not resolve DNSTT transport host '{host}': {ex.Message}");
            return [];
        }
    }

    private static bool AllowsResolverAddress(Profile profile, IPAddress address) =>
        profile.Network.Ipv6 != Ipv6Mode.Block || address.AddressFamily == AddressFamily.InterNetwork;

    private static bool IsHostname(string host) => !IPAddress.TryParse(host, out _);

    private static bool HasPhysicalRoute(IPAddress address, WintunAdapter adapter)
    {
        if (IPAddress.IsLoopback(address)) { return true; }
        var index = BestInterface(address);
        return index != 0 && index != adapter.InterfaceIndex;
    }

    private static string ResolverHost(DnsttSettings settings)
    {
        ProfileValidator.TryParseHostPort(settings.ResolverAddress.Trim(), out var host, out _);
        return IPAddress.TryParse(host, out _) ? host : new IdnMapping().GetAscii(host.TrimEnd('.'));
    }

    private void WriteState(NetworkState state, bool overwrite = false)
    {
        var temp = StatePath + "." + state.Owner.ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
            File.Move(temp, StatePath, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private async Task<string> RunScriptAsync(string script, object input, CancellationToken cancellationToken)
    {
        var path = Path.Combine(configuration.RootDirectory, $"network-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(input, Json), cancellationToken).ConfigureAwait(false);
            var source = "$ErrorActionPreference = 'Stop'\n$ProgressPreference = 'SilentlyContinue'\n" +
                         "[Console]::OutputEncoding = [Text.Encoding]::UTF8\ntry {\n" +
                         "$data = Get-Content -Raw -Encoding UTF8 -LiteralPath '" + path.Replace("'", "''") + "' | ConvertFrom-Json\n" +
                         script + "\n} catch {\n" +
                         "    $command = $_.InvocationInfo.MyCommand.Name\n" +
                         "    if ($command) { [Console]::Error.WriteLine(\"${command}: $($_.Exception.Message)\") }\n" +
                         "    else { [Console]::Error.WriteLine($_.Exception.Message) }\n" +
                         "    exit 1\n}";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(source));
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var result = await runner.RunAsync(powershell, $"-NoProfile -NonInteractive -EncodedCommand {encoded}",
                TimeSpan.FromSeconds(90), LogCategories.Network, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
            {
                throw new IOException($"Windows network command failed: {result.Combined.Trim()}");
            }

            return result.StdOut.Trim();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static uint BestInterface(IPAddress address)
    {
        var socketAddress = new byte[28];
        BinaryPrimitives.WriteInt16LittleEndian(socketAddress, (short)address.AddressFamily);
        var ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        address.TryWriteBytes(socketAddress.AsSpan(ipv6 ? 8 : 4), out _);
        if (ipv6)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(socketAddress.AsSpan(24), (uint)address.ScopeId);
        }

        return GetBestInterfaceEx(socketAddress, out var index) == 0 ? index : 0;
    }

    private static int QueryWindowsDns()
    {
        const uint bypassCache = 0x8, noHostsFile = 0x40, noNetBt = 0x80, noMulticast = 0x800;
        var result = DnsQuery(DnsProbeName + ".", 1, bypassCache | noHostsFile | noNetBt | noMulticast,
            IntPtr.Zero, out var records, IntPtr.Zero);
        if (records != IntPtr.Zero)
        {
            DnsRecordListFree(records, 1); // DnsFreeRecordList
        }

        return result;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterfaceEx(byte[] destination, out uint interfaceIndex);

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery(string name, ushort type, uint flags, IntPtr extra, out IntPtr records, IntPtr reserved);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsRecordListFree(IntPtr records, int freeType);

    private const string CaptureScript = """
        $adapters = @(Get-NetAdapter -IncludeHidden)
        $defaults = @()
        $dns = @()
        if (-not $data.Live) {
            $defaults = @(Get-NetRoute -PolicyStore ActiveStore | Where-Object {
                $_.InterfaceIndex -ne $data.Adapter.InterfaceIndex -and $_.DestinationPrefix -in '0.0.0.0/0','::/0'
            } | Select-Object InterfaceIndex,InterfaceAlias,DestinationPrefix,NextHop,RouteMetric)
            $dns = @(Get-DnsClientServerAddress | Where-Object InterfaceIndex -ne $data.Adapter.InterfaceIndex |
                Select-Object InterfaceIndex,InterfaceAlias,AddressFamily,ServerAddresses)
        }
        if (@($data.DnsNamespaces).Count -gt 0) {
            $policies = @(Get-DnsClientNrptPolicy -Effective)
            if ($policies.Count -gt 0 -and '.' -in @($data.DnsNamespaces)) {
                throw 'An existing Windows DNS policy conflicts with tunneled DNS. Leave Tunnel DNS servers empty to keep Windows DNS.'
            }
            foreach ($policy in $policies) {
                foreach ($namespace in @($policy.Namespace)) {
                    if ($namespace -in @($data.DnsNamespaces)) { throw "Windows already has a DNS policy for $namespace." }
                }
            }
        }
        $resolvers = @($data.Resolvers)
        if ($data.KeepWindowsDns) {
            $activeIndices = @($adapters | Where-Object { $_.Status -eq 'Up' -and $_.InterfaceIndex -ne $data.Adapter.InterfaceIndex } |
                ForEach-Object InterfaceIndex)
            $resolvers += @($dns | Where-Object { $_.InterfaceIndex -in $activeIndices } | ForEach-Object ServerAddresses |
                Where-Object {
                    $ipAddress = $null
                    [Net.IPAddress]::TryParse($_, [ref]$ipAddress) -and -not [Net.IPAddress]::IsLoopback($ipAddress) -and
                        (-not $data.BlockIpv6 -or $ipAddress.AddressFamily -eq 'InterNetwork')
                })
        }
        $usable = @()
        $bypass = @()
        if ($data.Live) {
            $physical = @(Get-NetIPInterface -PolicyStore ActiveStore -ConnectionState Connected |
                Where-Object InterfaceIndex -ne $data.Adapter.InterfaceIndex)
        }
        foreach ($ip in @($resolvers | Select-Object -Unique)) {
            try {
                $route = Find-NetRoute -RemoteIPAddress $ip | Where-Object { $_.CimClass.CimClassName -eq 'MSFT_NetRoute' } | Select-Object -First 1
                if ($data.Live -and $route.InterfaceIndex -eq $data.Adapter.InterfaceIndex) {
                    # The system-wide best route now points at Wintun. Look up the best route on each remaining interface.
                    $family = if ($ip.Contains(':')) { 'IPv6' } else { 'IPv4' }
                    $choices = foreach ($interface in $physical | Where-Object AddressFamily -eq $family) {
                        $candidate = Find-NetRoute -RemoteIPAddress $ip -InterfaceIndex $interface.InterfaceIndex -ErrorAction SilentlyContinue |
                            Where-Object { $_.CimClass.CimClassName -eq 'MSFT_NetRoute' } | Select-Object -First 1
                        if ($candidate) {
                            [pscustomobject]@{ Route = $candidate; PrefixLength = [int]($candidate.DestinationPrefix.Split('/')[1]);
                                Cost = [long]$candidate.RouteMetric + $interface.InterfaceMetric }
                        }
                    }
                    $best = $choices | Sort-Object @{ Expression = 'PrefixLength'; Descending = $true },Cost | Select-Object -First 1
                    $route = $best.Route
                }
                if (-not $route -or $route.InterfaceIndex -eq $data.Adapter.InterfaceIndex) { continue }
                $hostAddress = [Net.IPAddress]::Parse($ip)
                $bits = if ($hostAddress.AddressFamily -eq 'InterNetwork') { 32 } else { 128; $hostAddress.ScopeId = 0 }
                $prefix = "$hostAddress/$bits"
                if ($route.DestinationPrefix -ne $prefix) {
                    $adapter = $adapters | Where-Object InterfaceIndex -eq $route.InterfaceIndex | Select-Object -First 1
                    if (-not $adapter) { continue }
                    $bypass += @{ DestinationPrefix = $prefix; InterfaceIndex = [uint32]$route.InterfaceIndex;
                        InterfaceId = ([guid]$adapter.InterfaceGuid).ToString(); NextHop = [string]$route.NextHop }
                }
                $usable += $ip
            } catch [Microsoft.Management.Infrastructure.CimException] {
                if ($_.FullyQualifiedErrorId -notlike 'Windows System Error 1231,*') { throw }
                # A resolver may publish IPv6 even when this machine has no IPv6 route.
            }
        }
        @{ DefaultRoutes = $defaults; DnsServers = $dns; BypassRoutes = $bypass; ResolverAddresses = $usable } |
            ConvertTo-Json -Depth 8 -Compress
        """;

    private const string CheckAdapter = """
        $state = $data.State
        $index = [uint32]$state.Adapter.InterfaceIndex
        $owner = 'MultiDnstt-' + ([guid]$state.Owner).ToString('N')
        $adapters = @(Get-NetAdapter -IncludeHidden)
        $adapter = $adapters | Where-Object { $_.InterfaceIndex -eq $index -and [guid]$_.InterfaceGuid -eq [guid]$state.Adapter.InterfaceId }
        if (-not $adapter) { throw 'The Wintun interface disappeared before configuration.' }
        """;

    private const string AddBypassRoutes = """
        foreach ($route in @($data.BypassRoutes | Sort-Object DestinationPrefix,InterfaceIndex,NextHop -Unique)) {
            if (-not ($adapters | Where-Object { $_.InterfaceIndex -eq $route.InterfaceIndex -and [guid]$_.InterfaceGuid -eq [guid]$route.InterfaceId })) {
                throw "Interface changed before adding the resolver route for $($route.DestinationPrefix)."
            }
            New-NetRoute -InterfaceIndex $route.InterfaceIndex -DestinationPrefix $route.DestinationPrefix -NextHop $route.NextHop `
                -RouteMetric $state.BypassMetric -Protocol NetMgmt -PolicyStore ActiveStore | Out-Null
        }
        """;

    private const string ConfigureAdapter = """
        Set-NetIPInterface -InterfaceIndex $index -AddressFamily IPv4 -PolicyStore ActiveStore -Dhcp Disabled -AutomaticMetric Disabled `
            -InterfaceMetric 1 -NlMtuBytes $data.Mtu -DadTransmits 0
        New-NetIPAddress -InterfaceIndex $index -IPAddress $data.Address -PrefixLength $data.TunnelPrefixLength -PolicyStore ActiveStore | Out-Null
        if ($data.Address6) {
            Set-NetIPInterface -InterfaceIndex $index -AddressFamily IPv6 -PolicyStore ActiveStore -RouterDiscovery Disabled `
                -AutomaticMetric Disabled -InterfaceMetric 1 -NlMtuBytes $data.Mtu -DadTransmits 0
            New-NetIPAddress -InterfaceIndex $index -IPAddress $data.Address6 -PrefixLength 64 -PolicyStore ActiveStore | Out-Null
        }

        $firewall = @(Get-NetFirewallProfile -PolicyStore ActiveStore)
        if ($firewall.Count -eq 0 -or ($firewall | Where-Object { $_.Enabled -ne 'True' -or $_.AllowLocalFirewallRules -eq 'False' })) {
            throw 'Routed mode requires enabled Windows Firewall profiles that allow local rules.'
        }
        New-NetFirewallRule -PolicyStore PersistentStore -Name "$owner-Transport" -DisplayName 'MultiDnstt resolver bypass' `
            -Direction Outbound -Action Block -InterfaceAlias $state.Adapter.Name -Program $data.DnsttExecutable -Profile Any | Out-Null
        if (-not (Get-NetFirewallRule -PolicyStore ActiveStore -Name "$owner-Transport")) {
            throw 'The DNSTT transport loop prevention rule is not effective.'
        }
        if ($state.BlockIpv6) {
            # Firewall scopes reject ::/0 and loopback. Cover every nonlocal IPv6 destination with a range.
            New-NetFirewallRule -PolicyStore PersistentStore -Name $owner -DisplayName 'MultiDnstt IPv6 block' `
                -Direction Outbound -Action Block -RemoteAddress '::2-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff' -Profile Any | Out-Null
            if (-not (Get-NetFirewallRule -PolicyStore ActiveStore -Name $owner)) { throw 'The IPv6 block rule is not effective.' }
        }
        """;

    private const string ApplyDnsPolicy = """
        if (@($data.DnsNamespaces).Count -gt 0) {
            $owned = @(Get-DnsClientNrptRule | Where-Object { $_.DisplayName -eq 'MultiDnstt DNS' -and $_.Comment -eq $owner } |
                ForEach-Object Namespace)
            $missing = @($data.DnsNamespaces | Where-Object { $_ -notin $owned })
            if ($missing.Count -gt 0) {
                Add-DnsClientNrptRule -Namespace $missing -NameServers '127.0.0.1' -DisplayName 'MultiDnstt DNS' -Comment $owner
            }
            $effective = @(Get-DnsClientNrptPolicy -Effective)
            foreach ($namespace in @($data.DnsNamespaces)) {
                if (-not ($effective | Where-Object { $namespace -in @($_.Namespace) -and '127.0.0.1' -in @($_.NameServers) })) {
                    throw "The loopback DNS policy for '$namespace' is not effective."
                }
            }
        }
        if ($data.FlushDns -or @($data.DnsNamespaces).Count -gt 0) { Clear-DnsClientCache }
        """;

    private const string AddTunnelRoutes = """
        foreach ($prefix in @($state.TunnelRoutes)) {
            $nextHop = if ($prefix.Contains(':')) { '::' } else { $data.Gateway }
            New-NetRoute -InterfaceIndex $index -DestinationPrefix $prefix -NextHop $nextHop -RouteMetric 1 -PolicyStore ActiveStore | Out-Null
        }
        """;

    private const string VerifyResolverRoutes = """
        foreach ($ip in @($data.ResolverAddresses)) {
            $route = Find-NetRoute -RemoteIPAddress $ip | Where-Object { $_.CimClass.CimClassName -eq 'MSFT_NetRoute' } | Select-Object -First 1
            if (-not $route -or $route.InterfaceIndex -eq $index) { throw "DNSTT resolver $ip would be routed into its own tunnel." }
        }
        """;

    private const string ApplyScript = CheckAdapter + "\n" + AddBypassRoutes + "\n" + ConfigureAdapter + "\n" +
        ApplyDnsPolicy + "\n" + AddTunnelRoutes + "\n" + VerifyResolverRoutes;

    private const string ExtendResolverRoutes = CheckAdapter + "\n" + AddBypassRoutes + "\n" + VerifyResolverRoutes;

    private const string RestoreScript = """
        $owner = 'MultiDnstt-' + ([guid]$data.Owner).ToString('N')
        $errors = [Collections.Generic.List[string]]::new()
        try {
            $adapters = @(Get-NetAdapter -IncludeHidden)
            $routes = @(Get-NetRoute -PolicyStore ActiveStore)
            $adapter = $adapters | Where-Object { [guid]$_.InterfaceGuid -eq [guid]$data.Adapter.InterfaceId }
            if ($adapter) {
                $routes | Where-Object { $_.InterfaceIndex -eq $adapter.InterfaceIndex -and $_.DestinationPrefix -in @($data.TunnelRoutes) } |
                    Remove-NetRoute -Confirm:$false
            }
            foreach ($route in @($data.Original.BypassRoutes)) {
                $physical = $adapters | Where-Object { [guid]$_.InterfaceGuid -eq [guid]$route.InterfaceId }
                if ($physical) {
                    $routes | Where-Object { $_.InterfaceIndex -eq $physical.InterfaceIndex -and $_.DestinationPrefix -eq $route.DestinationPrefix -and
                        $_.NextHop -eq $route.NextHop -and $_.RouteMetric -eq $data.BypassMetric -and $_.Protocol -eq 'NetMgmt' } |
                        Remove-NetRoute -Confirm:$false
                }
            }
        } catch { $errors.Add("Routes: $_") }
        if (@($data.DnsNamespaces).Count -gt 0) {
            try {
                Get-DnsClientNrptRule | Where-Object { $_.DisplayName -eq 'MultiDnstt DNS' -and $_.Comment -eq $owner } |
                    ForEach-Object { Remove-DnsClientNrptRule -Name $_.Name -Force }
                Clear-DnsClientCache
            } catch { $errors.Add("DNS policy: $_") }
        }
        try {
            Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object { $_.Name -in $owner,"$owner-Transport" } | Remove-NetFirewallRule
        } catch { $errors.Add("Firewall: $_") }
        if ($errors.Count -gt 0) { throw ($errors -join [Environment]::NewLine) }
        """;
}
