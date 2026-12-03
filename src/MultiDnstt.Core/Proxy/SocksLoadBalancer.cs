using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Models;

namespace MultiDnstt.Core.Proxy;

public sealed class LoadBalancerSession
{
    public required long Id { get; init; }
    public required string Target { get; init; }
    public int CloneId { get; init; }
    public DateTime StartedUtc { get; init; }
    public long BytesUp { get; internal set; }
    public long BytesDown { get; internal set; }
    public string ThroughputDisplay => $"{CloneInfo.FormatBytes(BytesUp)} ▲ / {CloneInfo.FormatBytes(BytesDown)} ▼";
    public string StartedLocal => StartedUtc.ToLocalTime().ToString("HH:mm:ss");
    public string DurationDisplay => (DateTime.UtcNow - StartedUtc).ToString(@"hh\:mm\:ss");

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public void RefreshDisplay()
    {
        PropertyChanged?.Invoke(this, new(nameof(ThroughputDisplay)));
        PropertyChanged?.Invoke(this, new(nameof(DurationDisplay)));
    }
}

public interface ISocksLoadBalancer
{
    bool IsRunning { get; }
    int ListenPort { get; }
    int ActiveSessions { get; }
    long TotalAccepted { get; }
    long TotalRejected { get; }
    long BytesUp { get; }
    long BytesDown { get; }
    string StrategyName { get; }
    event EventHandler? StatsChanged;
    void RegisterEndpoint(int cloneId, string host, int port, CloneInfo? clone = null);
    void SetEndpointHealth(int cloneId, bool healthy);
    void UnregisterEndpoint(int cloneId);
    void ClearEndpoints();
    IReadOnlyList<BalancerEndpoint> Endpoints { get; }
    IReadOnlyList<LoadBalancerSession> Sessions { get; }
    Task StartAsync(LoadBalancerSettings settings, CancellationToken cancellationToken, int? channelOpenTimeoutSeconds = null);
    Task StopAsync();
    Task VerifyRoutedConnectionAsync(IPAddress localAddress, IPEndPoint destination, int processId, CancellationToken cancellationToken);
}

/// <summary>Loopback SOCKS5 CONNECT proxy. The upstream of an established TCP session never changes.</summary>
public sealed class SocksLoadBalancer : ISocksLoadBalancer
{
    private readonly ILogService _log;
    private readonly int _port;
    private readonly ConcurrentDictionary<int, BalancerEndpoint> _endpoints = new();
    private readonly ConcurrentDictionary<long, LoadBalancerSession> _sessions = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private Task? _acceptLoop;
    private ILoadBalancingStrategy _strategy = new RoundRobinStrategy();
    private long _sessionCounter;
    private long _accepted;
    private long _rejected;
    private long _bytesUp;
    private long _bytesDown;
    private event Action<Socks5ConnectRequest, int>? UpstreamConnected;

    public SocksLoadBalancer(ILogService log) : this(log, PortSettings.CentralSocksPort) { }

    internal SocksLoadBalancer(ILogService log, int port)
    {
        _log = log;
        _port = port;
    }

    public bool IsRunning => _acceptLoop is { IsCompleted: false };
    public int ListenPort { get; private set; } = PortSettings.CentralSocksPort;
    public int ActiveSessions => _sessions.Count;
    public long TotalAccepted => Interlocked.Read(ref _accepted);
    public long TotalRejected => Interlocked.Read(ref _rejected);
    public long BytesUp => Interlocked.Read(ref _bytesUp);
    public long BytesDown => Interlocked.Read(ref _bytesDown);
    public string StrategyName => _strategy.Name;
    public event EventHandler? StatsChanged;
    public IReadOnlyList<BalancerEndpoint> Endpoints => _endpoints.Values.OrderBy(e => e.CloneId).ToArray();
    public IReadOnlyList<LoadBalancerSession> Sessions => _sessions.Values.OrderBy(s => s.Id).ToArray();

