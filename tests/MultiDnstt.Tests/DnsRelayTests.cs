using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Network;
using MultiDnstt.Core.Proxy;
using Xunit;

namespace MultiDnstt.Tests;

public class DnsRelayTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientQueryUsesTcpThroughTheBalancer(bool useTcp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await using var upstream = new FakeSocks5Upstream(AnswerDnsAsync);
        var log = new FakeLogService();
        var balancer = new SocksLoadBalancer(log, 0);
        balancer.RegisterEndpoint(0, "127.0.0.1", upstream.Port);
        await balancer.StartAsync(new LoadBalancerSettings(), token);
        try
        {
            var resolver = IPAddress.Parse("192.0.2.53");
            await using var relay = new DnsRelay(balancer.ListenPort, [resolver], new Dictionary<string, IPAddress[]>(), log, 0);
            var query = Query(NetworkConfigurationService.DnsProbeName);
            byte[] response;
            if (useTcp)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(relay.Endpoint, token);
                await WriteAsync(client.GetStream(), query, token);
                response = await ReadAsync(client.GetStream(), token);
            }
            else
            {
                response = await QueryUdpAsync(relay.Endpoint, query, token);
            }

            Assert.Equal("192.0.2.53:53", upstream.LastTarget);
            Assert.Equal(1, upstream.Handshakes);
            Assert.Equal(1, relay.Forwarded);
            Assert.Equal(query[..2], response[..2]);
            Assert.Equal(0x81, response[2]);
            Assert.Equal(0x80, response[3]);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task OneDnsServerCanBeRetriedThroughAnotherClone()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var first = new FakeSocks5Upstream((stream, token) => WriteDnsAnswerAsync(stream, 2, token));
        await using var second = new FakeSocks5Upstream(AnswerDnsAsync);
        var log = new FakeLogService();
        var balancer = new SocksLoadBalancer(log, 0);
        balancer.RegisterEndpoint(0, "127.0.0.1", first.Port);
        balancer.RegisterEndpoint(1, "127.0.0.1", second.Port);
        await balancer.StartAsync(new LoadBalancerSettings(), deadline.Token);
        try
        {
            await using var relay = new DnsRelay(balancer.ListenPort, [IPAddress.Parse("192.0.2.53")],
                new Dictionary<string, IPAddress[]>(), log, 0);
            var response = await QueryUdpAsync(relay.Endpoint, Query(NetworkConfigurationService.DnsProbeName), deadline.Token);

            Assert.Equal(0, response[3] & 0xf);
            Assert.Equal(1, first.Handshakes);
            Assert.Equal(1, second.Handshakes);
            Assert.Equal(1, relay.Forwarded);
        }
        finally
        {
            await balancer.StopAsync();
        }
    }

    [Fact]
    public async Task BootstrapQueryUsesOnlyThePinnedAddress()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var address = IPAddress.Parse("192.0.2.54");
        var bootstrap = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase) { ["resolver.test"] = [address] };
        await using var relay = new DnsRelay(0, [], bootstrap, new FakeLogService(), 0);
        var response = await QueryUdpAsync(relay.Endpoint, Query("Resolver.Test"), deadline.Token);

        Assert.Equal(0x80, response[3]);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6)));
        Assert.Equal(address.GetAddressBytes(), response[^4..]);
        Assert.Equal(0, relay.Forwarded);

        var second = IPAddress.Parse("192.0.2.55");
        relay.SetBootstrap("other.test", [second]);
        response = await QueryUdpAsync(relay.Endpoint, Query("Other.Test"), deadline.Token);
        Assert.Equal(second.GetAddressBytes(), response[^4..]);
        response = await QueryUdpAsync(relay.Endpoint, Query("resolver.test"), deadline.Token);
        Assert.Equal(address.GetAddressBytes(), response[^4..]);
    }

    private static async Task<byte[]> QueryUdpAsync(IPEndPoint endpoint, byte[] query, CancellationToken token)
    {
        using var client = new UdpClient();
        client.Connect(endpoint);
        await client.SendAsync(query, token);
        return (await client.ReceiveAsync(token)).Buffer;
    }

    private static byte[] Query(string name)
    {
        var packet = new List<byte> { 0x20, 0x01, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            packet.Add((byte)bytes.Length);
            packet.AddRange(bytes);
        }

        packet.AddRange([0, 0, 1, 0, 1]); // Root label, A, IN
        return packet.ToArray();
    }

    private static Task AnswerDnsAsync(Stream stream, CancellationToken token) => WriteDnsAnswerAsync(stream, 0, token);

    private static async Task WriteDnsAnswerAsync(Stream stream, byte responseCode, CancellationToken token)
    {
        var query = await ReadAsync(stream, token);
        query[2] |= 0x80;
        query[3] = (byte)(0x80 | responseCode);
        await WriteAsync(stream, query, token);
    }

    private static async Task<byte[]> ReadAsync(Stream stream, CancellationToken token)
    {
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, token);
        var payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
        await stream.ReadExactlyAsync(payload, token);
        return payload;
    }

    private static async Task WriteAsync(Stream stream, byte[] packet, CancellationToken token)
    {
        var prefix = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(prefix, (ushort)packet.Length);
        await stream.WriteAsync(prefix, token);
        await stream.WriteAsync(packet, token);
    }
}
