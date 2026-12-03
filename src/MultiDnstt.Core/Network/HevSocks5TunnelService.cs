using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Proxy;
using MultiDnstt.Core.Services;

namespace MultiDnstt.Core.Network;

public interface IHevSocks5TunnelService
{
    bool IsRunning { get; }
    int? ProcessId { get; }
    Task StartAsync(Profile profile, WintunDevice device, int socksPort, CancellationToken cancellationToken);
    Task StopAsync();
}

/// <summary>Runs the bundled hev-socks5-tunnel, which owns the Wintun device.</summary>
public sealed class HevSocks5TunnelService(ILogService log, IBinaryLocator binaries, ChildProcessLifetime children) : IHevSocks5TunnelService
{
    private volatile Process? _process;

    public bool IsRunning => ProcessId is not null;

    public int? ProcessId
    {
        get
        {
            try { return _process is { HasExited: false } process ? process.Id : null; }
            catch (InvalidOperationException) { return null; }
        }
    }

    public async Task StartAsync(Profile profile, WintunDevice device, int socksPort, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_process is not null)
        {
            throw new InvalidOperationException("Stop the previous hev-socks5-tunnel process before starting another.");
        }

        var executable = binaries.Resolve(BinaryKind.HevSocks5Tunnel);
        var pipeName = $"MultiDnstt-hev-{device.DeviceId:N}";
        // HEV opens the YAML argument as a stream. Give the elevated child a read-only pipe with no intermediate file.
        using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { $@"\\.\pipe\{pipeName}" },
        };
        var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => WriteOutput(e.Data);
        process.ErrorDataReceived += (_, e) => WriteOutput(e.Data);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            children.Start(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        _process = process;
        log.Info(LogCategories.HevSocks5Tunnel, $"Started PID {process.Id} for '{device.Name}', upstream 127.0.0.1:{socksPort}.");

        using var delivery = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var connected = pipe.WaitForConnectionAsync(delivery.Token);
            var exited = process.WaitForExitAsync(delivery.Token);
            var completed = await Task.WhenAny(connected, exited).ConfigureAwait(false);
            await completed.ConfigureAwait(false);
            if (completed == exited)
            {
                throw new IOException($"hev-socks5-tunnel exited before reading its configuration (exit {process.ExitCode}). See its process log.");
            }

            await pipe.WriteAsync(Encoding.UTF8.GetBytes(BuildConfig(profile, device, socksPort)), delivery.Token).ConfigureAwait(false);
        }
        finally
        {
            delivery.Cancel();
        }
    }

    public async Task StopAsync()
    {
        if (_process is not { } process)
        {
            return;
        }

        await ChildProcessLifetime.StopAsync(process).ConfigureAwait(false);
        var exitCode = process.ExitCode;
        _process = null;
        process.Dispose();
        log.Info(LogCategories.HevSocks5Tunnel, $"hev-socks5-tunnel stopped (exit {exitCode}).");
    }

    private static string BuildConfig(Profile profile, WintunDevice device, int socksPort)
    {
        var balancer = profile.LoadBalancer;
        var connectTimeoutMs = Socks5Timeouts.ForProfile(profile).ClientTimeoutMilliseconds(balancer.UpstreamRetries);
        // Windows routing configures the adapter addresses and prefixes after HEV brings it up.
        return string.Create(CultureInfo.InvariantCulture, $"""
            tunnel:
              name: {device.Name}
              guid: {device.DeviceId:D}
              mtu: {profile.Network.Mtu}
            socks5:
              address: 127.0.0.1
              port: {socksPort}
              udp: 'udp'
            misc:
              connect-timeout: {connectTimeoutMs}
              tcp-read-write-timeout: {balancer.IdleTimeoutSeconds * 1000}
              log-file: stderr
              log-level: {profile.HevSocks5Tunnel.LogLevel}
            """);
    }

    private void WriteOutput(string? line)
    {
        if (line is not null)
        {
            log.Info(LogCategories.HevSocks5Tunnel, line);
        }
    }
}
