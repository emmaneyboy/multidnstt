using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MultiDnstt.Tests;

/// <summary>
/// Minimal SOCKS5 (CONNECT) server used to emulate one clone's SSH dynamic forward.
/// It performs a real RFC 1928 handshake and echoes payloads by default.
/// </summary>
public sealed class FakeSocks5Upstream : IAsyncDisposable, IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<Stream, CancellationToken, Task>? _handlePayload;
    private readonly bool _closeOnConnect;
    private readonly TimeSpan _connectDelay;
    private int _handshakes;
    private string _lastTarget = string.Empty;

    public FakeSocks5Upstream(Func<Stream, CancellationToken, Task>? handlePayload = null, bool closeOnConnect = false,
        TimeSpan connectDelay = default)
    {
        _handlePayload = handlePayload;
        _closeOnConnect = closeOnConnect;
        _connectDelay = connectDelay;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public int Handshakes => Volatile.Read(ref _handshakes);

    public string LastTarget => Volatile.Read(ref _lastTarget);

    private async Task AcceptLoopAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(client);
                }
                catch (Exception)
                {
                    // client went away
                }
                finally
                {
                    client.Dispose();
                }
            });
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        var stream = client.GetStream();

        // method selection
        var greeting = await ReadExactAsync(stream, 2);
        if (greeting[1] > 0)
        {
            await ReadExactAsync(stream, greeting[1]);
        }

        await stream.WriteAsync(new byte[] { 0x05, 0x00 });

        // CONNECT request
        var head = await ReadExactAsync(stream, 4);
        byte[] address = head[3] switch
        {
            0x01 => await ReadExactAsync(stream, 4),
            0x04 => await ReadExactAsync(stream, 16),
            _ => await ReadExactAsync(stream, (await ReadExactAsync(stream, 1))[0]),
        };
        var portBytes = await ReadExactAsync(stream, 2);

        var host = head[3] switch
        {
            0x01 or 0x04 => new IPAddress(address).ToString(),
            _ => Encoding.ASCII.GetString(address),
        };

        var port = (portBytes[0] << 8) | portBytes[1];
        Volatile.Write(ref _lastTarget, $"{host}:{port}");
        Interlocked.Increment(ref _handshakes);
        if (_closeOnConnect)
        {
            return;
        }

        await Task.Delay(_connectDelay, _lifetime.Token);
        var reply = new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, portBytes[0], portBytes[1] };
        await stream.WriteAsync(reply);

        if (_handlePayload is not null)
        {
            await _handlePayload(stream, _lifetime.Token);
            return;
        }

        var buffer = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, _lifetime.Token);
            if (read == 0)
            {
                return;
            }

            await stream.WriteAsync(buffer.AsMemory(0, read), _lifetime.Token);
        }
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset));
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            offset += read;
        }

        return buffer;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _listener.Stop();
        _lifetime.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
