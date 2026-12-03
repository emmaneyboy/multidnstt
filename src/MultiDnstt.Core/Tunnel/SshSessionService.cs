using MultiDnstt.Core.Configuration;
using MultiDnstt.Core.Logging;
using Tmds.Ssh;

namespace MultiDnstt.Core.Tunnel;

public interface ISshSessionService
{
    Task ConnectAsync(CloneContext context, CancellationToken cancellationToken);
    Task DisconnectAsync(CloneContext context);
    Task WaitForDisconnectAsync(CloneContext context, CancellationToken cancellationToken);
    bool IsForwarding(CloneContext context);
}

/// <summary>Owns one authenticated SSH client and dynamic SOCKS5 listener per DNSTT clone.</summary>
public sealed class SshSessionService(ILogService log) : ISshSessionService
{
    private readonly object _gate = new();
    private readonly Dictionary<int, Session> _sessions = new();

    private sealed record Session(SshClient Client, SshSocksForward Forward);

    public async Task ConnectAsync(CloneContext context, CancellationToken cancellationToken)
    {
        var category = LogCategories.Ssh(context.Id);
        var ssh = context.Profile.Ssh;
        var pinned = ssh.HostKeyFingerprint?.Trim().TrimEnd('=');
        var keyMismatch = false;
        SshClient? client = null;
        SshSocksForward? forward = null;
        try
        {
            var settings = new SshClientSettings
            {
                HostName = "127.0.0.1",
                Port = context.DnsttPort,
                UserName = ssh.Username,
                Credentials = CreateCredentials(ssh),
                ConnectTimeout = TimeSpan.FromSeconds(context.Profile.Timeouts.ConnectionTimeoutSeconds),
                KeepAliveInterval = TimeSpan.FromSeconds(Math.Max(0, ssh.KeepAliveSeconds)),
                AutoConnect = false,
                AutoReconnect = false,
                BatchMode = true,
                UserKnownHostsFilePaths = [],
                GlobalKnownHostsFilePaths = [],
                HostAuthentication = (host, _) =>
                {
                    var received = "SHA256:" + host.ConnectionInfo.ServerKey.Key.SHA256FingerPrint.TrimEnd('=');
                    log.Info(category, $"SSH host key {received}.");
                    keyMismatch = !string.IsNullOrEmpty(pinned) && !string.Equals(pinned, received, StringComparison.Ordinal);
                    return ValueTask.FromResult(!keyMismatch);
                },
            };

            log.Info(category, $"Opening SSH for '{ssh.Username}' through 127.0.0.1:{context.DnsttPort} " +
                $"(DNSTT server target {ssh.Host}:{ssh.Port}).");
            client = new SshClient(settings);
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            forward = new SshSocksForward(client, context, log);
            cancellationToken.ThrowIfCancellationRequested();

            lock (_gate)
            {
                _sessions.Add(context.Id, new Session(client, forward));
            }

            client = null;
            forward = null;
            context.Info.SshStatus = $"Authenticated (SOCKS5 :{context.SocksPort})";
            log.Info(category, $"SSH authenticated; dynamic forwarding on 127.0.0.1:{context.SocksPort}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (keyMismatch || ex is SSHAuthenticationFailedException ||
            ex is SshConnectionException && ex.Message.Contains(" - AuthenticationFailed - ", StringComparison.Ordinal))
        {
            var message = keyMismatch ? "The provider's SSH host key does not match the profile." : ex.Message;
            context.Info.SshStatus = "Auth failed";
            log.Error(category, message);
            throw new SSHAuthenticationFailedException(message, ex);
        }
        catch (Exception ex)
        {
            context.Info.SshStatus = "SSH failed";
            log.Error(category, $"SSH connection or forwarding failed: {ex.Message}");
            throw new SSHConnectionFailedException(ex.Message, ex);
        }
        finally
        {
            await DisposeAsync(client, forward).ConfigureAwait(false);
        }
    }

    public bool IsForwarding(CloneContext context)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(context.Id, out var session) && session.Forward.IsRunning;
        }
    }

    public Task WaitForDisconnectAsync(CloneContext context, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(context.Id, out var session)
                ? session.Forward.WaitForStopAsync(cancellationToken)
                : Task.CompletedTask;
        }
    }

    public async Task DisconnectAsync(CloneContext context)
    {
        Session? session;
        lock (_gate)
        {
            if (!_sessions.Remove(context.Id, out session))
            {
                return;
            }
        }

        await DisposeAsync(session.Client, session.Forward).ConfigureAwait(false);
        context.Info.SshStatus = "Disconnected";
        log.Info(LogCategories.Ssh(context.Id), "SSH session closed.");
    }

    private static List<Credential> CreateCredentials(SshSettings ssh)
    {
        var credentials = new List<Credential>();
        if (ssh.AuthMode is SshAuthMode.PrivateKey or SshAuthMode.PasswordAndKey)
        {
            if (!File.Exists(ssh.PrivateKeyFile))
            {
                throw new SSHAuthenticationFailedException("The configured SSH private key file could not be found.");
            }

            credentials.Add(new PrivateKeyCredential(ssh.PrivateKeyFile, password: ssh.PrivateKeyPassphrase));
        }

        if (ssh.AuthMode is SshAuthMode.Password or SshAuthMode.PasswordAndKey)
        {
            credentials.Add(new PasswordCredential(ssh.Password));
        }

        return credentials;
    }

    private static async Task DisposeAsync(SshClient? client, SshSocksForward? forward)
    {
        try
        {
            if (forward is not null)
            {
                await forward.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            client?.Dispose();
        }
    }
}

public sealed class SSHAuthenticationFailedException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class SSHConnectionFailedException(string message, Exception? inner = null) : Exception(message, inner);
