using System.Collections.Concurrent;
using System.Diagnostics;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;

namespace MultiDnstt.Core.Tunnel;

public interface ICloneManager
{
    IReadOnlyList<CloneContext> Contexts { get; }
    IReadOnlyList<CloneInfo> Snapshot { get; }
    int CloneCount { get; }
    event EventHandler? ClonesChanged;
    void Configure(Profile? profile);
    Task StartAllAsync(CancellationToken cancellationToken, Profile? profile = null);
    Task StartCloneAsync(int cloneId, CancellationToken cancellationToken, string? expectedProfile = null);
    Task StopAllAsync(CancellationToken cancellationToken, bool preserveFailures = false);
    Task StopCloneAsync(int cloneId, CancellationToken cancellationToken);
    Task RestartCloneAsync(int cloneId, CancellationToken cancellationToken);
    Task SetCloneCountAsync(int count, CancellationToken cancellationToken);
}

public sealed class CloneManager : ICloneManager
{
    private readonly ILogService _log;
    private readonly IDnsttService _dnstt;
    private readonly ISshSessionService _ssh;
    private readonly ISocksLoadBalancer _balancer;
    private readonly IHealthMonitor _health;
    private readonly IConfigurationService _configuration;
    private readonly INetworkConfigurationService _network;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly ConcurrentDictionary<int, Worker> _workers = new();
    private CloneContext[] _contexts = [];
    private Profile _profile = new();
    private bool _active;

    private sealed record Worker(CancellationTokenSource Cancellation, Task Loop);

    public CloneManager(ILogService log, IConfigurationService configuration, IDnsttService dnstt,
        ISshSessionService ssh, ISocksLoadBalancer balancer, IHealthMonitor health, INetworkConfigurationService network)
    {
        _log = log;
        _dnstt = dnstt;
        _ssh = ssh;
        _balancer = balancer;
        _health = health;
        _configuration = configuration;
        _network = network;
        Configure(configuration.ActiveProfile);
    }

    public event EventHandler? ClonesChanged;

    public IReadOnlyList<CloneContext> Contexts
    {
        get { lock (_gate) { return _contexts; } }
    }

    public IReadOnlyList<CloneInfo> Snapshot => Contexts.Select(context => context.Info).ToArray();

    public int CloneCount => Contexts.Count;

    public void Configure(Profile? profile)
    {
        lock (_gate)
        {
            if (_active)
            {
                return; // Each clone adopts saved endpoint edits on explicit start. Shared settings belong to the run.
            }

            if (profile is null)
            {
                _profile = new Profile();
                _contexts = [];
            }
            else
            {
                SetProfile(profile);
            }
        }

        Notify();
    }

    private void SetProfile(Profile profile, bool shuffleResolverList = false)
    {
        _profile = profile.DeepClone();
        if (shuffleResolverList && _profile.ResolverList.Mode == ResolverAssignmentMode.Randomly)
        {
            Random.Shared.Shuffle(_profile.ResolverList.Addresses);
        }

        _contexts = Enumerable.Range(0, CloneLimits.Clamp(_profile.CloneCount)).Select(id => CreateContext(id, _profile)).ToArray();
    }