    public void RegisterEndpoint(int cloneId, string host, int port, CloneInfo? clone = null)
    {
        _endpoints[cloneId] = new BalancerEndpoint(cloneId, host, port) { Clone = clone };
        _log.Info(LogCategories.Socks5, $"Endpoint registered: clone #{cloneId} → {host}:{port}.");
        Notify();
    }

    public void SetEndpointHealth(int cloneId, bool healthy)
    {
        if (!_endpoints.TryGetValue(cloneId, out var endpoint))
        {
            return;
        }

        lock (endpoint.Sync)
        {
            if (healthy)
            {
                endpoint.ConsecutiveFailures = 0;
            }

            if (endpoint.Healthy == healthy)
            {
                return;
            }

            endpoint.Healthy = healthy;
        }

        _log.Info(LogCategories.Socks5, $"Clone #{cloneId} {(healthy ? "restored to" : "ejected from")} the pool.");
        Notify();
    }

    public void UnregisterEndpoint(int cloneId)
    {
        if (_endpoints.TryRemove(cloneId, out _))
        {
            _log.Info(LogCategories.Socks5, $"Endpoint unregistered: clone #{cloneId}.");
            Notify();
        }
    }

    public void ClearEndpoints()
    {
        _endpoints.Clear();
        Notify();
    }

