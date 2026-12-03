using System.Net;
using System.Net.Sockets;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Proxy;

namespace MultiDnstt.Core.Tunnel;

public readonly record struct HealthProbeResult(bool Healthy, string Reason);

public interface IHealthMonitor
{
    Task<HealthProbeResult> ProbeAsync(CloneContext context, CancellationToken cancellationToken);
}

public sealed class HealthMonitor(IDnsttService dnstt, ISshSessionService ssh, ILogService log) : IHealthMonitor
{
    public async Task<HealthProbeResult> ProbeAsync(CloneContext context, CancellationToken cancellationToken)
    {
        if (!dnstt.IsRunning(context) || !ssh.IsForwarding(context))
        {
            return new(false, "The DNSTT process or its SSH forward is down.");
        }

        // Test the local listener without opening a channel to an unrelated Internet destination.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(3, context.Profile.Timeouts.ConnectionTimeoutSeconds)));
        try
        {
            using var connection = new TcpClient(AddressFamily.InterNetwork);
            await connection.ConnectAsync(IPAddress.Loopback, context.SocksPort, deadline.Token).ConfigureAwait(false);
            if (!await Socks5Protocol.SelectNoAuthenticationAsync(connection.GetStream(), deadline.Token).ConfigureAwait(false))
            {
                throw new IOException("The SOCKS5 listener did not accept the method negotiation.");
            }

            return new(true, string.Empty);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is OperationCanceledException or IOException or SocketException)
        {
            var reason = $"Clone #{context.Id} local SOCKS5 health check failed: {ex.Message}";
            log.Warn(LogCategories.Health, reason);
            return new(false, reason);
        }
    }
}
