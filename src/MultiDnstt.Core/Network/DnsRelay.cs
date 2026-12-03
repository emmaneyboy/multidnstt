using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Proxy;

namespace MultiDnstt.Core.Network;

/// <summary>Serves Windows DNS on loopback using DNS over TCP through the CONNECT-only balancer.</summary>
internal sealed class DnsRelay : IAsyncDisposable
{
    private const int DnsPort = 53;
    private const int HeaderLength = 12;
    private readonly ILogService _log;
    private readonly int _socksPort;
    private readonly IPAddress[] _upstreams;
    private readonly ConcurrentDictionary<string, IPAddress[]> _bootstrap;
    private readonly CancellationTokenSource _stop = new();
    private readonly UdpClient _udp;
    private readonly TcpListener _tcp;
    private readonly Task _udpLoop;
    private readonly Task _tcpLoop;
    private long _forwarded;

    public DnsRelay(int socksPort, IPAddress[] upstreams, IReadOnlyDictionary<string, IPAddress[]> bootstrap, ILogService log,
        int listenPort = DnsPort)
    {
        _log = log;
        _socksPort = socksPort;
        _upstreams = upstreams;
        _bootstrap = new(bootstrap.Where(pair => !IPAddress.TryParse(pair.Key, out _)), StringComparer.OrdinalIgnoreCase);
        _udp = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true };
        try
        {
            // Windows otherwise reports ICMP port-unreachable as an error on the next receive.
            const int udpConnectionReset = unchecked((int)0x9800000C);
            _udp.Client.IOControl(udpConnectionReset, new byte[4], null);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
            Endpoint = (IPEndPoint)_udp.Client.LocalEndPoint!;
            _tcp = new TcpListener(Endpoint) { ExclusiveAddressUse = true };
            _tcp.Start(64);
        }
        catch (SocketException ex)
        {
            _tcp?.Stop();
            _udp.Dispose();
            _stop.Dispose();
            throw new IOException($"Cannot bind the tunnel DNS relay to 127.0.0.1:{listenPort}. Check whether another DNS service owns the port.", ex);
        }

