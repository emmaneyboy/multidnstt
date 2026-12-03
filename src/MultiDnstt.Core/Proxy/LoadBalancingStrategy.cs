using System.ComponentModel;
using System.Runtime.CompilerServices;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Models;

namespace MultiDnstt.Core.Proxy;

/// <summary>One clone endpoint exposed by the load balancer (observable for the GUI).</summary>
public sealed class BalancerEndpoint : INotifyPropertyChanged
{
    private int _activeConnections;
    private long _bytesSent;
    private long _bytesReceived;
    private int _consecutiveFailures;
    private volatile bool _healthy = true;
    private DateTime _lastUsedUtc;

    public BalancerEndpoint(int cloneId, string host, int port)
    {
        CloneId = cloneId;
        Host = host;
        Port = port;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int CloneId { get; }

    public string Host { get; }

    public int Port { get; }

    internal CloneInfo? Clone { get; init; }

    public string Address => $"{Host}:{Port}";

    public bool Healthy
    {
        get => _healthy;
        set
        {
            if (_healthy != value)
            {
                _healthy = value;
                Raise();
            }
        }
    }

    public int ActiveConnections
    {
        get => _activeConnections;
        set
        {
            if (_activeConnections != value)
            {
                _activeConnections = value;
                Raise();
            }
        }
    }

    public long BytesSent
    {
        get => Interlocked.Read(ref _bytesSent);
        set
        {
            Interlocked.Exchange(ref _bytesSent, value);
            Raise();
        }
    }

    public long BytesReceived
    {
        get => Interlocked.Read(ref _bytesReceived);
        set
        {
            Interlocked.Exchange(ref _bytesReceived, value);
            Raise();
        }
    }

    public int ConsecutiveFailures
    {
        get => _consecutiveFailures;
        set
        {
            if (_consecutiveFailures != value)
            {
                _consecutiveFailures = value;
                Raise();
            }
        }
    }

    public DateTime LastFailureUtc { get; set; }

    public DateTime LastUsedUtc
    {
        get => _lastUsedUtc;
        set
        {
            _lastUsedUtc = value;
            Raise();
        }
    }

    public object Sync { get; } = new();

    public string CountersDisplay =>
        $"{ActiveConnections} conn  ▲ {CloneInfo.FormatBytes(BytesSent)}  ▼ {CloneInfo.FormatBytes(BytesReceived)}";

    /// <summary>Re-raises every bound property (the GUI polls this on its refresh timer).</summary>
    public void RefreshDisplay()
    {
        Raise(nameof(Healthy));
        Raise(nameof(ActiveConnections));
        Raise(nameof(BytesSent));
        Raise(nameof(BytesReceived));
        Raise(nameof(ConsecutiveFailures));
        Raise(nameof(CountersDisplay));
        Raise(nameof(LastUsedUtc));
    }

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Pluggable balancing strategies. Round robin is the default; the other implementations keep the
/// door open for the configurable strategies required by the specification.
/// </summary>
public interface ILoadBalancingStrategy
{
    string Name { get; }

    /// <summary>Returns candidate endpoints in preference order. Only healthy endpoints are passed in.</summary>
    IReadOnlyList<BalancerEndpoint> Order(IReadOnlyList<BalancerEndpoint> healthy);
}

public sealed class RoundRobinStrategy : ILoadBalancingStrategy
{
    private int _cursor = -1;

    public string Name => "RoundRobin";

    public IReadOnlyList<BalancerEndpoint> Order(IReadOnlyList<BalancerEndpoint> healthy)
    {
        if (healthy.Count <= 1)
        {
            return healthy;
        }

        var start = (Interlocked.Increment(ref _cursor) % healthy.Count + healthy.Count) % healthy.Count;
        var ordered = new List<BalancerEndpoint>(healthy.Count);
        for (var i = 0; i < healthy.Count; i++)
        {
            ordered.Add(healthy[(start + i) % healthy.Count]);
        }

        return ordered;
    }
}

public sealed class LeastConnectionsStrategy : ILoadBalancingStrategy
{
    public string Name => "LeastConnections";

    public IReadOnlyList<BalancerEndpoint> Order(IReadOnlyList<BalancerEndpoint> healthy) =>
        healthy.OrderBy(e =>
        {
            lock (e.Sync)
            {
                return e.ActiveConnections;
            }
        })
            .ThenBy(e => e.CloneId)
            .ToList();
}

public sealed class RandomStrategy : ILoadBalancingStrategy
{
    public string Name => "Random";

    public IReadOnlyList<BalancerEndpoint> Order(IReadOnlyList<BalancerEndpoint> healthy)
    {
        var shuffled = healthy.ToList();
        for (var i = shuffled.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        return shuffled;
    }
}

public static class LoadBalancingStrategyFactory
{
    public static ILoadBalancingStrategy Create(LoadBalancingStrategy strategy) => strategy switch
    {
        LoadBalancingStrategy.LeastConnections => new LeastConnectionsStrategy(),
        LoadBalancingStrategy.Random => new RandomStrategy(),
        _ => new RoundRobinStrategy(),
    };
}
