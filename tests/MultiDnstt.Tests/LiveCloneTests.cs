using System.Collections.Concurrent;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;
using MultiDnstt.Core.Tunnel;
using Xunit;

namespace MultiDnstt.Tests;

public class LiveCloneTests
{
    [Fact]
    public async Task StartAllLaunchesReadyClonesWhileAnotherResolverIsBeingPrepared()
    {
        var configuration = new FakeConfigurationService();
        var profile = configuration.ActiveProfile!;
        profile.CloneCount = 2;
        var log = new FakeLogService();
        var endpoints = new TestEndpoints();
        var routes = new ResolverPreparation();
        var clones = new CloneManager(log, configuration, endpoints, endpoints, new SocksLoadBalancer(log), endpoints, routes);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var allowSlowResolver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await clones.StartAllAsync(token, profile);
            await WaitForAsync(clones, () => clones.Snapshot.All(clone => clone.IsConnected), token);
            await clones.StopCloneAsync(0, token);
            await clones.StopCloneAsync(1, token);
            var saved = profile.DeepClone();
            saved.CloneOverrides[0] = new CloneSettings { Resolver = new("slow.test:53") };
            configuration.SaveProfile(saved);
            routes.BeforePrepare = (transport, cancellation) => transport.ResolverAddress == "slow.test:53"
                ? allowSlowResolver.Task.WaitAsync(cancellation) : Task.CompletedTask;

            var starts = clones.StartAllAsync(token);
            try
            {
                await WaitForAsync(clones, () => clones.Snapshot[1].IsConnected, token);
                Assert.False(starts.IsCompleted);
                Assert.Equal(1, endpoints.Starts[0]);
            }
            finally
            {
                allowSlowResolver.TrySetResult();
                await starts;
            }
            await WaitForAsync(clones, () => clones.Snapshot[0].IsConnected, token);
        }
        finally { await clones.StopAllAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task RoutingFollowsTheFirstAndLastHealthyCloneEvenWhileAProbeIsPending()
    {
        var configuration = new FakeConfigurationService();
        configuration.ActiveProfile!.CloneCount = 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var allowSecondClone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoints = new TestEndpoints
        {
            BeforeStart = (context, cancellation) => context.Id == 1
                ? allowSecondClone.Task.WaitAsync(cancellation) : Task.CompletedTask,
        };
        var routing = new TestRouting();
        var log = new FakeLogService();
        var balancer = new SocksLoadBalancer(log, 0);
        var clones = new CloneManager(log, configuration, endpoints, endpoints, balancer, endpoints, routing);
        var connection = new ConnectionManager(clones, endpoints, balancer, routing, routing, routing, configuration, log);

        try
        {
            Assert.Null(await connection.ConnectAsync(token));
            await WaitForStateAsync(connection, ConnectionState.Connected, token);
            Assert.Equal(1, routing.Starts);
            Assert.True(routing.IsApplied);
            Assert.True(clones.Snapshot[0].IsConnected);
            Assert.False(clones.Snapshot[1].IsConnected);
            await routing.ProbeStarted.Task.WaitAsync(token);

            allowSecondClone.TrySetResult();
            await WaitForAsync(clones, () => clones.Snapshot[1].IsConnected, token);
            await clones.StopCloneAsync(0, token);
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            Assert.True(connection.IsConnected);
            Assert.Equal(0, routing.Stops);

            await clones.StopCloneAsync(1, token);
            await WaitForStateAsync(connection, ConnectionState.Stopped, token);
            Assert.False(routing.IsApplied);
            Assert.Equal(1, routing.Stops);
            Assert.True(balancer.IsRunning);
            Assert.NotNull(connection.ActiveProfileName);

            await clones.StartCloneAsync(1, token);
            await WaitForStateAsync(connection, ConnectionState.Connected, token);
            Assert.True(routing.IsApplied);
            Assert.Equal(2, routing.Starts);
            Assert.Equal(1, routing.Stops);
        }
        finally { await connection.DisconnectAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task LosingTheLastCloneCancelsAnInProgressWintunStartup()
    {
        var configuration = new FakeConfigurationService();
        configuration.ActiveProfile!.CloneCount = 1;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var endpoints = new TestEndpoints();
        var waitForAdapter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routing = new TestRouting { AdapterReady = waitForAdapter.Task };
        var log = new FakeLogService();
        var balancer = new SocksLoadBalancer(log, 0);
        var clones = new CloneManager(log, configuration, endpoints, endpoints, balancer, endpoints, routing);
        var connection = new ConnectionManager(clones, endpoints, balancer, routing, routing, routing, configuration, log);

        try
        {
            Assert.Null(await connection.ConnectAsync(token));
            await routing.AdapterRequested.Task.WaitAsync(token);
            Assert.True(routing.IsRunning);
            await clones.StopCloneAsync(0, token);
            await WaitForStateAsync(connection, ConnectionState.Stopped, token);
            Assert.False(routing.IsRunning);
            Assert.False(routing.IsApplied);
            Assert.Equal(1, routing.Stops);
        }
        finally { await connection.DisconnectAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(TunnelMode.SocksOnly)]
    [InlineData(TunnelMode.FullTunnel)]
    public async Task StartSelectedReplacesARetryingEndpointAndKeepsItsPeerConnected(TunnelMode mode)
    {
        var configuration = new FakeConfigurationService();
        var profile = configuration.ActiveProfile!;
        profile.Network.Mode = mode;
        profile.CloneCount = 2;
        profile.Timeouts.ReconnectIntervalSeconds = profile.Timeouts.MaxBackoffSeconds = 120;
        profile.CloneOverrides[1] = new CloneSettings { Resolver = new("unavailable.test:53") };
        var log = new FakeLogService();
        var balancer = new SocksLoadBalancer(log);
        var endpoints = new TestEndpoints();
        var routes = new ResolverPreparation();
        var clones = new CloneManager(log, configuration, endpoints, endpoints, balancer, endpoints, routes);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            await clones.StartAllAsync(token, profile);
            await WaitForAsync(clones, () => clones.Snapshot[0].State == ConnectionState.Connected && clones.Snapshot[1].State == ConnectionState.TunnelFailed, token);
            var peer = Assert.Single(balancer.Endpoints);
            var saved = profile.DeepClone();
            saved.Ports.CloneSocksPortBase += 100; // A global change is for the next connection.
            saved.CloneOverrides[1] = new CloneSettings
            {
                Dnstt = saved.Dnstt with { Domain = "second.test", ResolverAddress = "192.0.2.53:53", PublicKey = new string('b', 64) },
                Ssh = saved.Ssh with { Host = "second-ssh.test", Username = "second", Password = "new password" },
            };
            saved.Ssh.Host = ""; // An unrelated invalid draft must not prevent starting a valid clone.
            configuration.SaveProfile(saved);
            clones.Configure(saved);
            await clones.StartCloneAsync(1, token);
            await WaitForAsync(clones, () => clones.Snapshot[1].State == ConnectionState.Connected, token);
            var current = clones.Contexts[1];
            Assert.Equal(saved.CloneOverrides[1].Dnstt, current.Profile.Dnstt);
            Assert.Equal(saved.CloneOverrides[1].Ssh, current.Profile.Ssh);
            Assert.Equal(profile.Ports.CloneSocksPortBase + 1, current.SocksPort);
            Assert.Equal(2, balancer.Endpoints.Count);
            Assert.Same(peer, balancer.Endpoints[0]);
            Assert.Equal(2, endpoints.Starts[1]);

            await clones.StartCloneAsync(1, token);
            Assert.Equal(2, endpoints.Starts[1]); // Repeated Start on an unchanged healthy clone is a no-op.
            saved.CloneOverrides[1].Ssh!.Password = "replacement";
            configuration.SaveProfile(saved);
            await clones.StartCloneAsync(1, token);
            await WaitForAsync(clones, () => current.Info.State == ConnectionState.Connected, token);
            Assert.Equal("replacement", current.Profile.Ssh.Password);
            Assert.Equal(3, endpoints.Starts[1]);

            if (mode != TunnelMode.SocksOnly)
            {
                Assert.Contains("192.0.2.53:53", routes.Prepared);
                var working = balancer.Endpoints[1];
                saved.CloneOverrides[1].Dnstt!.ResolverAddress = "no-route.test:53";
                configuration.SaveProfile(saved);
                await Assert.ThrowsAsync<IOException>(() => clones.RestartCloneAsync(1, token));
                Assert.Same(working, balancer.Endpoints[1]);
            }
            else { Assert.Empty(routes.Prepared); }

            await clones.StopCloneAsync(1, token);
            saved.CloneOverrides[1].Dnstt!.ResolverAddress = "192.0.2.54:53";
            configuration.SaveProfile(saved);
            await clones.StartCloneAsync(1, token);
            await WaitForAsync(clones, () => current.Info.State == ConnectionState.Connected, token);
            Assert.Equal("192.0.2.54:53", current.Info.ResolverAddress);
            Assert.Same(peer, balancer.Endpoints[0]);
            Assert.Equal(1, endpoints.Starts[0]);
        }
        finally { await clones.StopAllAsync(CancellationToken.None); }
    }

    [Theory]
    [InlineData(ResolverAssignmentMode.Evenly)]
    [InlineData(ResolverAssignmentMode.Randomly)]
    public async Task ResolverListSpreadsClonesAndKeepsAssignmentsForTheConnection(ResolverAssignmentMode mode)
    {
        var configuration = new FakeConfigurationService();
        var profile = configuration.ActiveProfile!;
        string[] addresses = ["192.0.2.1:53", "192.0.2.2:53", "192.0.2.3:53"];
        profile.ResolverList = new() { Mode = mode, Addresses = [.. addresses] };
        profile.CloneOverrides[1] = new CloneSettings
        {
            Dnstt = profile.Dnstt with { Domain = "second.test", PublicKey = new string('b', 64) },
            Resolver = new("old.test:53"),
            Ssh = profile.Ssh with { Username = "second" },
        };
        var log = new FakeLogService();
        var endpoints = new TestEndpoints();
        var routes = new ResolverPreparation();
        var clones = new CloneManager(log, configuration, endpoints, endpoints, new SocksLoadBalancer(log), endpoints, routes);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        try
        {
            await clones.StartAllAsync(token, profile);
            await WaitForAsync(clones, () => clones.Snapshot.All(clone => clone.IsConnected), token);
            var order = clones.Snapshot.Take(3).Select(clone => clone.ResolverAddress).ToArray();
            Assert.Equal(addresses, profile.ResolverList.Addresses);
            Assert.Equal(addresses.Order(), order.Order());
            if (mode == ResolverAssignmentMode.Evenly) { Assert.Equal(addresses, order); }
            Assert.Equal(order[0], clones.Snapshot[3].ResolverAddress);
            Assert.All(addresses, address => Assert.Contains(address, routes.Prepared));
            var second = clones.Contexts[1];
            Assert.Equal(profile.CloneOverrides[1].Dnstt! with { ResolverAddress = order[1] }, second.Profile.Dnstt);
            Assert.Equal(profile.CloneOverrides[1].Ssh, second.Profile.Ssh);

            var saved = profile.DeepClone();
            saved.ResolverList.Addresses = ["192.0.2.4:53"];
            saved.CloneOverrides[1].Dnstt!.Domain = "new-domain.test";
            configuration.SaveProfile(saved);
            await clones.StartCloneAsync(1, token);
            await clones.SetCloneCountAsync(5, token);
            await WaitForAsync(clones, () => clones.Snapshot.All(clone => clone.IsConnected), token);
            Assert.Equal(order[1], second.Info.ResolverAddress);
            Assert.Equal("new-domain.test", second.Info.ServerDomain);
            Assert.Equal(order[1], clones.Snapshot[4].ResolverAddress);
            Assert.Equal(1, endpoints.Starts[0]);

            await clones.StopAllAsync(token);
            await clones.StartAllAsync(token, saved);
            Assert.All(clones.Snapshot, clone => Assert.Equal("192.0.2.4:53", clone.ResolverAddress));
        }
        finally { await clones.StopAllAsync(CancellationToken.None); }
    }

    [Fact]
    public void BulkResolverEditsPreserveServersCredentialsInheritanceAndInactiveOverrides()
    {
        var profile = FakeConfigurationService.CreateValidProfile();
        profile.CloneCount = 3;
        var second = profile.Dnstt with { Domain = "second.test", PublicKey = new string('c', 64) };
        var secondSsh = profile.Ssh with { Password = "separate password" };
        profile.CloneOverrides[1] = new CloneSettings { Dnstt = second with { }, Ssh = secondSsh };
        profile.CloneOverrides[2] = new CloneSettings { Resolver = new("third.test:53") };
        profile.CloneOverrides[3] = new CloneSettings { Resolver = new("inactive.test:53") };
        profile.Dnstt.Domain = "changed-default.test";
        Assert.Equal("changed-default.test", profile.ForClone(2).Dnstt.Domain);
        Assert.Equal("third.test:53", profile.DeepClone().ForClone(2).Dnstt.ResolverAddress);

        const string address = "resolver.test:53";
        profile.ApplyResolverToAll(address);
        Assert.All(Enumerable.Range(0, 3), id => Assert.Equal(address, profile.ForClone(id).Dnstt.ResolverAddress));
        Assert.Equal(second with { ResolverAddress = address }, profile.ForClone(1).Dnstt);
        Assert.Same(secondSsh, profile.CloneOverrides[1].Ssh);
        Assert.False(profile.CloneOverrides.ContainsKey(0));
        Assert.False(profile.CloneOverrides.ContainsKey(2));
        Assert.Equal("inactive.test:53", profile.ForClone(3).Dnstt.ResolverAddress);
    }

    private static async Task WaitForAsync(CloneManager clones, Func<bool> ready, CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs args) { if (ready()) { signal.TrySetResult(); } }
        clones.ClonesChanged += Check;
        try
        {
            Check(null, EventArgs.Empty);
            await signal.Task.WaitAsync(token);
        }
        finally { clones.ClonesChanged -= Check; }
    }

    private static async Task WaitForStateAsync(ConnectionManager connection, ConnectionState state, CancellationToken token)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs args) { if (connection.State == state) { signal.TrySetResult(); } }
        connection.StatusChanged += Check;
        try
        {
            Check(null, EventArgs.Empty);
            await signal.Task.WaitAsync(token);
        }
        finally { connection.StatusChanged -= Check; }
    }