    public async Task StartAllAsync(CancellationToken cancellationToken, Profile? profile = null)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (profile is not null)
                {
                    if (_active)
                    {
                        throw new InvalidOperationException("Stop the current profile before starting another.");
                    }

                    var validation = ProfileValidator.Validate(profile);
                    if (!validation.IsValid)
                    {
                        throw new InvalidOperationException(string.Join(" ", validation.Errors));
                    }

                    SetProfile(profile, shuffleResolverList: true);
                    _active = true;
                }
                else if (!_active)
                {
                    throw new InvalidOperationException("Connect the profile before starting its clones.");
                }
            }

            Notify();
            if (profile is not null)
            {
                foreach (var context in Contexts) { Launch(context); }
                return;
            }

            var saved = SavedEndpoints();
            var results = await Task.WhenAll(Contexts.Select(context => StartAvailableCloneAsync(context, saved, cancellationToken)))
                .ConfigureAwait(false);
            var errors = results.OfType<string>().ToArray();
            if (errors.Length > 0) { throw new InvalidOperationException(string.Join(Environment.NewLine, errors)); }
        }
        finally
        {
            _changes.Release();
        }
    }

    public Task StartCloneAsync(int cloneId, CancellationToken cancellationToken, string? expectedProfile = null) =>
        ChangeCloneAsync(cloneId, stop: false, start: true, cancellationToken, expectedProfile);

    public Task StopCloneAsync(int cloneId, CancellationToken cancellationToken) =>
        ChangeCloneAsync(cloneId, stop: true, start: false, cancellationToken);

    public Task RestartCloneAsync(int cloneId, CancellationToken cancellationToken) =>
        ChangeCloneAsync(cloneId, stop: true, start: true, cancellationToken);

    private async Task ChangeCloneAsync(int cloneId, bool stop, bool start, CancellationToken cancellationToken, string? expectedProfile = null)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = Contexts.FirstOrDefault(clone => clone.Id == cloneId);
            if (!_active)
            {
                throw new InvalidOperationException("Connect the profile before controlling an individual clone.");
            }
            if (context is null)
            {
                throw new InvalidOperationException($"Clone #{cloneId} is outside the running clone count.");
            }
            if (expectedProfile is not null && !string.Equals(_profile.Name, expectedProfile, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Profile '{expectedProfile}' is not the running connection.");
            }

            if (start)
            {
                await StartConfiguredCloneAsync(context, NextSettings(context, SavedEndpoints()), stop, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await StopWorkerAsync(context).ConfigureAwait(false);
            }
        }
        finally
        {
            _changes.Release();
        }
    }

    private Profile? SavedEndpoints()
    {
        var selected = _configuration.ActiveProfile;
        if (selected is not null && string.Equals(selected.Name, _profile.Name, StringComparison.OrdinalIgnoreCase))
        {
            return selected;
        }

        // The selected profile may have changed while this connection is still running.
        try { return _configuration.LoadProfile(_profile.Name); }
        catch (FileNotFoundException) { return null; }
    }

    private Profile NextSettings(CloneContext context, Profile? saved) =>
        saved is null ? context.Profile : _profile.ForClone(context.Id, saved);

    private async Task<string?> StartAvailableCloneAsync(CloneContext context, Profile? saved, CancellationToken token)
    {
        if (_workers.TryGetValue(context.Id, out var worker) && !worker.Loop.IsCompleted && !context.Info.State.IsFailure())
        {
            return null; // Start all leaves working peers alone.
        }

        var next = NextSettings(context, saved);
        if (context.Info.State.IsTerminalFailure() && !EndpointsChanged(context, next))
        {
            return null;
        }

        try
        {
            await StartConfiguredCloneAsync(context, next, false, token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return $"Clone #{context.Id}: {ex.Message}";
        }
    }

    private static bool EndpointsChanged(CloneContext context, Profile next) =>
        context.Profile.Dnstt != next.Dnstt || context.Profile.Ssh != next.Ssh;

    private async Task StartConfiguredCloneAsync(CloneContext context, Profile next, bool restart, CancellationToken token)
    {
        if (!restart && !EndpointsChanged(context, next) && !context.Info.State.IsFailure() &&
            _workers.TryGetValue(context.Id, out var worker) && !worker.Loop.IsCompleted)
        {
            return;
        }

        var errors = new List<string>();
        ProfileValidator.ValidateEndpoint(next.Dnstt, next.Ssh, errors);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", errors));
        }

        // Prepare the replacement before disturbing a working transport or cancelling a retry.
        if (next.Network.Mode != TunnelMode.SocksOnly)
        {
            await _network.EnsureResolverAsync(next, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        await StopWorkerAsync(context).ConfigureAwait(false);
        context.UseProfile(next);
        Launch(context);
    }

    public async Task StopAllAsync(CancellationToken cancellationToken, bool preserveFailures = false)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.WhenAll(Contexts.Select(context => StopWorkerAsync(context, preserveFailures))).ConfigureAwait(false);
            _balancer.ClearEndpoints();
            lock (_gate)
            {
                _active = false;
            }
        }
        finally
        {
            _changes.Release();
        }
    }

    public async Task SetCloneCountAsync(int count, CancellationToken cancellationToken)
    {
        count = CloneLimits.Clamp(count);
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Contexts;
            var source = _active ? SavedEndpoints() ?? _profile : _profile;
            var added = Enumerable.Range(current.Count, Math.Max(0, count - current.Count))
                .Select(id => CreateContext(id, source)).ToArray();
            if (_active)
            {
                var errors = new List<string>();
                ProfileValidator.ValidatePorts(_profile.Ports, count, errors);
                foreach (var context in added)
                {
                    ProfileValidator.ValidateEndpoint(context.Profile.Dnstt, context.Profile.Ssh, errors);
                }
                if (errors.Count > 0)
                {
                    throw new InvalidOperationException(string.Join(" ", errors));
                }
            }

            await Task.WhenAll(current.Skip(count).Select(context => StopWorkerAsync(context))).ConfigureAwait(false);
            lock (_gate)
            {
                _contexts = [.. current.Take(count), .. added];
            }

            if (_active)
            {
                foreach (var context in added)
                {
                    Launch(context);
                }
            }

            Notify();
        }
        finally
        {
            _changes.Release();
        }
    }

    private CloneContext CreateContext(int id, Profile endpoints) => new(id, _profile.ForClone(id, endpoints),
        _profile.Ports.DnsttLocalPortBase + id, _profile.Ports.CloneSocksPortBase + id);

    private void Launch(CloneContext context)
    {
        if (_workers.TryGetValue(context.Id, out var previous))
        {
            if (!previous.Loop.IsCompleted) { return; }
            previous.Cancellation.Dispose();
        }

        var lifetime = new CancellationTokenSource();
        _workers[context.Id] = new Worker(lifetime, Task.Run(() => RunAsync(context, lifetime.Token)));
    }

    private async Task StopWorkerAsync(CloneContext context, bool preserveFailure = false)
    {
        var previous = context.Info.State;
        var error = context.Info.LastError;
        if (_workers.TryRemove(context.Id, out var worker))
        {
            SetState(context, ConnectionState.Stopping);
            await worker.Cancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await worker.Loop.ConfigureAwait(false);
            }
            finally
            {
                worker.Cancellation.Dispose();
            }
        }

        if (context.DnsttProcess is not null)
        {
            // Retry an unsuccessful worker cleanup before disposing or replacing its context.
            await _dnstt.StopAsync(context).ConfigureAwait(false);
        }

        var preserve = preserveFailure && previous.IsFailure();
        context.Info.LastError = preserve ? error : string.Empty;
        SetState(context, preserve ? previous : ConnectionState.Stopped);
    }

    private async Task RunAsync(CloneContext context, CancellationToken token)
    {
        var failures = 0;
        var timeouts = context.Profile.Timeouts;
        var info = context.Info;
        while (!token.IsCancellationRequested)
        {
            var failure = ConnectionState.TunnelFailed;
            var detail = string.Empty;
            try
            {
                SetState(context, ConnectionState.Starting);
                if (context.Profile.Network.Mode != TunnelMode.SocksOnly)
                {
                    // Routing may have been rebuilt between the user's start request and this attempt.
                    await _network.EnsureResolverAsync(context.Profile, token).ConfigureAwait(false);
                }
                SetState(context, ConnectionState.Connecting);
                await _dnstt.StartAsync(context, token).ConfigureAwait(false);
                SetState(context, ConnectionState.Authenticating);
                var authenticationStarted = Stopwatch.GetTimestamp();
                await _ssh.ConnectAsync(context, token).ConfigureAwait(false);
                var authenticationLatency = Stopwatch.GetElapsedTime(authenticationStarted).TotalMilliseconds;

                var probe = await _health.ProbeAsync(context, token).ConfigureAwait(false);
                if (!probe.Healthy)
                {
                    throw new IOException(probe.Reason);
                }

                token.ThrowIfCancellationRequested();
                info.ConnectedSince = DateTime.UtcNow;
                info.LastError = string.Empty;
                info.LatencyMs = authenticationLatency;
                info.Healthy = true;
                _balancer.RegisterEndpoint(context.Id, "127.0.0.1", context.SocksPort, info);
                SetState(context, ConnectionState.Connected);
                failures = 0;
                await WatchAsync(context, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                failure = Classify(context, ex);
                detail = info.DnsttStatus == "DNS error" && !string.IsNullOrEmpty(info.LastError) ? info.LastError : ex.Message;
            }
            finally
            {
                await StopComponentsAsync(context).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested)
            {
                return;
            }

            info.LastError = detail;
            if (failure == ConnectionState.AuthFailed)
            {
                info.SshStatus = "Auth failed";
            }

            SetState(context, failure);
            _log.Warn(LogCategories.Connection, $"Clone #{context.Id}: {failure.ToDisplayString()} — {detail}");
            if (failure.IsTerminalFailure())
            {
                return;
            }

            var backoff = timeouts.ReconnectIntervalSeconds * Math.Pow(2, Math.Min(failures++, 30));
            var delay = Math.Min(timeouts.MaxBackoffSeconds, backoff * (1 + Random.Shared.NextDouble() * 0.2));
            _log.Info(LogCategories.Connection, $"Clone #{context.Id} will retry in {delay:0}s.");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }

            info.ReconnectCount++;
            SetState(context, ConnectionState.Reconnecting);
        }
    }

    private async Task WatchAsync(CloneContext context, CancellationToken token)
    {
        var timeouts = context.Profile.Timeouts;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(token);
        var exited = _dnstt.WaitForExitAsync(context, watch.Token);
        var disconnected = _ssh.WaitForDisconnectAsync(context, watch.Token);
        var failures = 0;
        try
        {
            while (true)
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(timeouts.HealthIntervalSeconds), watch.Token);
                var completed = await Task.WhenAny(exited, disconnected, delay).ConfigureAwait(false);
                if (completed == exited)
                {
                    await exited.ConfigureAwait(false);
                    throw new IOException("dnstt-client exited unexpectedly. See its process log.");
                }

                if (completed == disconnected)
                {
                    await disconnected.ConfigureAwait(false);
                    throw new SSHConnectionFailedException("The SSH transport or its SOCKS5 listener stopped.");
                }

                await delay.ConfigureAwait(false);
                var probe = await _health.ProbeAsync(context, token).ConfigureAwait(false);
                context.Info.Healthy = probe.Healthy;
                context.Info.LastError = probe.Reason;
                _balancer.SetEndpointHealth(context.Id, probe.Healthy);
                failures = probe.Healthy ? 0 : failures + 1;
                if (failures >= timeouts.HealthFailureThreshold)
                {
                    throw new IOException(probe.Reason);
                }
            }
        }
        finally
        {
            await watch.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(exited, disconnected).ConfigureAwait(false); }
            catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
        }
    }

    private async Task StopComponentsAsync(CloneContext context)
    {
        _balancer.UnregisterEndpoint(context.Id);
        context.Info.Healthy = false;
        context.Info.ConnectedSince = null;
        context.Info.LatencyMs = -1;
        try
        {
            // Closing the transport also unblocks SSH channel shutdown when the network is unavailable.
            await _dnstt.StopAsync(context).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn(LogCategories.Dnstt(context.Id), ex.Message);
        }

        await _ssh.DisconnectAsync(context).ConfigureAwait(false);
    }

    private static ConnectionState Classify(CloneContext context, Exception error)
    {
        if (error is SSHAuthenticationFailedException)
        {
            return ConnectionState.AuthFailed;
        }

        if (context.Info.DnsttStatus == "DNS error")
        {
            return ConnectionState.DnsFailed;
        }

        return error is SSHConnectionFailedException
            ? ConnectionState.SshFailed
            : ConnectionState.TunnelFailed;
    }

    private void SetState(CloneContext context, ConnectionState state)
    {
        context.Info.State = state;
        Notify();
    }

    private void Notify() => ClonesChanged?.Invoke(this, EventArgs.Empty);
}
