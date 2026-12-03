# MultiDnstt — Multi-Clone SlowDNS (DNSTT) + SSH Desktop Client

A native Windows desktop client that runs **independent UDP SlowDNS (DNSTT) tunnels with their own SSH
sessions**, balances SOCKS5 CONNECT traffic across them and optionally routes Windows through Wintun.

```
DNSTT Clone 1 + SSH Session 1 ─┐
DNSTT Clone 2 + SSH Session 2 ─┤
DNSTT Clone 3 + SSH Session 3 ─┤
...                             ├── SOCKS5 Load Balancer  127.0.0.1:10808
DNSTT Clone N + SSH Session N ─┘            │
                                            ▼
                                 hev-socks5-tunnel.exe
                                            │
                                            ▼
                                     Wintun Adapter (wintun.dll)
                                            │
                                            ▼
                                    Windows Network (routing + DNS)
```

Each clone owns its **own `dnstt-client.exe` process, its own ports, its own SSH authentication
session, its own PID, state, latency, health check and reconnection backoff**. A failure in one
clone never touches a healthy clone.

---

## Requirements

| Item | Value |
| --- | --- |
| OS | Windows 10 / 11, x64 |
| SDK | .NET 10 SDK (`net10.0-windows`), for building from source |
| Rights | The desktop app requests administrator rights for Wintun and Windows networking |
| Network | Access to `api.nuget.org` for package restore |

## Repository layout

```
MultiDnstt.sln                    Visual Studio solution
Directory.Build.props             shared build properties
nuget.config                      NuGet feed configuration
src/MultiDnstt.Core/              services, tunnel, proxy, network, configuration, logging
src/MultiDnstt.App/               WPF application (MVVM, MaterialDesign themes)
tests/MultiDnstt.Tests/           xunit tests (validator, strategies, real SOCKS5 balancer tests)
bin/                              external binaries: dnstt-client.exe, hev-socks5-tunnel.exe, wintun.dll
examples/profile.example.json     dummy example profile (no real credentials)
docs/TROUBLESHOOTING.md           diagnostics guide
.github/workflows/                Windows x64 CI pipeline
```

## Build from a clean checkout

```powershell
# 1. restore
dotnet restore MultiDnstt.sln

# 2. build and test
dotnet build MultiDnstt.sln -c Debug --no-restore
dotnet test MultiDnstt.sln -c Debug --no-build --no-restore

# 3. self-contained release publish (win-x64)
dotnet publish src/MultiDnstt.App/MultiDnstt.App.csproj -c Release -r win-x64 --self-contained true -o publish
```

The published output is:
```
publish/
├── MultiDnstt.exe                the application (self-contained, no .NET install required)
├── bin/
│   ├── dnstt-client.exe
│   ├── hev-socks5-tunnel.exe
│   └── wintun.dll
├── examples/profile.example.json
└── docs/TROUBLESHOOTING.md
```

Keep the entire `publish` folder together. Launch `MultiDnstt.exe`; Windows prompts for elevation.

## First run

