using System.Collections.ObjectModel;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;
using MultiDnstt.Core.Tunnel;

namespace MultiDnstt.App.ViewModels;

/// <summary>Dashboard: global connection state, clone overview, traffic and chain status.</summary>
public sealed class DashboardViewModel : ViewModelBase
{
    private readonly IConnectionManager _connection;
    private readonly ICloneManager _clones;
    private readonly ISocksLoadBalancer _loadBalancer;
    private readonly INetworkConfigurationService _network;
    private readonly IHevSocks5TunnelService _hev;
    private readonly IConfigurationService _configuration;

    private ConnectionStatusSnapshot _snapshot = new();
    private System.Windows.Threading.DispatcherTimer? _timer;

    public DashboardViewModel(
        IConnectionManager connection,
        ICloneManager clones,
        ISocksLoadBalancer loadBalancer,
        INetworkConfigurationService network,
        IHevSocks5TunnelService hev,
        IConfigurationService configuration)
    {
        _connection = connection;
        _clones = clones;
        _loadBalancer = loadBalancer;
        _network = network;
        _hev = hev;
        _configuration = configuration;
        _snapshot = connection.GetStatus();
    }

    public ObservableCollection<CloneInfo> Clones { get; } = new();

    public ConnectionStatusSnapshot Snapshot
    {
        get => _snapshot;
        private set => Set(ref _snapshot, value);
    }

    public string StateDisplay => Snapshot.State.ToDisplayString();

    public string UptimeDisplay => Snapshot.Uptime.TotalSeconds < 1
        ? "—"
        : $"{(int)Snapshot.Uptime.TotalHours:00}:{Snapshot.Uptime.Minutes:00}:{Snapshot.Uptime.Seconds:00}";

    public string DownSpeed => CloneInfo.FormatBytes((long)Snapshot.DownloadSpeedBps) + "/s";

    public string UpSpeed => CloneInfo.FormatBytes((long)Snapshot.UploadSpeedBps) + "/s";

    public string TotalTraffic => CloneInfo.FormatBytes(Snapshot.BytesReceived) + " ▼ / " +
                                  CloneInfo.FormatBytes(Snapshot.BytesSent) + " ▲";

    public string LatencyDisplay => Snapshot.AverageLatencyMs < 0 ? "—" : $"{Snapshot.AverageLatencyMs:0} ms";

    public string ChainSummary
    {
        get
        {
            var profile = _configuration.ActiveProfile;
            var dnstt = $"{Snapshot.HealthyClones}/{Snapshot.ConfiguredClones} clones";
            var balancer = Snapshot.LoadBalancerRunning
                ? $"SOCKS5 {_snapshot.SocksEndpoint} ({_loadBalancer.StrategyName}, {Snapshot.LoadBalancerActiveSessions} sessions)"
                : "SOCKS5 balancer stopped";
            var tun = profile?.Network.Mode == TunnelMode.SocksOnly
                ? "SOCKS-only mode (no adapter)"
                : $"hev-socks5-tunnel {(_hev.IsRunning ? "running" : "stopped")} / {Snapshot.AdapterName} {(Snapshot.AdapterUp ? "up" : "down")}";
            return $"{dnstt}  →  {balancer}  →  {tun}";
        }
    }

    public override Task OnActivatedAsync()
    {
        StartTimer();
        Refresh();
        return Task.CompletedTask;
    }

    private void StartTimer()
    {
        if (_timer is not null)
        {
            return;
        }

        _timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.5),
        };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        Snapshot = _connection.GetStatus();

        var current = _clones.Snapshot;
        for (var i = 0; i < current.Count; i++)
        {
            if (i < Clones.Count)
            {
                // CloneInfo instances are long lived and observable; only the collection shape changes.
                if (!ReferenceEquals(Clones[i], current[i]))
                {
                    Clones[i] = current[i];
                }
            }
            else
            {
                Clones.Add(current[i]);
            }
        }

        while (Clones.Count > current.Count)
        {
            Clones.RemoveAt(Clones.Count - 1);
        }

        OnPropertyChanged(nameof(StateDisplay));
        OnPropertyChanged(nameof(UptimeDisplay));
        OnPropertyChanged(nameof(DownSpeed));
        OnPropertyChanged(nameof(UpSpeed));
        OnPropertyChanged(nameof(TotalTraffic));
        OnPropertyChanged(nameof(LatencyDisplay));
        OnPropertyChanged(nameof(ChainSummary));
    }

    public override void Dispose()
    {
        if (_timer is not null)
        {
            _timer.Stop();
            _timer = null;
        }
    }
}