        _udpLoop = ServeAsync(_udp.ReceiveAsync, AnswerDatagramAsync, _ => { }, _stop.Token);
        _tcpLoop = ServeAsync(_tcp.AcceptTcpClientAsync, AnswerConnectionAsync, client => client.Dispose(), _stop.Token);
        _log.Info(LogCategories.Network, $"Tunnel DNS relay listening on {Endpoint} (UDP and TCP).");
    }

    public IPEndPoint Endpoint { get; }
    public long Forwarded => Interlocked.Read(ref _forwarded);

    public void SetBootstrap(string host, IPAddress[] addresses) => _bootstrap[host] = addresses;

    private static async Task ServeAsync<T>(Func<CancellationToken, ValueTask<T>> accept,
        Func<T, CancellationToken, Task> answer, Action<T> reject, CancellationToken cancellationToken)
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var request = await accept(cancellationToken).ConfigureAwait(false);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                if (clients.Count < 128)
                {
                    clients.Add(answer(request, cancellationToken));
                }
                else
                {
                    reject(request);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private async Task AnswerDatagramAsync(UdpReceiveResult request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await ResolveAsync(request.Buffer, udp: true, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                await _udp.SendAsync(response, request.RemoteEndPoint, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            _log.Debug(LogCategories.Network, $"DNS datagram ended: {ex.Message}");
        }
    }

    private async Task AnswerConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var token = deadline.Token;
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(25));
                    var query = await ReadPacketAsync(stream, token).ConfigureAwait(false);
                    var response = await ResolveAsync(query, udp: false, token).ConfigureAwait(false);
                    if (response is null)
                    {
                        return;
                    }

                    await WritePacketAsync(stream, response, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
            {
                _log.Debug(LogCategories.Network, $"DNS client connection ended: {ex.Message}");
            }
        }
    }

    private async Task<byte[]?> ResolveAsync(byte[] query, bool udp, CancellationToken cancellationToken)
    {
        if (!TryReadQuestion(query, out var name, out var type, out var questionEnd))
        {
            return null;
        }

        if (_bootstrap.TryGetValue(name, out var addresses))
        {
            return addresses.Length > 0 ? BootstrapResponse(query, type, questionEnd, addresses, udp) : Reply(query, questionEnd, 2);
        }

        if (_upstreams.Length == 0)
        {
            return Reply(query, questionEnd, 2);
        }

        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(TimeSpan.FromSeconds(15));
        // With one DNS server, a fresh SOCKS connection can still reach it through another clone.
        var attempts = Math.Max(2, _upstreams.Length);
        for (var index = 0; index < attempts && !total.IsCancellationRequested; index++)
        {
            var upstream = _upstreams[index % _upstreams.Length];
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(_upstreams.Length == 1 ? 10 : 7));
            try
            {
                using var connection = await Socks5Protocol.OpenTunnelAsync(_socksPort, upstream, DnsPort, attempt.Token)
                    .ConfigureAwait(false);
                var stream = connection.GetStream();
                await WritePacketAsync(stream, query, attempt.Token).ConfigureAwait(false);
                var response = await ReadPacketAsync(stream, attempt.Token).ConfigureAwait(false);
                if (response.Length < HeaderLength || response[0] != query[0] || response[1] != query[1] ||
                    (response[2] & 0x80) == 0 || (response[3] & 0xf) is 2 or 5)
                {
                    continue;
                }

                if (type == 1 && name.Equals(NetworkConfigurationService.DnsProbeName, StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _forwarded);
                }
                return udp && response.Length > 512 ? Reply(query, questionEnd, 0, truncated: true) : response;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is IOException or SocketException or OperationCanceledException)
            {
                _log.Debug(LogCategories.Network, $"DNS through upstream {upstream}: {ex.Message}");
            }
        }

        return Reply(query, questionEnd, 2); // SERVFAIL; never fall back to an untunneled resolver.
    }

    private static bool TryReadQuestion(byte[] query, out string name, out ushort type, out int end)
    {
        name = string.Empty;
        type = 0;
        end = HeaderLength;
        if (query.Length < HeaderLength + 5 || query[4] != 0 || query[5] != 1 || (query[2] & 0xf8) != 0)
        {
            return false;
        }

        var labels = new List<string>();
        while (end < query.Length && end - HeaderLength < 255)
        {
            var length = query[end++];
            if (length == 0)
            {
                if (end + 4 > query.Length)
                {
                    return false;
                }

                name = string.Join('.', labels);
                type = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(end, 2));
                var internet = query[end + 2] == 0 && query[end + 3] == 1;
                end += 4;
                return internet;
            }

            if (length > 63 || end + length > query.Length)
            {
                return false;
            }

            labels.Add(Encoding.ASCII.GetString(query, end, length));
            end += length;
        }

        return false;
    }

    private static byte[] BootstrapResponse(byte[] query, ushort type, int end, IPAddress[] addresses, bool udp)
    {
        var records = addresses.Where(ip =>
            (type == 1 && ip.AddressFamily == AddressFamily.InterNetwork) ||
            (type == 28 && ip.AddressFamily == AddressFamily.InterNetworkV6)).ToArray();
        var recordLength = 12 + (type == 1 ? 4 : 16);
        var length = end + records.Length * recordLength;
        if (udp && length > 512)
        {
            return Reply(query, end, 0, truncated: true);
        }

        var reply = Reply(query, end, 0, capacity: length);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(6, 2), (ushort)records.Length);
        for (var i = 0; i < records.Length; i++)
        {
            var record = reply.AsSpan(end + i * recordLength, recordLength);
            record[0] = 0xc0; // Pointer to the uncompressed question name.
            record[1] = HeaderLength;
            BinaryPrimitives.WriteUInt16BigEndian(record[2..], type);
            record[5] = 1;  // IN
            record[9] = 10; // Short TTL for bootstrapped transport names.
            record[11] = (byte)(recordLength - 12);
            records[i].TryWriteBytes(record[12..], out _);
        }

        return reply;
    }

    private static byte[] Reply(byte[] query, int end, byte status, bool truncated = false, int? capacity = null)
    {
        var response = new byte[capacity ?? end];
        query.AsSpan(0, end).CopyTo(response);
        response[2] = (byte)(0x80 | (query[2] & 1) | (truncated ? 2 : 0)); // QR, RD, TC
        response[3] = (byte)(0x80 | status); // RA and RCODE
        response.AsSpan(6, 6).Clear();
        return response;
    }

    private static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken cancellationToken)
    {
        var prefix = new byte[2];
        await stream.ReadExactlyAsync(prefix, cancellationToken).ConfigureAwait(false);
        var packet = new byte[BinaryPrimitives.ReadUInt16BigEndian(prefix)];
        await stream.ReadExactlyAsync(packet, cancellationToken).ConfigureAwait(false);
        return packet;
    }

    private static async Task WritePacketAsync(Stream stream, byte[] packet, CancellationToken cancellationToken)
    {
        var frame = new byte[2 + packet.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)packet.Length);
        packet.CopyTo(frame, 2);
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_udpLoop, _tcpLoop).ConfigureAwait(false);
        }
        finally
        {
            _tcp.Stop();
            _udp.Dispose();
            _stop.Dispose();
        }
    }
}
