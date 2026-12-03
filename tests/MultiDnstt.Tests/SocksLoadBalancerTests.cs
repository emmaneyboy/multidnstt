using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Proxy;
using Xunit;

namespace MultiDnstt.Tests;

/// <summary>
/// End-to-end tests for the central SOCKS5 load balancer: a real client performs a real
/// RFC 1928 CONNECT against 127.0.0.1:<port> and the balancer chains it to a real upstream
/// SOCKS5 endpoint (the clone's SSH dynamic forward) without splitting the session.
/// </summary>
public class SocksLoadBalancerTests
{
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static SocksLoadBalancer CreateBalancer(int port) => new(new FakeLogService(), port);

    [Fact]
    public async Task ProxiesARealConnectSessionToTheCloneEndpoint()
    {
        await using var upstream = new FakeSocks5Upstream();
        var port = FreePort();
        var balancer = CreateBalancer(port);

        await balancer.StartAsync(new LoadBalancerSettings(), CancellationToken.None);
        balancer.RegisterEndpoint(0, "127.0.0.1", upstream.Port);
        try
        {
            using var client = await ConnectAsync(port);
            await SendConnectRequestAsync(client.GetStream(), "example.com", 443);
            var reply = await ReadReplyAsync(client.GetStream());
            Assert.Equal(Socks5Protocol.ReplySuccess, reply[1]);

            var payload = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n");
            await client.GetStream().WriteAsync(payload);

            var echo = new byte[payload.Length];
            var offset = 0;
            while (offset < echo.Length)
            {
                var read = await client.GetStream().ReadAsync(echo.AsMemory(offset, echo.Length - offset)).AsTask().WaitAsync(IoTimeout);
                Assert.NotEqual(0, read);
                offset += read;
            }

            Assert.Equal(payload, echo);
            Assert.Equal("example.com:443", upstream.LastTarget);
            Assert.Equal(1, balancer.TotalAccepted);
            Assert.Equal(0, balancer.TotalRejected);
            Assert.Equal(1, balancer.ActiveSessions);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task RoundRobinDistributesSessionsAcrossTwoClones()
    {
        await using var first = new FakeSocks5Upstream();
        await using var second = new FakeSocks5Upstream();
        var port = FreePort();
        var balancer = CreateBalancer(port);

        await balancer.StartAsync(new LoadBalancerSettings(), CancellationToken.None);
        balancer.RegisterEndpoint(0, "127.0.0.1", first.Port);
        balancer.RegisterEndpoint(1, "127.0.0.1", second.Port);
        try
        {
            for (var i = 0; i < 4; i++)
            {
                using var client = await ConnectAsync(port);
                await SendConnectRequestAsync(client.GetStream(), $"host{i}.example", 80);
                var reply = await ReadReplyAsync(client.GetStream());
                Assert.Equal(Socks5Protocol.ReplySuccess, reply[1]);
            }

            Assert.Equal(2, first.Handshakes);
            Assert.Equal(2, second.Handshakes);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task UnhealthyEndpointIsSkipped()
    {
        await using var healthy = new FakeSocks5Upstream();
        await using var sick = new FakeSocks5Upstream();
        var port = FreePort();
        var balancer = CreateBalancer(port);

        await balancer.StartAsync(new LoadBalancerSettings(), CancellationToken.None);
        balancer.RegisterEndpoint(0, "127.0.0.1", sick.Port);
        balancer.RegisterEndpoint(1, "127.0.0.1", healthy.Port);
        balancer.SetEndpointHealth(0, false);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var client = await ConnectAsync(port);
                await SendConnectRequestAsync(client.GetStream(), "news.example", 443);
                var reply = await ReadReplyAsync(client.GetStream());
                Assert.Equal(Socks5Protocol.ReplySuccess, reply[1]);
            }

            Assert.Equal(0, sick.Handshakes);
            Assert.Equal(3, healthy.Handshakes);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task RejectsWhenNoHealthyEndpointExists()
    {
        var port = FreePort();
        var balancer = CreateBalancer(port);
        await balancer.StartAsync(new LoadBalancerSettings(), CancellationToken.None);
        try
        {
            using var client = await ConnectAsync(port);
            await SendConnectRequestAsync(client.GetStream(), "nowhere.example", 80);
            var reply = await ReadReplyAsync(client.GetStream());
            Assert.NotEqual(Socks5Protocol.ReplySuccess, reply[1]);
            Assert.Equal(1, balancer.TotalRejected);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task ConnectFailureAfterNegotiationTriesNextCloneWithoutEjectingListener()
    {
        await using var failing = new FakeSocks5Upstream(closeOnConnect: true);
        await using var healthy = new FakeSocks5Upstream();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var balancer = new SocksLoadBalancer(new FakeLogService(), 0);
        balancer.RegisterEndpoint(0, "127.0.0.1", failing.Port);
        balancer.RegisterEndpoint(1, "127.0.0.1", healthy.Port);
        await balancer.StartAsync(new LoadBalancerSettings { Strategy = LoadBalancingStrategy.LeastConnections }, deadline.Token);
        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var connection = await Socks5Protocol.OpenTunnelAsync(balancer.ListenPort, IPAddress.Loopback, 443, deadline.Token);
            }

            Assert.Equal(3, failing.Handshakes);
            Assert.Equal(3, healthy.Handshakes);
            Assert.All(balancer.Endpoints, endpoint => Assert.True(endpoint.Healthy));
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task SlowConnectReplyDoesNotUseTheLocalNegotiationDeadline()
    {
        await using var upstream = new FakeSocks5Upstream(connectDelay: TimeSpan.FromMilliseconds(1500));
        var balancer = CreateBalancer(0);
        balancer.RegisterEndpoint(0, "127.0.0.1", upstream.Port);
        using var deadline = new CancellationTokenSource(IoTimeout);
        var token = deadline.Token;
        await balancer.StartAsync(new LoadBalancerSettings { ConnectTimeoutSeconds = 1 }, token, channelOpenTimeoutSeconds: 3);
        try
        {
            using var client = await Socks5Protocol.OpenTunnelAsync(balancer.ListenPort, IPAddress.Loopback, 443, token);
            var stream = client.GetStream();
            byte[] payload = [1, 3, 5, 7];
            await stream.WriteAsync(payload, token);
            Assert.Equal(payload, await Socks5Protocol.ReadExactAsync(stream, payload.Length, token));
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task ConnectReplyTimeoutTriesTheNextCloneWithoutMarkingTheListenerUnhealthy()
    {
        await using var stalled = new FakeSocks5Upstream(connectDelay: Timeout.InfiniteTimeSpan);
        await using var healthy = new FakeSocks5Upstream();
        var balancer = CreateBalancer(0);
        balancer.RegisterEndpoint(0, "127.0.0.1", stalled.Port);
        balancer.RegisterEndpoint(1, "127.0.0.1", healthy.Port);
        using var deadline = new CancellationTokenSource(IoTimeout);
        var settings = new LoadBalancerSettings { ConnectTimeoutSeconds = 1, UpstreamRetries = 2 };
        await balancer.StartAsync(settings, deadline.Token, channelOpenTimeoutSeconds: 1);
        try
        {
            using var client = await Socks5Protocol.OpenTunnelAsync(balancer.ListenPort, IPAddress.Loopback, 443, deadline.Token);
            Assert.Equal(1, stalled.Handshakes);
            Assert.Equal(1, healthy.Handshakes);
            Assert.All(balancer.Endpoints, endpoint => Assert.True(endpoint.Healthy));
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task RoutedProbeRequiresASuccessfulConnectFromTheForwarderProcess()
    {
        await using var upstream = new FakeSocks5Upstream();
        using var routedListener = new TcpListener(IPAddress.Loopback, 0);
        routedListener.Start();
        var destination = (IPEndPoint)routedListener.LocalEndpoint;
        using var deadline = new CancellationTokenSource(IoTimeout);
        using var wrongOwner = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var balancer = CreateBalancer(0);
        balancer.RegisterEndpoint(0, "127.0.0.1", upstream.Port);
        await balancer.StartAsync(new LoadBalancerSettings(), deadline.Token);
        try
        {
            var verified = balancer.VerifyRoutedConnectionAsync(IPAddress.Loopback, destination, Environment.ProcessId, deadline.Token);
            var rejected = balancer.VerifyRoutedConnectionAsync(IPAddress.Loopback, destination, int.MaxValue, wrongOwner.Token);
            using var first = await routedListener.AcceptTcpClientAsync(deadline.Token);
            using var second = await routedListener.AcceptTcpClientAsync(deadline.Token);
            Assert.False(verified.IsCompleted);

            // Simulate HEV opening its IPv4 loopback SOCKS5 connection from a dual-stack socket.
            using var forwarder = new TcpClient(AddressFamily.InterNetworkV6);
            forwarder.Client.DualMode = true;
            await forwarder.ConnectAsync(IPAddress.Loopback.MapToIPv6(), balancer.ListenPort, deadline.Token);
            var request = Socks5Protocol.CreateRequest(destination.Address, destination.Port);
            var reply = await Socks5Protocol.ConnectUpstreamAsync(forwarder.GetStream(), request, deadline.Token);
            Assert.Equal(Socks5Protocol.ReplySuccess, reply![1]);
            await verified;
            Assert.False(rejected.IsCompleted);
            await wrongOwner.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rejected);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task ListenerClosesCleanlyOnStop()
    {
        var port = FreePort();
        var balancer = CreateBalancer(port);
        await balancer.StartAsync(new LoadBalancerSettings(), CancellationToken.None);
        Assert.True(balancer.IsRunning);

        await balancer.StopAsync();
        Assert.False(balancer.IsRunning);

        // The port must be free again.
        var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
    }

    // ---------------------------------------------------------------------------- helpers

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(IoTimeout);
        client.NoDelay = true;

        var stream = client.GetStream();
        await stream.WriteAsync(new byte[] { Socks5Protocol.Version, 0x01, Socks5Protocol.AuthNone });
        var method = new byte[2];
        await ReadExactAsync(stream, method, 2);
        Assert.Equal(new byte[] { Socks5Protocol.Version, Socks5Protocol.AuthNone }, method);
        return client;
    }

    private static async Task SendConnectRequestAsync(NetworkStream stream, string host, int port)
    {
        var hostBytes = Encoding.ASCII.GetBytes(host);
        Assert.True(hostBytes.Length < 256);
        var request = new byte[5 + hostBytes.Length + 2];
        request[0] = Socks5Protocol.Version;
        request[1] = Socks5Protocol.CommandConnect;
        request[2] = 0x00;
        request[3] = 0x03;
        request[4] = (byte)hostBytes.Length;
        hostBytes.CopyTo(request, 5);
        request[^2] = (byte)(port >> 8);
        request[^1] = (byte)port;
        await stream.WriteAsync(request);
    }

    private static async Task<byte[]> ReadReplyAsync(NetworkStream stream)
    {
        var head = new byte[4];
        await ReadExactAsync(stream, head, 4);
        int addressLength;
        switch (head[3])
        {
            case 0x01:
                addressLength = 4;
                break;
            case 0x04:
                addressLength = 16;
                break;
            default:
                var lengthByte = new byte[1];
                await ReadExactAsync(stream, lengthByte, 1);
                addressLength = lengthByte[0];
                break;
        }
        var rest = new byte[addressLength + 2];
        await ReadExactAsync(stream, rest, rest.Length);

        var reply = new byte[4 + rest.Length];
        head.CopyTo(reply, 0);
        rest.CopyTo(reply, 4);
        return reply;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset)).AsTask().WaitAsync(IoTimeout);
            Assert.NotEqual(0, read);
            offset += read;
        }
    }
}
