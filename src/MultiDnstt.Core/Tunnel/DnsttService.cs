using System.Diagnostics;
using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using MultiDnstt.Core.Models;
using MultiDnstt.Core.Services;

namespace MultiDnstt.Core.Tunnel;

/// <summary>
/// Runtime state that stays alive for the whole application lifetime, one per clone.
/// Every clone owns a dedicated DNSTT process, its own ports and its own SSH session.
/// </summary>
public sealed class CloneContext
{
    private volatile Profile _profile;

    public CloneContext(int id, Profile profile, int dnsttPort, int socksPort)
    {
        Id = id;
        _profile = profile;
        DnsttPort = dnsttPort;
        SocksPort = socksPort;
        Info = new CloneInfo
        {
            Id = id,
            DnsttLocalPort = dnsttPort,
            SocksPort = socksPort,
            ServerDomain = profile.Dnstt.Domain,
            ResolverAddress = profile.Dnstt.ResolverAddress,
        };
    }

    public int Id { get; }

    public Profile Profile => _profile;

    internal void UseProfile(Profile profile)
    {
        _profile = profile;
        Info.ServerDomain = profile.Dnstt.Domain;
        Info.ResolverAddress = profile.Dnstt.ResolverAddress;
    }

    /// <summary>Local TCP endpoint where this clone's dnstt-client listens.</summary>
    public int DnsttPort { get; }

    /// <summary>Local SOCKS5 endpoint exposed by this clone's SSH dynamic forwarding.</summary>
    public int SocksPort { get; }

    public CloneInfo Info { get; }

    internal Process? DnsttProcess { get; set; }
}

public interface IDnsttService
{
    Task StartAsync(CloneContext context, CancellationToken cancellationToken);

    Task StopAsync(CloneContext context);

    bool IsRunning(CloneContext context);

    Task WaitForExitAsync(CloneContext context, CancellationToken cancellationToken);

    /// <summary>Builds the exact command line for dnstt-client.exe (also used by the GUI preview).</summary>
    string BuildArguments(Profile profile, int localPort);
}

/// <summary>
/// Owns the dnstt-client process of a single clone. Output pipes are always drained asynchronously,
/// stdout and stderr never block the child process.
/// </summary>
public sealed class DnsttService : IDnsttService
{
    private readonly ILogService _log;
    private readonly IBinaryLocator _binaries;
    private readonly ChildProcessLifetime _children;

    public DnsttService(ILogService log, IBinaryLocator binaries, ChildProcessLifetime children)
    {
        _log = log;
        _binaries = binaries;
        _children = children;
    }

    public string BuildArguments(Profile profile, int localPort) => string.Join(' ',
        Arguments(profile, localPort).Select(arg => arg.Length == 0 || arg.Any(char.IsWhiteSpace) ? $"\"{arg}\"" : arg));

    private static IReadOnlyList<string> Arguments(Profile profile, int localPort)
    {
        var d = profile.Dnstt;
        var parts = new List<string> { "-udp", d.ResolverAddress.Trim() };

        if (!string.IsNullOrWhiteSpace(d.PublicKey))
        {
            parts.Add("-pubkey");
            parts.Add(d.PublicKey.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(d.PublicKeyFile))
        {
            parts.Add("-pubkey-file");
            parts.Add(d.PublicKeyFile);
        }

        parts.Add(d.Domain.Trim());
        parts.Add($"127.0.0.1:{localPort}");
        return parts;
    }

    public async Task StartAsync(CloneContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.DnsttProcess is not null)
        {
            throw new InvalidOperationException("The previous DNSTT process still needs cleanup.");
        }

        var category = LogCategories.Dnstt(context.Id);
        var executable = _binaries.Resolve(BinaryKind.DnsttClient);
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var arg in Arguments(context.Profile, context.DnsttPort))
        {
            startInfo.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = startInfo };
        var listening = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                _log.Info(category, e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                listening.TrySetResult(false);
            }
            else
            {
                _log.Info(category, e.Data);
                TrackTransportError(context, e.Data);
                // The bundled client logs its effective MTU only after it owns the TCP listener.
                if (e.Data.Contains(" effective MTU ", StringComparison.Ordinal))
                {
                    listening.TrySetResult(true);
                }
            }
        };

        try
        {
            context.Info.DnsttStatus = "Starting";
            _children.Start(process);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        context.DnsttProcess = process;
        context.Info.ProcessId = process.Id;
        _log.Info(category, $"dnstt-client started (PID {process.Id}, loopback port {context.DnsttPort}).");
        var timeout = TimeSpan.FromSeconds(context.Profile.Timeouts.ConnectionTimeoutSeconds);
        if (!await listening.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false) || process.HasExited)
        {
            throw new IOException($"dnstt-client did not open its listener on 127.0.0.1:{context.DnsttPort}. See its process log.");
        }

        context.Info.DnsttStatus = "Running";
        _log.Info(category, $"Local forward endpoint ready on 127.0.0.1:{context.DnsttPort}.");
    }

    public async Task StopAsync(CloneContext context)
    {
        var process = context.DnsttProcess;

        if (process is null)
        {
            return;
        }

        var category = LogCategories.Dnstt(context.Id);
        await ChildProcessLifetime.StopAsync(process).ConfigureAwait(false);
        context.Info.ProcessId = 0;
        context.Info.DnsttStatus = "Stopped";
        context.DnsttProcess = null;
        process.Dispose();
        _log.Info(category, "dnstt-client stopped.");
    }

    public bool IsRunning(CloneContext context)
    {
        try
        {
            return context.DnsttProcess is { HasExited: false };
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public Task WaitForExitAsync(CloneContext context, CancellationToken cancellationToken) =>
        context.DnsttProcess?.WaitForExitAsync(cancellationToken) ?? Task.CompletedTask;

    private static void TrackTransportError(CloneContext context, string line)
    {
        var lowered = line.ToLowerInvariant();
        if (lowered.Contains("no such host") || lowered.Contains("lookup ") ||
            lowered.Contains("name resolution") || lowered.Contains("server misbehaving"))
        {
            context.Info.DnsttStatus = "DNS error";
            context.Info.LastError = line.Trim();
        }
        else if (lowered.Contains("connection refused") || lowered.Contains("i/o timeout") ||
                 lowered.Contains("network is unreachable") || lowered.Contains("no route to host"))
        {
            context.Info.DnsttStatus = "Tunnel error";
            context.Info.LastError = line.Trim();
        }
    }
}
