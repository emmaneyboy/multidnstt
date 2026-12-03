using System.Net;
using System.Net.Sockets;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Proxy;
using Tmds.Ssh;

namespace MultiDnstt.Core.Tunnel;

/// <summary>Translates local SOCKS5 CONNECT requests into channels on one authenticated SSH client.</summary>
internal sealed class SshSocksForward : IAsyncDisposable
{
    private readonly SshClient _ssh;
    private readonly LoadBalancerSettings _settings;
    private readonly Socks5Timeouts _timeouts;
    private readonly ILogService _log;
    private readonly string _category;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop;
    private readonly Task _acceptLoop;

    public SshSocksForward(SshClient ssh, CloneContext context, ILogService log)
    {
        _ssh = ssh;
        _settings = context.Profile.LoadBalancer;
        _timeouts = Socks5Timeouts.ForProfile(context.Profile);
        _log = log;
        _category = LogCategories.Ssh(context.Id);
        _listener = new TcpListener(IPAddress.Loopback, context.SocksPort) { ExclusiveAddressUse = true };
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ssh.Disconnected);
        try
        {
            _listener.Start(512);
        }
        catch
        {
            _listener.Stop();
            _stop.Dispose();
            throw;
        }

        _acceptLoop = AcceptAsync(_stop.Token);
    }

    public bool IsRunning => !_stop.IsCancellationRequested && !_acceptLoop.IsCompleted;

    public Task WaitForStopAsync(CancellationToken cancellationToken) => _acceptLoop.WaitAsync(cancellationToken);

    private async Task AcceptAsync(CancellationToken token)
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                if (clients.Count < _settings.MaxConnections)
                {
                    clients.Add(ServeAsync(client, token));
                }
                else
                {
                    client.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SocketException ex)
        {
            _log.Warn(_category, $"SOCKS5 listener stopped: {ex.Message}");
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _listener.Stop();
            await Task.WhenAll(clients).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                using var tunnel = await OpenChannelAsync(stream, lifetime.Token).ConfigureAwait(false);
                if (tunnel is null)
                {
                    return;
                }

                // The channel is confirmed. Write CONNECT success before reading any server data.
                var idle = TimeSpan.FromSeconds(_settings.IdleTimeoutSeconds);
                lifetime.CancelAfter(idle);
                await stream.WriteAsync(Socks5Protocol.BuildReply(Socks5Protocol.ReplySuccess, "0.0.0.0"), lifetime.Token)
                    .ConfigureAwait(false);
                await Task.WhenAll(
                    CopyAsync(stream, tunnel, tunnel.WriteEof, idle, lifetime),
                    CopyAsync(tunnel, stream, () => client.Client.Shutdown(SocketShutdown.Send), idle, lifetime)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.Debug(_category, $"SOCKS5 session ended: {ex.Message}");
            }
        }
    }

    private async Task<SshDataStream?> OpenChannelAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        Socks5ConnectRequest? request;
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            handshake.CancelAfter(_timeouts.Negotiation);
            try
            {
                request = await Socks5Protocol.NegotiateAsync(stream, handshake.Token).ConfigureAwait(false)
                    ? await Socks5Protocol.ReadConnectRequestAsync(stream, handshake.Token).ConfigureAwait(false)
                    : null;
            }
            catch (EndOfStreamException)
            {
                return null; // A local health check closes the socket after method negotiation.
            }
        }

        if (request is null)
        {
            return null;
        }

        using var channel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        channel.CancelAfter(_timeouts.ChannelOpen);
        try
        {
            return await _ssh.OpenTcpConnectionAsync(request.Host, request.Port, channel.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is SshException or SocketException or OperationCanceledException or ArgumentException)
        {
            var reason = channel.IsCancellationRequested
                ? $"the TCP forwarding channel did not open within {_timeouts.ChannelOpenSeconds}s"
                : ex.Message;
            _log.Debug(_category, $"SSH could not open {request}: {reason}");
            await stream.WriteAsync(Socks5Protocol.BuildReply(Socks5Protocol.ReplyHostUnreachable), cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task CopyAsync(Stream source, Stream destination, Action finish, TimeSpan idle, CancellationTokenSource lifetime)
    {
        try
        {
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var count = await source.ReadAsync(buffer, lifetime.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    finish();
                    return;
                }

                lifetime.CancelAfter(idle);
                await destination.WriteAsync(buffer.AsMemory(0, count), lifetime.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _acceptLoop.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
