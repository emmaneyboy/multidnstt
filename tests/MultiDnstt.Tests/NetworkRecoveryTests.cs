using System.Text.Json;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;
using MultiDnstt.Core.Services;
using Xunit;

namespace MultiDnstt.Tests;

public class NetworkRecoveryTests
{
    [Fact]
    public async Task LiveResolverAdditionsAreJournaledBeforeApplyAndSurviveAPartialFailure()
    {
        var root = Directory.CreateTempSubdirectory("multidnstt-live-routes-").FullName;
        try
        {
            var configuration = new FakeConfigurationService { RootDirectory = root };
            configuration.Settings.BinariesPath = root;
            File.WriteAllText(Path.Combine(root, "dnstt-client.exe"), ""); // Only its path is needed for the firewall rule.
            var log = new FakeLogService();
            var binaries = new BinaryLocator(configuration);
            using var children = new ChildProcessLifetime();
            var runner = new ResolverRouteRunner(root);
            var hev = new HevSocks5TunnelService(log, binaries, children);
            var network = new NetworkConfigurationService(runner, log, configuration, hev,
                new DeviceRemoval { Fail = false }, binaries, new SocksLoadBalancer(log));
            var device = WintunDevice.Create();
            var adapter = new WintunAdapter(device.Name, Guid.NewGuid(), 47);
            var profile = configuration.ActiveProfile!;
            profile.Network.TunnelDnsServers.Clear();
            var original = profile.Dnstt with { ResolverAddress = "192.0.2.1:53" };
            var replacement = original with { ResolverAddress = "192.0.2.2:53" };
            var pending = original with { ResolverAddress = "localhost:53" };
            profile.Network.VerificationAddress = "192.0.2.1";
            await network.ApplyAsync(profile, device, adapter, default, () => [original, pending]);
            Assert.Equal(new[] { "192.0.2.1" }, runner.CapturedResolvers);

            profile.Dnstt = replacement;
            runner.FailNextAddition = true;
            await Assert.ThrowsAsync<IOException>(() => network.EnsureResolverAsync(profile, default));
            Assert.True(network.IsApplied);
            await network.EnsureResolverAsync(profile, default);
            Assert.Equal(2, runner.Additions);
            await network.RestoreIfPendingAsync(default);
            Assert.Equal(new[] { "192.0.2.1/32", "192.0.2.2/32" }, runner.RestoredPrefixes);
            Assert.False(network.HasPendingChanges);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task VersionTwoJournalKeepsTheWintunDeviceIdentityUntilCleanupSucceeds()
    {
        var root = Directory.CreateTempSubdirectory("multidnstt-recovery-").FullName;
        try
        {
            var device = WintunDevice.Create();
            var journal = Path.Combine(root, "network-state.json");
            var adapter = new WintunAdapter(device.Name, Guid.NewGuid(), 47);
            await File.WriteAllTextAsync(journal, JsonSerializer.Serialize(new
            {
                Version = 2,
                Owner = device.DeviceId,
                Adapter = adapter,
                Original = new
                {
                    ResolverAddresses = Array.Empty<string>(),
                    BypassRoutes = Array.Empty<object>(),
                    DefaultRoutes = Array.Empty<object>(),
                    DnsServers = Array.Empty<object>(),
                },
                TunnelRoutes = new[] { "0.0.0.0/1", "128.0.0.0/1" },
                DnsNamespaces = new[] { "." },
                BypassMetric = 56551,
                BlockIpv6 = true,
            }));

            var configuration = new FakeConfigurationService { RootDirectory = root };
            var log = new FakeLogService();
            var binaries = new BinaryLocator(configuration);
            using var children = new ChildProcessLifetime();
            var hev = new HevSocks5TunnelService(log, binaries, children);
            var runner = new RestoreRunner();
            var wintun = new DeviceRemoval();
            var network = new NetworkConfigurationService(runner, log, configuration, hev, wintun, binaries, new SocksLoadBalancer(log));

            await Assert.ThrowsAsync<IOException>(() => network.RestoreIfPendingAsync(CancellationToken.None));
            Assert.True(network.HasPendingChanges);
            Assert.Equal(device, Assert.Single(wintun.Requests));

            wintun.Fail = false;
            await network.RestoreIfPendingAsync(CancellationToken.None);
            Assert.False(network.HasPendingChanges);
            Assert.Equal(new[] { device, device }, wintun.Requests);

            await network.RestoreIfPendingAsync(CancellationToken.None);
            Assert.Equal(2, runner.Runs);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RestoreRunner : IProcessRunner
    {
        public int Runs { get; private set; }

        public Task<CommandResult> RunAsync(string fileName, string arguments, TimeSpan timeout,
            string? category = null, CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.FromResult(new CommandResult(0, "", "", TimeSpan.Zero));
        }
    }

    private sealed class ResolverRouteRunner(string root) : IProcessRunner
    {
        private readonly Guid _physical = Guid.NewGuid();
        public bool FailNextAddition { get; set; }
        public int Additions { get; private set; }
        public string[] CapturedResolvers { get; private set; } = [];
        public string[] RestoredPrefixes { get; private set; } = [];

        public Task<CommandResult> RunAsync(string fileName, string arguments, TimeSpan timeout,
            string? category = null, CancellationToken cancellationToken = default)
        {
            var input = Directory.GetFiles(root, "network-*.tmp").Single();
            using var document = JsonDocument.Parse(File.ReadAllText(input));
            var data = document.RootElement;
            var output = "";
            if (data.TryGetProperty("Resolvers", out var resolvers))
            {
                var ips = resolvers.Deserialize<string[]>()!;
                if (!data.TryGetProperty("Live", out _))
                {
                    CapturedResolvers = ips;
                }
                output = JsonSerializer.Serialize(new
                {
                    ResolverAddresses = ips, DefaultRoutes = Array.Empty<object>(), DnsServers = Array.Empty<object>(),
                    BypassRoutes = ips.Select(ip => new { DestinationPrefix = ip + "/32", InterfaceIndex = 3, InterfaceId = _physical, NextHop = "192.0.2.254" }),
                });
            }
            else if (data.TryGetProperty("Version", out _))
            {
                RestoredPrefixes = Prefixes(data.GetProperty("Original"));
            }
            else if (!data.TryGetProperty("DnsttExecutable", out _))
            {
                Additions++;
                Assert.Equal(new[] { "192.0.2.2/32" }, Prefixes(data));
                using var journal = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "network-state.json")));
                Assert.Equal(new[] { "192.0.2.1/32", "192.0.2.2/32" }, Prefixes(journal.RootElement.GetProperty("Original")));
                if (FailNextAddition)
                {
                    FailNextAddition = false;
                    throw new IOException("Simulated failure after recording the new route");
                }
            }
            return Task.FromResult(new CommandResult(0, output, "", TimeSpan.Zero));
        }

        private static string[] Prefixes(JsonElement data) => data.GetProperty("BypassRoutes").EnumerateArray()
            .Select(route => route.GetProperty("DestinationPrefix").GetString()!).ToArray();
    }

    private sealed class DeviceRemoval : IWintunService
    {
        public bool Fail { get; set; } = true;
        public List<WintunDevice> Requests { get; } = [];

        public Task RemoveAsync(WintunDevice device, CancellationToken cancellationToken)
        {
            Requests.Add(device);
            return Fail ? Task.FromException(new IOException("Device is still installed.")) : Task.CompletedTask;
        }

        public void CheckAvailability(WintunDevice device) => throw new NotSupportedException();

        public Task<WintunAdapter> WaitForAdapterAsync(WintunDevice device, IHevSocks5TunnelService owner, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public bool IsUp(WintunAdapter adapter) => throw new NotSupportedException();
    }
}
