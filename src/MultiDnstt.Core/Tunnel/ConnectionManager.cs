using System.Diagnostics;
using System.Net;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;

namespace MultiDnstt.Core.Tunnel;

public interface IConnectionManager
{
    ConnectionState State { get; }
    bool IsConnected { get; }
    string? ActiveProfileName { get; }
    event EventHandler? StatusChanged;
    Task<string?> ConnectAsync(CancellationToken cancellationToken);
    Task DisconnectAsync(CancellationToken cancellationToken);
    ConnectionStatusSnapshot GetStatus();
}

public sealed class ConnectionManager(ICloneManager clones, ISshSessionService ssh, ISocksLoadBalancer balancer,
    IHevSocks5TunnelService hev, IWintunService wintun, INetworkConfigurationService network,
    IConfigurationService configuration, ILogService log) : IConnectionManager
{
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly object _gate = new();
    private volatile ConnectionRun? _run;
    private volatile ConnectionState _state;
    private int _disconnects;
    private DateTime? _connectedSince;
    private long _lastBytesUp;
    private long _lastBytesDown;
    private DateTime _lastSample = DateTime.UtcNow;
    private double _uploadBps;
    private double _downloadBps;

    private sealed class ConnectionRun(Profile profile)
    {
        public Profile Profile { get; } = profile;
        public CancellationTokenSource Lifetime { get; } = new();
        public Task Monitor { get; set; } = Task.CompletedTask;
        public WintunDevice? Device { get; set; }
        public volatile WintunAdapter? Adapter;
    }

    public event EventHandler? StatusChanged;
    public ConnectionState State => _state;
    public bool IsConnected => State == ConnectionState.Connected;
    public string? ActiveProfileName => _run?.Profile.Name;

    public async Task<string?> ConnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (configuration.ActiveProfile is not { } profile)
        {
            return "No profile is selected.";
        }

        var validation = configuration.Validate(profile);
        if (!validation.IsValid)
        {
            return "Configuration invalid: " + string.Join(" ", validation.Errors);
        }

        ConnectionRun run;
        lock (_gate)
        {
            if (_run is not null)
            {
                return "Disconnect the current profile before starting another connection.";
            }

            if (_disconnects > 0 || !_commands.Wait(0, cancellationToken))
            {
                return "A connection operation is already in progress.";
            }

            run = new ConnectionRun(profile);
            _run = run;
        }

        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token, cancellationToken);
            var token = startup.Token;
            var failure = ConnectionState.TunnelFailed;
            string error;
            try
            {
                SetState(ConnectionState.Starting);
                await network.RestoreIfPendingAsync(token).ConfigureAwait(false);
                await balancer.StartAsync(profile.LoadBalancer, token, profile.Timeouts.ConnectionTimeoutSeconds).ConfigureAwait(false);
                await clones.StartAllAsync(token, profile).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                SetState(ConnectionState.Connecting);
                run.Monitor = Task.WhenAll(MonitorAsync(run), MonitorForwardingAsync(run));
                return null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                failure = ConnectionState.Stopped;
                error = "Connection attempt was cancelled.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
                log.Error(LogCategories.Connection, $"Connection failed: {error}", ex);
            }

            try
            {
                SetState(ConnectionState.Stopping);
                await TeardownAsync(run, preserveFailures: failure.IsFailure()).ConfigureAwait(false);
                Release(run);
                SetState(failure);
            }
            catch (Exception ex)
            {
                error += " Cleanup needs attention: " + ex.Message;
                SetState(ConnectionState.TunnelFailed);
            }
            return error;
        }
        finally
        {
            _commands.Release();
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _run?.Lifetime.Cancel();
            _disconnects++;
        }

        await _commands.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_run is null && State == ConnectionState.Stopped && !network.HasPendingChanges)
            {
                return;
            }

            SetState(ConnectionState.Stopping);
            if (_run is { } run)
            {
                try { await run.Monitor.ConfigureAwait(false); }
                catch (Exception ex) { log.Error(LogCategories.Connection, $"Connection monitor: {ex.Message}", ex); }
                await TeardownAsync(run, preserveFailures: false).ConfigureAwait(false);
                Release(run);
            }
            else
            {
                await network.RestoreIfPendingAsync(CancellationToken.None).ConfigureAwait(false);
                await clones.StopAllAsync(CancellationToken.None).ConfigureAwait(false);
            }

            clones.Configure(configuration.ActiveProfile);

            SetState(ConnectionState.Stopped);
        }
        catch
        {
            SetState(ConnectionState.TunnelFailed);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _disconnects--;
                _commands.Release();
            }
        }
    }

    private void Release(ConnectionRun run)
    {
        lock (_gate)
        {
            _run = null;
            run.Lifetime.Dispose();
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool HasUsableEndpoint() => balancer.Endpoints.Any(endpoint => endpoint.Healthy);

    private ConnectionState WaitingForClones(bool wasConnected)
    {
        var states = clones.Snapshot.Select(clone => clone.State).ToArray();
        if (states.All(state => state == ConnectionState.Stopped))
        {
            return ConnectionState.Stopped;
        }
        if (states.All(state => state.IsTerminalFailure() || state == ConnectionState.Stopped))
        {
            return ConnectionState.AuthFailed;
        }
        if (wasConnected || states.Any(state => state == ConnectionState.Reconnecting || state.IsFailure()))
        {
            return ConnectionState.Reconnecting;
        }
        return states.Contains(ConnectionState.Authenticating) ? ConnectionState.Authenticating : ConnectionState.Connecting;
    }

    private async Task<NetworkVerification> CheckForwardingAsync(Profile profile, bool routed, CancellationToken cancellationToken)
    {
        if (routed)
        {
            return await network.VerifyAsync(cancellationToken).ConfigureAwait(false);
        }

        var destination = new IPEndPoint(IPAddress.Parse(profile.Network.VerificationAddress), profile.Network.VerificationPort);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Socks5Timeouts.ForProfile(profile).ClientTimeoutMilliseconds(profile.LoadBalancer.UpstreamRetries));
        try
        {
            using var probe = await Socks5Protocol.OpenTunnelAsync(balancer.ListenPort, destination.Address, destination.Port, deadline.Token)
                .ConfigureAwait(false);
            return new(true, true, $"TCP to {destination} verified through the central SOCKS5 listener.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            var reason = ex is OperationCanceledException ? "Timed out waiting for the SOCKS5 CONNECT reply." : ex.Message;
            return new(false, false, $"SOCKS5 forwarding to {destination} could not be confirmed: {reason}");
        }
    }

    private async Task<bool> StartRoutingAsync(ConnectionRun run, CancellationToken cancellationToken)
    {
        using var availability = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var gate = new object();
        var watching = true;
        var token = availability.Token;
        balancer.StatsChanged += CancelIfNoClones;
        try
        {
            CancelIfNoClones(null, EventArgs.Empty);
            token.ThrowIfCancellationRequested();
            var device = WintunDevice.Create();
            wintun.CheckAvailability(device);
            run.Device = device;
            WintunAdapter adapter;
            using (var ready = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                ready.CancelAfter(TimeSpan.FromSeconds(run.Profile.Timeouts.TunnelReadyTimeoutSeconds));
                try
                {
                    await hev.StartAsync(run.Profile, device, balancer.ListenPort, ready.Token).ConfigureAwait(false);
                    adapter = await wintun.WaitForAdapterAsync(device, hev, ready.Token).ConfigureAwait(false);
                    run.Adapter = adapter;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("The Wintun device did not come up. See the Wintun and hev-socks5-tunnel logs.");
                }
            }

            await network.ApplyAsync(run.Profile, device, adapter, token,
                () => clones.Contexts.Select(context => context.Profile.Dnstt)).ConfigureAwait(false);
            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            balancer.StatsChanged -= CancelIfNoClones;
            lock (gate) { watching = false; }
        }

        void CancelIfNoClones(object? sender, EventArgs e)
        {
            lock (gate)
            {
                if (watching && !token.IsCancellationRequested && !HasUsableEndpoint())
                {
                    availability.Cancel();
                }
            }
        }
    }

    private async Task MonitorAsync(ConnectionRun run)
    {
        var profile = run.Profile;
        var token = run.Lifetime.Token;
        var lastFailure = Stopwatch.StartNew();
        var retryDelay = TimeSpan.Zero;
        var failures = 0;
        var wasConnected = false;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (lastFailure.Elapsed < retryDelay)
                {
                    continue;
                }

                try
                {
                    var ready = await ReconcileForwardingAsync(run, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    wasConnected |= ready;
                    SetState(ready ? ConnectionState.Connected : WaitingForClones(wasConnected));
                    failures = 0;
                    retryDelay = TimeSpan.Zero;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    log.Warn(LogCategories.Connection, $"Forwarding setup failed: {ex.Message}");
                    SetState(ConnectionState.TunnelFailed);
                    retryDelay = TimeSpan.FromSeconds(Math.Min(profile.Timeouts.MaxBackoffSeconds,
                        profile.Timeouts.ReconnectIntervalSeconds * Math.Pow(2, Math.Min(failures++, 30))));
                    lastFailure.Restart();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> ReconcileForwardingAsync(ConnectionRun run, CancellationToken token)
    {
        var profile = run.Profile;
        var routed = profile.Network.Mode != TunnelMode.SocksOnly;
        var routingReady = routed && network.IsApplied && run.Adapter is { } adapter && hev.IsRunning && wintun.IsUp(adapter);
        var hasEndpoint = HasUsableEndpoint();
        if (routed && run.Device is not null && (!hasEndpoint || !routingReady))
        {
            if (!hasEndpoint)
            {
                log.Info(LogCategories.Network, "No healthy clone remains. Restoring Windows routing while the clones retry.");
            }
            else
            {
                SetState(ConnectionState.Reconnecting);
                log.Warn(LogCategories.HevSocks5Tunnel, "The Wintun forwarding process or adapter went down.");
            }
            await StopRoutingAsync(run).ConfigureAwait(false);
            routingReady = false;
        }

        if (!HasUsableEndpoint())
        {
            return false;
        }

        if (!balancer.IsRunning)
        {
            await balancer.StopAsync().ConfigureAwait(false);
            await balancer.StartAsync(profile.LoadBalancer, token, profile.Timeouts.ConnectionTimeoutSeconds).ConfigureAwait(false);
        }

        if (routed && !routingReady && HasUsableEndpoint())
        {
            bool started;
            try
            {
                started = await StartRoutingAsync(run, token).ConfigureAwait(false);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                if (run.Device is not null)
                {
                    await TryStopRoutingAsync(run).ConfigureAwait(false);
                }
                throw;
            }

            if (!started || !HasUsableEndpoint())
            {
                if (run.Device is not null)
                {
                    await StopRoutingAsync(run).ConfigureAwait(false);
                }
                return false;
            }
        }

        return HasUsableEndpoint();
    }

    private async Task MonitorForwardingAsync(ConnectionRun run)
    {
        var token = run.Lifetime.Token;
        var profile = run.Profile;
        var routed = profile.Network.Mode != TunnelMode.SocksOnly;
        var interval = TimeSpan.FromSeconds(Math.Max(30, profile.Timeouts.HealthIntervalSeconds));
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                if (!IsConnected)
                {
                    continue;
                }

                var adapter = run.Adapter;
                try
                {
                    // A slow probe cannot delay routing changes when clones join or leave the pool.
                    var result = await CheckForwardingAsync(profile, routed, token).ConfigureAwait(false);
                    if (!result.Success && IsConnected && adapter == run.Adapter)
                    {
                        log.Warn(LogCategories.Connection, $"Forwarding check failed: {result.Detail}");
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    log.Warn(LogCategories.Connection, $"Forwarding check failed: {ex.Message}");
                }

                await Task.Delay(interval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task TryStopRoutingAsync(ConnectionRun run)
    {
        try { await StopRoutingAsync(run).ConfigureAwait(false); }
        catch (Exception ex) { log.Error(LogCategories.Network, $"Routed cleanup failed: {ex.Message}", ex); }
    }

    private async Task StopRoutingAsync(ConnectionRun run)
    {
        var journalExists = network.HasPendingChanges;
        try
        {
            // Stop the owner before removing its Wintun device and journaled network changes.
            await hev.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            await network.RestoreIfPendingAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (!journalExists && run.Device is { } device)
        {
            await wintun.RemoveAsync(device, CancellationToken.None).ConfigureAwait(false);
        }

        run.Device = null;
        run.Adapter = null;
    }

    private async Task TeardownAsync(ConnectionRun run, bool preserveFailures)
    {
        var failures = new List<string>();
        foreach (var (component, stop) in new (string, Func<Task>)[]
        {
            ("Windows routing and hev-socks5-tunnel", () => StopRoutingAsync(run)),
            ("SOCKS5 listener", balancer.StopAsync),
            ("Clones", () => clones.StopAllAsync(CancellationToken.None, preserveFailures)),
        })
        {
            try { await stop().ConfigureAwait(false); }
            catch (Exception ex)
            {
                var detail = $"{component}: {ex.Message}";
                failures.Add(detail);
                log.Error(LogCategories.Connection, detail, ex);
            }
        }

        if (failures.Count > 0)
        {
            throw new IOException(string.Join("; ", failures));
        }
    }

    private void SetState(ConnectionState state)
    {
        lock (_gate)
        {
            if (_state == state)
            {
                return;
            }

            _state = state;
            _connectedSince = state == ConnectionState.Connected ? DateTime.UtcNow : null;
        }

        log.Info(LogCategories.Connection, $"Connection state: {state.ToDisplayString()}");
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public ConnectionStatusSnapshot GetStatus()
    {
        var contexts = clones.Contexts;
        var latency = contexts.Where(clone => clone.Info.Healthy).Select(clone => clone.Info.LatencyMs).Where(value => value >= 0).ToArray();
        var bytesUp = balancer.BytesUp;
        var bytesDown = balancer.BytesDown;
        var now = DateTime.UtcNow;
        var adapter = _run?.Adapter;
        var adapterUp = adapter is not null && hev.IsRunning && wintun.IsUp(adapter);
        var endpoints = balancer.Endpoints;
        lock (_gate)
        {
            var elapsed = (now - _lastSample).TotalSeconds;
            if (elapsed >= 1)
            {
                _uploadBps = (bytesUp - _lastBytesUp) / elapsed;
                _downloadBps = (bytesDown - _lastBytesDown) / elapsed;
                _lastBytesUp = bytesUp;
                _lastBytesDown = bytesDown;
                _lastSample = now;
            }

            return new ConnectionStatusSnapshot
            {
                State = _state, ConfiguredClones = contexts.Count,
                HealthyClones = endpoints.Count(endpoint => endpoint.Healthy),
                FailedClones = contexts.Count(clone => clone.Info.State.IsFailure()),
                ActiveSshSessions = contexts.Count(ssh.IsForwarding),
                BytesReceived = bytesDown, BytesSent = bytesUp,
                DownloadSpeedBps = _downloadBps, UploadSpeedBps = _uploadBps,
                AverageLatencyMs = latency.Length > 0 ? latency.Average() : -1,
                Uptime = _connectedSince is { } connected ? now - connected : TimeSpan.Zero,
                LoadBalancerRunning = balancer.IsRunning, LoadBalancerActiveSessions = balancer.ActiveSessions,
                AdapterUp = adapterUp, AdapterName = adapter?.Name ?? "—", NetworkConfigured = network.IsApplied,
                SocksEndpoint = $"127.0.0.1:{balancer.ListenPort}",
            };
        }
    }
}