    public async Task StartAsync(LoadBalancerSettings settings, CancellationToken cancellationToken, int? channelOpenTimeoutSeconds = null)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_listener is not null)
            {
                throw new InvalidOperationException("The SOCKS5 load balancer was already started.");
            }

            var listener = new TcpListener(IPAddress.Loopback, _port) { ExclusiveAddressUse = true };
            try { listener.Start(512); }
            catch { listener.Stop(); throw; }

            ListenPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _strategy = LoadBalancingStrategyFactory.Create(settings.Strategy);
            _lifetime = new CancellationTokenSource();
            _listener = listener;
            var timeouts = new Socks5Timeouts(settings.ConnectTimeoutSeconds, channelOpenTimeoutSeconds ?? settings.ConnectTimeoutSeconds);
            _acceptLoop = AcceptLoopAsync(listener, settings, timeouts, _lifetime.Token);
            _log.Info(LogCategories.Socks5, $"SOCKS5 listening on 127.0.0.1:{ListenPort} ({_strategy.Name}, limit {settings.MaxConnections}).");
            Notify();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_lifetime is null)
            {
                return;
            }

            await _lifetime.CancelAsync().ConfigureAwait(false);
            _listener?.Stop();
            try
            {
                await _acceptLoop!.ConfigureAwait(false);
            }
            finally
            {
                _lifetime.Dispose();
                _lifetime = null;
                _listener = null;
                _acceptLoop = null;
                _log.Info(LogCategories.Socks5, "SOCKS5 load balancer stopped.");
                Notify();
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task VerifyRoutedConnectionAsync(IPAddress localAddress, IPEndPoint destination, int processId,
        CancellationToken cancellationToken)
    {
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listenPort = ListenPort;
        using var probe = new TcpClient(destination.AddressFamily);
        probe.Client.Bind(new IPEndPoint(localAddress, 0));
        UpstreamConnected += OnConnected;
        try
        {
            // HEV's TCP stack can accept the local connection before the upstream SOCKS CONNECT succeeds.
            await probe.ConnectAsync(destination.Address, destination.Port, cancellationToken).ConfigureAwait(false);
            await confirmed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            UpstreamConnected -= OnConnected;
        }

        void OnConnected(Socks5ConnectRequest request, int sourcePort)
        {
            if (!confirmed.Task.IsCompleted && request.Port == destination.Port && IPAddress.TryParse(request.Host, out var target) &&
                destination.Address.Equals(target.IsIPv4MappedToIPv6 ? target.MapToIPv4() : target) &&
                LoopbackTcpConnection.IsOwnedBy(sourcePort, listenPort, processId))
            {
                confirmed.TrySetResult();
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, LoadBalancerSettings settings, Socks5Timeouts timeouts, CancellationToken token)
    {
        using var slots = new SemaphoreSlim(settings.MaxConnections);
        var workers = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (!token.IsCancellationRequested)
                {
                    _log.Warn(LogCategories.Socks5, $"Accept failed: {ex.Message}");
                    await Task.Delay(200, token).ConfigureAwait(false);
                    continue;
                }

                if (!slots.Wait(0))
                {
                    Interlocked.Increment(ref _rejected);
                    client.Dispose();
                    continue;
                }

                workers.RemoveAll(worker => worker.IsCompletedSuccessfully);
                workers.Add(HandleClientAsync(client, settings, timeouts, slots, token));
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Listener shutdown.
        }
        finally
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(TcpClient client, LoadBalancerSettings settings, Socks5Timeouts timeouts,
        SemaphoreSlim slots, CancellationToken token)
    {
        LoadBalancerSession? session = null;
        BalancerEndpoint? endpoint = null;
        TcpClient? upstream = null;
        NetworkStream? upstreamStream = null;
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            Socks5ConnectRequest? request;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                handshake.CancelAfter(timeouts.Negotiation);
                request = await Socks5Protocol.NegotiateAsync(stream, handshake.Token).ConfigureAwait(false)
                    ? await Socks5Protocol.ReadConnectRequestAsync(stream, handshake.Token).ConfigureAwait(false)
                    : null;
            }

            if (request is null)
            {
                return;
            }

            var reply = Socks5Protocol.BuildReply(Socks5Protocol.ReplyHostUnreachable);
            var candidates = _strategy.Order(Endpoints.Where(candidate => candidate.Healthy).ToArray());
            var attempts = 0;
            foreach (var candidate in candidates)
            {
                if (!candidate.Healthy || !_endpoints.TryGetValue(candidate.CloneId, out var current) || !ReferenceEquals(current, candidate))
                {
                    continue;
                }

                if (attempts++ >= settings.UpstreamRetries)
                {
                    break;
                }

                TcpClient? pending = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                var negotiated = false;
                try
                {
                    var started = Stopwatch.GetTimestamp();
                    NetworkStream pendingStream;
                    using (var negotiation = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        negotiation.CancelAfter(timeouts.Negotiation);
                        await pending.ConnectAsync(candidate.Host, candidate.Port, negotiation.Token).ConfigureAwait(false);
                        pendingStream = pending.GetStream();
                        negotiated = await Socks5Protocol.SelectNoAuthenticationAsync(pendingStream, negotiation.Token).ConfigureAwait(false);
                    }
                    if (!negotiated)
                    {
                        throw new IOException("The upstream declined the SOCKS5 handshake.");
                    }

                    using var channel = CancellationTokenSource.CreateLinkedTokenSource(token);
                    channel.CancelAfter(timeouts.UpstreamReply);
                    reply = await Socks5Protocol.RequestConnectAsync(pendingStream, request, channel.Token).ConfigureAwait(false);
                    if (reply[1] != Socks5Protocol.ReplySuccess)
                    {
                        continue; // Destination-specific failures do not mean the whole clone is down.
                    }

                    upstream = pending;
                    upstreamStream = pendingStream;
                    pending = null;
                    endpoint = candidate;
                    if (candidate.Clone is { } clone)
                    {
                        clone.LatencyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    }

                    break;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException)
                {
                    if (!negotiated)
                    {
                        NoteFailure(candidate, ex);
                    }
                    else
                    {
                        var reason = ex is OperationCanceledException ? "timed out waiting for the clone's CONNECT reply" : ex.Message;
                        _log.Debug(LogCategories.Socks5, $"Clone #{candidate.CloneId} CONNECT to {request} failed: {reason}");
                    }

                    reply = Socks5Protocol.BuildReply(ex is SocketException socket ? Socks5Protocol.ToReplyCode(socket) : Socks5Protocol.ReplyHostUnreachable);
                }
                finally
                {
                    pending?.Dispose();
                }
            }

            if (endpoint is null || upstream is null || upstreamStream is null)
            {
                await stream.WriteAsync(reply, token).ConfigureAwait(false);
                return;
            }

            session = new LoadBalancerSession
            {
                Id = Interlocked.Increment(ref _sessionCounter), Target = request.ToString(),
                CloneId = endpoint.CloneId, StartedUtc = DateTime.UtcNow,
            };
            lock (endpoint.Sync)
            {
                endpoint.ConsecutiveFailures = 0;
                endpoint.LastUsedUtc = session.StartedUtc;
            }

            ChangeActiveCount(endpoint, 1);
            _sessions[session.Id] = session;
            Interlocked.Increment(ref _accepted);
            Notify();
            _log.Debug(LogCategories.Socks5, $"Session #{session.Id}: {request} → clone #{endpoint.CloneId}.");

            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            var idle = TimeSpan.FromSeconds(settings.IdleTimeoutSeconds);
            lifetime.CancelAfter(idle);
            await stream.WriteAsync(reply, lifetime.Token).ConfigureAwait(false);
            UpstreamConnected?.Invoke(request, ((IPEndPoint)client.Client.RemoteEndPoint!).Port);
            await Task.WhenAll(
                RelayAsync(stream, upstreamStream, upstream.Client, session, endpoint, upload: true, idle, lifetime),
                RelayAsync(upstreamStream, stream, client.Client, session, endpoint, upload: false, idle, lifetime)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Debug(LogCategories.Socks5, $"Session ended: {ex.Message}");
        }
        finally
        {
            upstream?.Dispose();
            client.Dispose();
            slots.Release();
            if (session is not null)
            {
                ChangeActiveCount(endpoint!, -1);
                _sessions.TryRemove(session.Id, out _);
                Notify();
            }
            else
            {
                Interlocked.Increment(ref _rejected);
            }
        }
    }

    private void NoteFailure(BalancerEndpoint endpoint, Exception error)
    {
        lock (endpoint.Sync)
        {
            endpoint.LastFailureUtc = DateTime.UtcNow;
            endpoint.ConsecutiveFailures++;
            // The next successful health probe makes the clone eligible again.
            if (error is SocketException { SocketErrorCode: SocketError.ConnectionRefused } || endpoint.ConsecutiveFailures >= 2)
            {
                endpoint.Healthy = false;
            }
        }

        _log.Warn(LogCategories.Socks5, $"Clone #{endpoint.CloneId} SOCKS5 transport: {error.Message}");
        Notify();
    }

    private static void ChangeActiveCount(BalancerEndpoint endpoint, int delta)
    {
        lock (endpoint.Sync)
        {
            endpoint.ActiveConnections += delta;
            endpoint.Clone?.ChangeActiveConnections(delta);
        }
    }

    private async Task RelayAsync(Stream input, Stream output, Socket destination, LoadBalancerSession session,
        BalancerEndpoint endpoint, bool upload, TimeSpan idle, CancellationTokenSource lifetime)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var received = await input.ReadAsync(buffer.AsMemory(), lifetime.Token).ConfigureAwait(false);
                if (received == 0)
                {
                    destination.Shutdown(SocketShutdown.Send);
                    return;
                }

                lifetime.CancelAfter(idle);
                await output.WriteAsync(buffer.AsMemory(0, received), lifetime.Token).ConfigureAwait(false);
                lock (endpoint.Sync)
                {
                    if (upload)
                    {
                        endpoint.BytesSent += received;
                        session.BytesUp += received;
                        Interlocked.Add(ref _bytesUp, received);
                    }
                    else
                    {
                        endpoint.BytesReceived += received;
                        session.BytesDown += received;
                        Interlocked.Add(ref _bytesDown, received);
                    }

                    endpoint.Clone?.AddTraffic(upload, received);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
    }

    private void Notify() => StatsChanged?.Invoke(this, EventArgs.Empty);
}