    private sealed class TestEndpoints : IDnsttService, ISshSessionService, IHealthMonitor
    {
        public ConcurrentDictionary<int, int> Starts { get; } = new();
        public Func<CloneContext, CancellationToken, Task>? BeforeStart { get; init; }

        public Task StartAsync(CloneContext context, CancellationToken token)
        {
            Starts.AddOrUpdate(context.Id, 1, (_, n) => n + 1);
            return context.Profile.Dnstt.ResolverAddress == "unavailable.test:53"
                ? Task.FromException(new IOException("Resolver unavailable")) : BeforeStart?.Invoke(context, token) ?? Task.CompletedTask;
        }

        public Task StopAsync(CloneContext context) => Task.CompletedTask;
        public bool IsRunning(CloneContext context) => true;
        public Task WaitForExitAsync(CloneContext context, CancellationToken token) => Task.Delay(Timeout.Infinite, token);
        public string BuildArguments(Profile profile, int localPort) => throw new NotSupportedException();
        public Task ConnectAsync(CloneContext context, CancellationToken token) => Task.CompletedTask;
        public Task DisconnectAsync(CloneContext context) => Task.CompletedTask;
        public Task WaitForDisconnectAsync(CloneContext context, CancellationToken token) => Task.Delay(Timeout.Infinite, token);
        public bool IsForwarding(CloneContext context) => true;
        public Task<HealthProbeResult> ProbeAsync(CloneContext context, CancellationToken token) => Task.FromResult(new HealthProbeResult(true, ""));
    }

