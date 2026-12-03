using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiDnstt.Core.Proxy;

/// <summary>Result of a parsed SOCKS5 CONNECT request.</summary>
public sealed record Socks5ConnectRequest(string Host, int Port, byte[] RawRequest)
{
    public override string ToString() => Host.Contains(':') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
}

/// <summary>
/// Minimal but complete RFC 1928 client/server message handling for the CONNECT command.
/// </summary>
public static class Socks5Protocol
{
    public const byte Version = 0x05;
    public const byte CommandConnect = 0x01;
    public const byte AuthNone = 0x00;
    public const byte AuthNoAcceptable = 0xFF;

    public const byte ReplySuccess = 0x00;
    public const byte ReplyGeneralFailure = 0x01;
    public const byte ReplyNotAllowed = 0x02;
    public const byte ReplyNetworkUnreachable = 0x03;
    public const byte ReplyHostUnreachable = 0x04;
    public const byte ReplyConnectionRefused = 0x05;
    public const byte ReplyCommandNotSupported = 0x07;
    public const byte ReplyAddressTypeNotSupported = 0x08;

    public static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("Remote side closed the connection.");
            }

            offset += read;
        }

        return buffer;
    }

    public static async Task WriteAsync(Stream stream, byte[] data, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(data.AsMemory(), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the client greeting and answers the method selection. Returns <c>false</c> when the
    /// client does not support "no authentication".
    /// </summary>
    public static async Task<bool> NegotiateAsync(Stream client, CancellationToken cancellationToken)
    {
        var header = await ReadExactAsync(client, 2, cancellationToken).ConfigureAwait(false);
        if (header[0] != Version)
        {
            return false;
        }

        var methodCount = header[1];
        var methods = methodCount > 0
            ? await ReadExactAsync(client, methodCount, cancellationToken).ConfigureAwait(false)
            : Array.Empty<byte>();

        if (!methods.Contains(AuthNone))
        {
            await WriteAsync(client, new[] { Version, AuthNoAcceptable }, cancellationToken).ConfigureAwait(false);
            return false;
        }

        await WriteAsync(client, new[] { Version, AuthNone }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Reads a CONNECT request. Returns null when the message is not a valid CONNECT.</summary>
    public static async Task<Socks5ConnectRequest?> ReadConnectRequestAsync(
        Stream client,
        CancellationToken cancellationToken)
    {
        var head = await ReadExactAsync(client, 4, cancellationToken).ConfigureAwait(false);
        if (head[0] != Version || head[2] != 0)
        {
            return null;
        }

        if (head[1] != CommandConnect)
        {
            await WriteAsync(client, BuildReply(ReplyCommandNotSupported), cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (head[3] is not (0x01 or 0x03 or 0x04))
        {
            await WriteAsync(client, BuildReply(ReplyAddressTypeNotSupported), cancellationToken).ConfigureAwait(false);
            return null;
        }

        var address = await ReadAddressAsync(client, head[3], cancellationToken).ConfigureAwait(false);
        var portBytes = await ReadExactAsync(client, 2, cancellationToken).ConfigureAwait(false);
        var port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
        if (port == 0 || (head[3] == 0x03 && address[0] == 0))
        {
            await WriteAsync(client, BuildReply(ReplyNotAllowed), cancellationToken).ConfigureAwait(false);
            return null;
        }

        string host;
        switch (head[3])
        {
            case 0x01: // IPv4
                host = new IPAddress(address).ToString();
                break;
            case 0x04: // IPv6
                host = new IPAddress(address).ToString();
                break;
            default: // 0x03 domain name
                host = Encoding.ASCII.GetString(address.AsSpan(1));
                break;
        }

        var raw = new byte[4 + address.Length + 2];
        head.CopyTo(raw, 0);
        address.CopyTo(raw, 4);
        portBytes.CopyTo(raw, 4 + address.Length);

        return new Socks5ConnectRequest(host, port, raw);
    }

    /// <summary>Performs the SOCKS5 handshake with an upstream clone endpoint for the given request.</summary>
    public static async Task<byte[]?> ConnectUpstreamAsync(
        Stream upstream,
        Socks5ConnectRequest request,
        CancellationToken cancellationToken)
    {
        return await SelectNoAuthenticationAsync(upstream, cancellationToken).ConfigureAwait(false)
            ? await RequestConnectAsync(upstream, request, cancellationToken).ConfigureAwait(false)
            : null;
    }

    internal static async Task<bool> SelectNoAuthenticationAsync(Stream upstream, CancellationToken cancellationToken)
    {
        await WriteAsync(upstream, new byte[] { Version, 0x01, AuthNone }, cancellationToken).ConfigureAwait(false);
        var methodReply = await ReadExactAsync(upstream, 2, cancellationToken).ConfigureAwait(false);
        return methodReply[0] == Version && methodReply[1] == AuthNone;
    }

    internal static async Task<byte[]> RequestConnectAsync(Stream upstream, Socks5ConnectRequest request,
        CancellationToken cancellationToken)
    {
        await WriteAsync(upstream, request.RawRequest, cancellationToken).ConfigureAwait(false);
        return await ReadReplyAsync(upstream, cancellationToken).ConfigureAwait(false);
    }

    internal static Socks5ConnectRequest CreateRequest(IPAddress address, int port)
    {
        var bytes = BuildReply(CommandConnect, address.ToString(), port);
        return new Socks5ConnectRequest(address.ToString(), port, bytes);
    }

    internal static async Task<TcpClient> OpenTunnelAsync(int proxyPort, IPAddress address, int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, proxyPort, cancellationToken).ConfigureAwait(false);
            var reply = await ConnectUpstreamAsync(client.GetStream(), CreateRequest(address, port), cancellationToken)
                .ConfigureAwait(false);
            if (reply is null || reply[1] != ReplySuccess)
            {
                throw new IOException(reply is null ? "The SOCKS5 proxy declined the handshake." : $"SOCKS5 CONNECT failed (reply 0x{reply[1]:X2}).");
            }

            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Reads a full SOCKS5 reply message and returns it verbatim.</summary>
    public static async Task<byte[]> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var head = await ReadExactAsync(stream, 4, cancellationToken).ConfigureAwait(false);
        if (head[0] != Version || head[2] != 0)
        {
            throw new IOException("Upstream sent an invalid SOCKS5 reply.");
        }

        var address = await ReadAddressAsync(stream, head[3], cancellationToken).ConfigureAwait(false);
        var port = await ReadExactAsync(stream, 2, cancellationToken).ConfigureAwait(false);

        var reply = new byte[4 + address.Length + 2];
        head.CopyTo(reply, 0);
        address.CopyTo(reply, 4);
        port.CopyTo(reply, 4 + address.Length);
        return reply;
    }

    public static byte[] BuildReply(byte replyCode, string? boundAddress = null, int boundPort = 0)
    {
        var address = string.IsNullOrEmpty(boundAddress)
            ? IPAddress.Loopback.GetAddressBytes()
            : IPAddress.Parse(boundAddress).GetAddressBytes();

        var reply = new byte[6 + address.Length];
        reply[0] = Version;
        reply[1] = replyCode;
        reply[2] = 0x00;
        reply[3] = address.Length == 4 ? (byte)0x01 : (byte)0x04;
        address.CopyTo(reply, 4);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4 + address.Length), (ushort)boundPort);
        return reply;
    }

    public static byte ToReplyCode(SocketException exception) => exception.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => ReplyConnectionRefused,
        SocketError.HostUnreachable => ReplyHostUnreachable,
        SocketError.NetworkUnreachable => ReplyNetworkUnreachable,
        SocketError.AccessDenied => ReplyNotAllowed,
        _ => ReplyHostUnreachable,
    };

    private static async Task<byte[]> ReadAddressAsync(Stream stream, byte addressType, CancellationToken cancellationToken)
    {
        switch (addressType)
        {
            case 0x01:
                return await ReadExactAsync(stream, 4, cancellationToken).ConfigureAwait(false);
            case 0x04:
                return await ReadExactAsync(stream, 16, cancellationToken).ConfigureAwait(false);
            case 0x03:
                var length = await ReadExactAsync(stream, 1, cancellationToken).ConfigureAwait(false);
                var domain = await ReadExactAsync(stream, length[0], cancellationToken).ConfigureAwait(false);
                return [length[0], .. domain];
            default:
                throw new IOException($"Unsupported SOCKS5 address type 0x{addressType:X2}.");
        }
    }
}
