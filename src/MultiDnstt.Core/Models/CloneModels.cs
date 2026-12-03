using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MultiDnstt.Core.Models;

/// <summary>
/// Explicit connection states as required by the specification. The same vocabulary is used for the
/// global connection and for every individual clone.
/// </summary>
public enum ConnectionState
{
    Stopped = 0,
    Starting = 1,
    Connecting = 2,
    Authenticating = 3,
    Connected = 4,
    Reconnecting = 5,
    AuthFailed = 6,
    DnsFailed = 7,
    SshFailed = 8,
    TunnelFailed = 9,
    Stopping = 10,
}

public static class ConnectionStateExtensions
{
    private static readonly Dictionary<ConnectionState, string> Labels = new()
    {
        [ConnectionState.Stopped] = "Stopped",
        [ConnectionState.Starting] = "Starting",
        [ConnectionState.Connecting] = "Connecting",
        [ConnectionState.Authenticating] = "Authenticating",
        [ConnectionState.Connected] = "Connected",
        [ConnectionState.Reconnecting] = "Reconnecting",
        [ConnectionState.AuthFailed] = "Auth Failed",
        [ConnectionState.DnsFailed] = "DNS Failed",
        [ConnectionState.SshFailed] = "SSH Failed",
        [ConnectionState.TunnelFailed] = "Tunnel Failed",
        [ConnectionState.Stopping] = "Stopping",
    };

    public static string ToDisplayString(this ConnectionState state) =>
        Labels.TryGetValue(state, out var label) ? label : state.ToString();

    /// <summary>States that never heal by themselves and must not enter an endless retry loop.</summary>
    public static bool IsTerminalFailure(this ConnectionState state) =>
        state is ConnectionState.AuthFailed;

    public static bool IsFailure(this ConnectionState state) =>
        state is ConnectionState.AuthFailed
            or ConnectionState.DnsFailed
            or ConnectionState.SshFailed
            or ConnectionState.TunnelFailed;
}

/// <summary>Mutable, observable state of a single clone. One instance exists per clone for the app lifetime.</summary>
public sealed class CloneInfo : INotifyPropertyChanged
{
    private string _dnsttStatus = "Stopped";
    private string _sshStatus = "Stopped";
    private string _serverDomain = string.Empty;
    private string _resolverAddress = string.Empty;
    private ConnectionState _state = ConnectionState.Stopped;
    private string _lastError = string.Empty;
    private int _reconnectCount;
    private double _latencyMs = -1;
    private int _activeConnections;
    private long _bytesReceived;
    private long _bytesSent;
    private int _processId;
    private bool _healthy;
    private DateTime? _connectedSince;
    private DateTime _lastStateChangedUtc = DateTime.UtcNow;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Id { get; init; }

    public int DnsttLocalPort { get; init; }

    public int SocksPort { get; init; }

    public string ServerDomain
    {
        get => _serverDomain;
        internal set => Set(ref _serverDomain, value);
    }

    public string ResolverAddress
    {
        get => _resolverAddress;
        internal set => Set(ref _resolverAddress, value);
    }

    public ConnectionState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                _lastStateChangedUtc = DateTime.UtcNow;
                OnPropertyChanged(nameof(StateDisplay));
                OnPropertyChanged(nameof(IsConnected));
            }
        }
    }

    public string StateDisplay => State.ToDisplayString();

    public string DnsttStatus
    {
        get => _dnsttStatus;
        set => Set(ref _dnsttStatus, value);
    }

    public string SshStatus
    {
        get => _sshStatus;
        set => Set(ref _sshStatus, value);
    }

    public string LastError
    {
        get => _lastError;
        set => Set(ref _lastError, value);
    }

    public int ReconnectCount
    {
        get => _reconnectCount;
        set => Set(ref _reconnectCount, value);
    }

    /// <summary>Round trip latency in milliseconds, -1 when unknown.</summary>
    public double LatencyMs
    {
        get => _latencyMs;
        set
        {
            if (Set(ref _latencyMs, value))
            {
                OnPropertyChanged(nameof(LatencyDisplay));
            }
        }
    }

    public string LatencyDisplay => LatencyMs < 0 ? "—" : $"{LatencyMs:0} ms";

    public int ActiveConnections
    {
        get => Volatile.Read(ref _activeConnections);
        set => Set(ref _activeConnections, value);
    }

    internal void ChangeActiveConnections(int delta)
    {
        Interlocked.Add(ref _activeConnections, delta);
        OnPropertyChanged(nameof(ActiveConnections));
    }

    public long BytesReceived
    {
        get => Interlocked.Read(ref _bytesReceived);
        set
        {
            if (Set(ref _bytesReceived, value))
            {
                OnPropertyChanged(nameof(TrafficDisplay));
            }
        }
    }

    public long BytesSent
    {
        get => Interlocked.Read(ref _bytesSent);
        set
        {
            if (Set(ref _bytesSent, value))
            {
                OnPropertyChanged(nameof(TrafficDisplay));
            }
        }
    }

    public string TrafficDisplay => $"{FormatBytes(BytesReceived)} ▼ / {FormatBytes(BytesSent)} ▲";

    internal void AddTraffic(bool upload, int count)
    {
        if (upload)
        {
            Interlocked.Add(ref _bytesSent, count);
            OnPropertyChanged(nameof(BytesSent));
        }
        else
        {
            Interlocked.Add(ref _bytesReceived, count);
            OnPropertyChanged(nameof(BytesReceived));
        }

        OnPropertyChanged(nameof(TrafficDisplay));
    }

    public int ProcessId
    {
        get => _processId;
        set => Set(ref _processId, value);
    }

    public bool Healthy
    {
        get => _healthy;
        set => Set(ref _healthy, value);
    }

    public DateTime? ConnectedSince
    {
        get => _connectedSince;
        set => Set(ref _connectedSince, value);
    }

    public DateTime LastStateChangedUtc => _lastStateChangedUtc;

    public bool IsConnected => State == ConnectionState.Connected;

    public TimeSpan ConnectedFor => ConnectedSince is { } since
        ? DateTime.UtcNow - since
        : TimeSpan.Zero;

    public void ResetCounters()
    {
        ActiveConnections = 0;
        BytesReceived = 0;
        BytesSent = 0;
        ReconnectCount = 0;
        LastError = string.Empty;
        LatencyMs = -1;
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Aggregate view of the whole connection chain for the dashboard.</summary>
public sealed class ConnectionStatusSnapshot
{
    public ConnectionState State { get; init; } = ConnectionState.Stopped;

    public int ConfiguredClones { get; init; }

    public int HealthyClones { get; init; }

    public int FailedClones { get; init; }

    public int ActiveSshSessions { get; init; }

    public long BytesReceived { get; init; }

    public long BytesSent { get; init; }

    public double DownloadSpeedBps { get; init; }

    public double UploadSpeedBps { get; init; }

    public double AverageLatencyMs { get; init; }

    public TimeSpan Uptime { get; init; }

    public bool LoadBalancerRunning { get; init; }

    public int LoadBalancerActiveSessions { get; init; }

    public bool AdapterUp { get; init; }

    public string AdapterName { get; init; } = string.Empty;

    public bool NetworkConfigured { get; init; }

    public string SocksEndpoint { get; init; } = "127.0.0.1:10808";
}
