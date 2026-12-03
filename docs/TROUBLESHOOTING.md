# Troubleshooting

The application writes a **separate log file per component** into
`%APPDATA%\MultiDnstt\logs\` (Settings → Open config folder):

| File | Contents |
| --- | --- |
| `connection*.log` | connection and clone states, global errors |
| `dnstt-clone-<n>*.log` | `dnstt-client.exe` output for clone *n* |
| `ssh-clone-<n>*.log` | SSH authentication and forwarding for clone *n* |
| `socks5*.log` | SOCKS5 listener, sessions and endpoint health |
| `hev-socks5-tunnel*.log` | hev-socks5-tunnel stdout/stderr |
| `wintun*.log` | adapter discovery and removal |
| `network*.log` | routes, DNS relay and policy, firewall rules, recovery |
| `health*.log` | clone forwarding probes |

Start there first, the Logs page can stream the same data live and export it.

---

## Build problems

### `NU1301: Unable to load the service index for source https://api.nuget.org...`
NuGet could not reach its feed. Retry with access to `api.nuget.org` or restore from an available
local NuGet feed:

```powershell
dotnet restore MultiDnstt.sln --source 'C:\path\to\local-feed'
```

### `NETSDK1100: To build a project targeting Windows on this operating system...`
The WPF (`net10.0-windows`) projects only build on Windows. Use the GitHub Actions workflow for CI.

### A native binary is missing
Keep all three x64 binaries together under `bin\` next to `MultiDnstt.exe`, or set their folder in
**Settings** and restart the app. **Detect binaries** shows the paths the app is using.

---

## Application problems

### Every clone shows **DNS Failed**
The DNSTT resolver is unreachable. Check:

* Configuration → **UDP resolver address** (`host:port`, for example `8.8.8.8:53`). Replace any
  blank addresses left by upgrading a profile that used encrypted DNS for DNSTT.
* The **DNS Resolver** page resolves the same name from this machine.
* A local firewall or VPN allows the configured UDP resolver port (usually 53).

Routed mode pins DNSTT resolver addresses to the physical network. Disconnect and reconnect to
refresh the pins if the resolver hostname's IPs change. IPv6 **Block** requires a working IPv4
address for the DNSTT resolver.

### A clone shows **Auth Failed** and never retries
Automatic retries stop on a credential or SSH host-key failure. Verify the provider's SSH target,
credentials and fingerprint for that clone in **Configuration**. During an active connection,
use **Save and start selected**, or save and use **Start selected** in Clone Manager. Both use the
latest saved endpoint for that clone. If the connection has already ended, use **Connect**.

### A clone shows **SSH Failed** / **Tunnel Failed** and retries
Expected behaviour: exponential backoff from `reconnectIntervalSeconds` up to `maxBackoffSeconds`.
Check `ssh-clone-<n>*.log` and `dnstt-clone-<n>*.log` for transport timeouts or a refused connection.

### Clones start but the Dashboard doesn't show Connected
The Dashboard needs one healthy clone and, in routed modes, an active Wintun adapter. Check
`connection*.log` for clone failures and `network*.log` for routing setup. The other clones can
continue connecting and retrying after one comes online.

To test end-to-end forwarding, use **Network Settings → Verify now**. Choose a reachable TCP
service for the **Forwarding check** (the default is `1.1.1.1:443`). In routed mode its IP must
go through Wintun: choose an address distinct from the DNSTT resolvers and covered by a split
route when using SplitTunnel. A failed check is logged while healthy clones keep forwarding.

### Port already in use
The app checks for configured port-range overlap and binds the listeners on connect. Default
ports: DNSTT `20000+i`, clone SOCKS5 `30000+i`, central SOCKS5 `10808`. Check which process owns
the port. For a clone, choose unused ranges in **Configuration**; the central port is fixed.
Routed DNS needs both UDP and TCP port 53 free on `127.0.0.1`.

### Balancer rejects everything: “No healthy endpoint available”
No healthy clone is available. Check `health*.log` and the **Clone Manager**. A clone returns to
the balancing pool after a successful forwarding probe.

### hev-socks5-tunnel exits immediately
`hev-socks5-tunnel*.log` contains the last output. Check:

* `wintun.dll` is next to `hev-socks5-tunnel.exe` and both are x64.
* MultiDnstt is running elevated and may create a Wintun adapter.
* Local firewall rules and connections to the SOCKS5 listener at `127.0.0.1:10808` are allowed.

### Routed DNS fails
The DNS upstreams in **Network Settings** must accept TCP on port 53 from the SSH server.
An existing effective Windows DNS policy can conflict with the app's DNS rule. The network log
shows the conflict. To keep the Python client's DNS behavior, leave **Tunnel DNS servers** empty.
Windows will use its existing DNS servers over the physical network. Pick a forwarding-check IP
that differs from those servers, since the app pins their routes outside Wintun.

### Routing/DNS not restored after a crash
The recovery journal is `%APPDATA%\MultiDnstt\network-state.json`. MultiDnstt reads it on startup
and removes the routes, DNS policy, firewall rules and Wintun device associated with that session.
This also repairs a disconnected Wintun device left after a forced exit. To retry, use **Network
Settings → Restore network**. The app keeps the journal if recovery fails; see `network*.log` and
`wintun*.log` for the failed operation.

### No IPv6 connectivity while connected
The default **Block** policy uses a temporary outbound IPv6 firewall rule in routed mode. Use
**Tunnel** to forward IPv6 through an SSH server with IPv6 connectivity, or **Allow** to keep the
normal Windows IPv6 routes. SplitTunnel routes only the IPv6 CIDRs listed.

### Slow throughput
* Raise MTU carefully (default 1400); too high causes fragmentation, too low wastes overhead.
* Check the Load Balancer page: a single overloaded clone shows high `Active conns`; switch the
  strategy to `LeastConnections`.
* DNSTT is a DNS tunnel — expect Mbps at best, not Gbps.

### The app does not start, “Startup error”
The dialog contains the full exception. Most common: `.NET` runtime mismatch (use the
self-contained publish) or the app was started from a folder without write permission (configuration
defaults to `%APPDATA%\MultiDnstt`).

---

## Verification checklist before reporting a bug

1. `Settings → Detect binaries` shows `OK` for all three binaries.
2. Configuration → **Validate** reports “Configuration is valid.”
3. One clone can connect with **SocksOnly** and a reachable forwarding check destination.
4. The **Load Balancer** page shows the endpoint in the pool and active sessions increasing.
5. In routed mode, **Network Settings → Verify now** reports verification passed.