    private sealed class ResolverPreparation : INetworkConfigurationService
    {
        public ConcurrentBag<string> Prepared { get; } = [];
        public Func<DnsttSettings, CancellationToken, Task>? BeforePrepare { get; set; }
        public Task EnsureResolverAsync(Profile profile, CancellationToken token)
        {
            var transport = profile.Dnstt;
            Prepared.Add(transport.ResolverAddress);
            return transport.ResolverAddress == "no-route.test:53"
                ? Task.FromException(new IOException("No physical route")) : BeforePrepare?.Invoke(transport, token) ?? Task.CompletedTask;
        }

        public bool IsApplied => true;
        public bool ResolverRoutesBlocked => false;
        public bool HasPendingChanges => true;
        public string AdapterName => "test";
        public Task ApplyAsync(Profile profile, WintunDevice device, WintunAdapter adapter, CancellationToken token,
            Func<IEnumerable<DnsttSettings>>? currentTransports = null) => throw new NotSupportedException();
        public Task RestoreIfPendingAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<NetworkVerification> VerifyAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class TestRouting : IHevSocks5TunnelService, IWintunService, INetworkConfigurationService
    {
        private volatile bool _running;
        private volatile bool _applied;
        private readonly TaskCompletionSource<NetworkVerification> _probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AdapterRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task AdapterReady { get; init; } = Task.CompletedTask;
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool IsRunning => _running;
        public int? ProcessId => _running ? Environment.ProcessId : null;
        public bool IsApplied => _applied;
        public bool HasPendingChanges => _applied;
        public bool ResolverRoutesBlocked => false;
        public string AdapterName => "test";

        public Task StartAsync(Profile profile, WintunDevice device, int socksPort, CancellationToken token)
        {
            Starts++;
            _running = true;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            if (_running) { Stops++; }
            _running = false;
            return Task.CompletedTask;
        }

        public void CheckAvailability(WintunDevice device) { }

        public async Task<WintunAdapter> WaitForAdapterAsync(WintunDevice device, IHevSocks5TunnelService owner, CancellationToken token)
        {
            AdapterRequested.TrySetResult();
            await AdapterReady.WaitAsync(token);
            return new WintunAdapter(device.Name, Guid.NewGuid(), 47);
        }

        public bool IsUp(WintunAdapter adapter) => _running;
        public Task RemoveAsync(WintunDevice device, CancellationToken token) => Task.CompletedTask;

        public Task ApplyAsync(Profile profile, WintunDevice device, WintunAdapter adapter, CancellationToken token,
            Func<IEnumerable<DnsttSettings>>? currentTransports = null)
        {
            token.ThrowIfCancellationRequested();
            _applied = true;
            return Task.CompletedTask;
        }

        public Task EnsureResolverAsync(Profile profile, CancellationToken token) => Task.CompletedTask;

        public Task RestoreIfPendingAsync(CancellationToken token)
        {
            _applied = false;
            return Task.CompletedTask;
        }

        public Task<NetworkVerification> VerifyAsync(CancellationToken token)
        {
            ProbeStarted.TrySetResult();
            return _probe.Task.WaitAsync(token);
        }
    }
}