1. In **Configuration**, fill in the DNSTT domain, UDP resolver (`host:port`) and server public key, and the SSH
   credentials. The provider's DNSTT server must already forward to the SSH host and port you enter.
   Set the provider's SSH host-key fingerprint if available. Use an OpenSSH-format file for private
   key authentication. The provider must support the [SSH client's algorithms](https://tmds.github.io/Tmds.Ssh/#supported-algorithms).
2. Use **DNSTT and SSH settings for** to edit the profile defaults or a clone's overrides. Each
   clone inherits the defaults for sections it doesn't override. Choose a clone count from 1 to 64
   (default 8), then **Save profile**. **Profiles** can import `examples/profile.example.json` as
   a starting point. Passwords and key passphrases are protected with Windows DPAPI on save and
   omitted from exports. To use different servers at the same time, select a clone and enter its DNSTT
   and SSH overrides, or use **Copy server settings** to copy another saved profile's defaults into it.
   You can edit just a clone's resolver while leaving its other settings inherited. **Apply resolver
   to all clones** copies the UDP resolver address into the current draft.
   To assign from a list, choose **Evenly** or **Randomly** under **DNSTT UDP resolvers for all
   clones**. Edit the prefilled addresses directly (one per line or comma-separated).
   **Evenly** cycles through the list in order;
   **Randomly** shuffles that order each time you connect. Both use each resolver once before
   reusing any. Save the profile and reconnect to apply changes to the assignment or list. Check
   the **Resolver** column in **Clone Manager** to see the assigned addresses. **Manual** restores
   the profile's stored default and per-clone resolvers.
   During a connection, **Save and start selected** applies the edited endpoint to that clone. You can
   also save the profile first and use **Start selected** in Clone Manager. Other clones keep running;
   profile switches and shared network or port changes take effect on the next connection.
3. In **Network Settings**, choose a mode and a **Forwarding check** TCP endpoint reachable from
   the SSH server. For routed mode its IP must be routed through Wintun and must differ from the
   DNSTT resolver IPs. In split mode, include the check IP in a split CIDR.
4. Press **Connect**. The Dashboard shows aggregate health and throughput; **Clone Manager** and
   **Logs** show each clone's status and component logs.

Configuration lives in `%APPDATA%\MultiDnstt\` (`settings.json`, `profiles\`, `logs\`).
Existing UDP resolver settings are carried forward. If a profile used DoH or DoT, enter new UDP
addresses for the affected defaults, clone overrides or resolver list before connecting.

In **Profiles → Join profiles**, choose a clone count per source. For example, 3 from A and 2 from B
create a new five-clone profile. It copies the source clones in order, repeating as needed, and keeps
their resolved addresses as manual settings. The first included profile supplies shared settings such
as routing and ports. To rename a profile, select it, edit **New name**, and click **Rename selected**.
If that profile is running, disconnect it first. The Profiles list updates automatically when you
rename, add, or delete `.json` files in the profiles folder.

In **Settings → Appearance**, choose **System** (follows Windows), **Light**, **Dark**, or
**Custom**. Custom starts from a Light or Dark palette. Use the swatches or enter `#RRGGBB`
colors to override it. Interface font, technical font, and text size work with any theme.
Select **Save settings** to apply your choices immediately and keep them for the next launch.

## How the connection chain works

1. Each clone independently starts `dnstt-client.exe` listening on `127.0.0.1:<20000+i>`.
2. Each clone opens its **own** SSH connection through that port and starts its own dynamic
   (SOCKS5) forward on `127.0.0.1:<30000+i>`.
3. The central **SOCKS5 load balancer** listens on `127.0.0.1:10808` and chains every client
   session (real RFC 1928 `CONNECT`) to one healthy clone endpoint — one connection, one clone,
   never split across tunnels.
4. In routed modes, `hev-socks5-tunnel.exe` starts as soon as the first clone's SSH and SOCKS5
   listener are ready. HEV owns the Wintun adapter, and the app applies Windows routes and DNS
   policy. Forwarding and DNS checks run in the background. When the last healthy clone goes
   offline, the app stops HEV and restores Windows networking. Routing resumes when a clone recovers.
5. **Disconnect** stops all clones and restores networking. If cleanup is interrupted, the app
   replays the recovery journal on the next start.

The Dashboard reports **Connected** when a healthy clone is available and the selected mode is
ready. **Network Settings → Verify now** checks end-to-end routed TCP and DNS.

## Routing and DNS

| Mode | Behavior |
| --- | --- |
| **SocksOnly** | Exposes `127.0.0.1:10808` for applications that use SOCKS5. |
| **FullTunnel** | Directs default IPv4 Internet traffic into Wintun. More-specific local routes and DNSTT transport bypass routes take precedence. |
| **SplitTunnel** | Adds the specified CIDRs to Wintun. |

The SOCKS5 path carries TCP. For managed DNS, the local relay accepts UDP and TCP on `127.0.0.1:53`
and forwards DNS via TCP port 53 through the SSH tunnels. A failed query can retry through a fresh
SOCKS5 connection. In either routed mode, an empty tunnel DNS list keeps Windows DNS on the
physical network, as in the Python client. Routed mode pins DNSTT resolver IPs outside Wintun.
Resolver hostnames are bootstrapped when routing starts or when a clone starts with a new resolver.
Added resolver routes and DNS rules are cleaned up with the rest of the connection on disconnect.
Routed mode requires Windows Firewall profiles that allow the app's local rules.

IPv6 **Block** (default) blocks outbound IPv6 in routed mode. **Tunnel** routes IPv6 through
Wintun (only the configured IPv6 CIDRs in SplitTunnel); the SSH server must be able to reach those
destinations. **Allow** keeps IPv6 on its normal Windows routes.

## Tests

`MultiDnstt.Tests` contains:

* `ProfileValidatorTests` — clone-count bounds (1–64), fixed port 10808, port-range collisions.
* `SecretProtectorTests` — DPAPI round trip, plain example profiles still import.
* `LoadBalancingStrategyTests` — round-robin fairness, least-connections ordering, the exact
  connection-state vocabulary from the specification.
* `SocksLoadBalancerTests` — **real** SOCKS5 sessions through the balancer to a real upstream
  SOCKS5 endpoint: relay both directions, round-robin distribution, unhealthy endpoints skipped,
  rejection when no endpoint exists, clean shutdown.
* `DnsRelayTests` — UDP and TCP client queries forwarded through a real SOCKS5 listener; bootstrap
  queries use the pinned resolver address.

## Continuous integration

`.github/workflows/windows-x64.yml` builds, tests and publishes a self-contained win-x64 release
on every push and pull request, and uploads the publish folder as an artifact.

## License and third-party components

* `dnstt-client` — SlowDNS client (https://www.laptop.org/dnstt/)
* [hev-socks5-tunnel](https://github.com/heiher/hev-socks5-tunnel) — Wintun/SOCKS5 packet forwarder
* `wintun.dll` — WireGuard Wintun driver (WireGuard LLC)
* Tmds.Ssh, Serilog, MaterialDesignInXamlToolkit — NuGet packages (see `nuget.config`)

Check the bundled tools with `dnstt-client -h` and `hev-socks5-tunnel --version`.
