# NetScope

**Windows Local Network Intelligence** — a local-first traffic observation dashboard that answers one question:

> **What is this computer actually accessing, which apps do it, how much traffic, and how much of it goes through the proxy?**

NetScope is a fork of [FlowLedger](https://github.com/wxk38bdc/FlowLedger) — an exceptionally well-engineered ETW traffic ledger — extended with a local web dashboard for **Clash Verge Rev / Mihomo** on the system proxy.

Everything stays on your machine. No cloud, no CDN assets, no MITM certificates, no proxy configuration changes. NetScope reads Mihomo's external controller and observes the network through ETW; it never intercepts or reroutes a single packet.

## Architecture: two observation layers

NetScope deliberately does **not** rely on the proxy as the sole data source. A proxy only sees what flows through it — direct connections, other VPNs, DNS resolved inside the core, and apps that bypass the system proxy are all invisible to it. Windows is the global observation layer; Mihomo is the proxy analysis layer.

| Layer | Source | What it provides |
|---|---|---|
| **Windows global** | ETW kernel TCP/UDP events | Every connection regardless of proxy, with PID, remote IP:port and byte counts |
| | Process API / IP Helper | Process identity, parent-process tree (Task-Manager style grouping), TCP snapshots |
| | DNS-Client ETW | Observed `domain → IP` evidence (with TTL expiry) for naming direct endpoints |
| **Mihomo proxy layer** | `/connections` | Target domain, per-connection bytes, confirmed routing rule (`rule` / `rulePayload`) |
| | log stream (`/logs`) | Connection outcomes: matched / REJECT blocked / dial failed — keyword evidence only |

**Anti-double-counting:** loopback app→proxy connections belong to the proxy layer (per-connection deltas); the tunnel's underlying transport is never re-added as app traffic. Direct traffic is counted from ETW. Missing data is never backfilled as zero.

**Domain confidence ladder:** Mihomo metadata (confirmed) → observed DNS query (evidence) → cached DNS mapping (evidence, TTL) → bare IP (never guessed).

**Path taxonomy:** proxy (Mihomo) / direct / potentially other proxy / unknown — non-Mihomo traffic is never labelled DIRECT.

## Features

- **Overview dashboard** — today's connection count, traffic, distinct domains and apps; live speed badges; download/upload trend with a live-growing tail; proxy vs direct ratio ring
- **Domain & application ranking**, clickable drill-down: which apps hit a domain (and when), which domains an app resolved, recent events per entity
- **Rule-hit statistics** — `DomainSuffix · chatgpt.com — 48 hits`, reported by the core itself (confirmed, not inferred)
- **Connection outcomes** — attempted / blocked / failed, streamed from the Mihomo log endpoint
- **Direct endpoints (ETW layer)** — non-loopback endpoints per application, proxy-invisible traffic included; domains attached only from DNS evidence
- **24h × 7d heatmap history** — per-hour, per-day traffic intensity, logarithmic color scale, from local SQLite accumulation
- **Real-time connections table** — domain × application × route × rule per connection, fully clickable
- **Four persistence streams** — hosts, applications, routes, rules — queryable over configurable ranges

## Requirements

- Windows 10/11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download) for the dashboard window
- Clash Verge Rev or any Mihomo instance with the **external controller** enabled
- Administrator rights unlock the ETW layers; without elevation the dashboard automatically degrades to Mihomo-only data and says so in the UI

## Build and run

```powershell
dotnet build src/FlowLedger.Web/FlowLedger.Web.csproj -c Release
cd src/FlowLedger.Web/bin/Release/net10.0-windows
.\FlowLedger.Web.exe
```

The dashboard opens in a Windows window. Closing it keeps capture running in the notification area. Use the tray menu to reopen the window, open it in a browser, or exit NetScope.

On the first run, open Settings and enter the controller URL (default `http://127.0.0.1:9097`), the external-controller secret, and the mixed port (default `7897`). Settings persist to disk and reload on start.

The desktop window runs with user privileges and starts a separate collector that requests administrator privileges for ETW. Declining UAC starts the collector with reduced capture capabilities. To start only the collector, run `FlowLedger.Web.exe --headless` and open `http://127.0.0.1:8940`.

## Configuration

| Variable | Purpose | Default |
|---|---|---|
| `FLOWLEDGER_CONTROLLER` | Mihomo external controller URL | `http://127.0.0.1:9097` |
| `FLOWLEDGER_CONTROLLER_SECRET` | External controller secret | *(empty)* |
| `FLOWLEDGER_PROXY_PORT` | Local mixed port for attribution | `7897` |

The host binds **loopback only**. The secret lives in memory and the local settings file — never in code, never off the machine.

## Storage

| File | Content |
|---|---|
| `%LOCALAPPDATA%\FlowLedger\history.sqlite3` | Aggregated observations (hosts, applications, routes, rules) |
| `%LOCALAPPDATA%\FlowLedger\connections.db` | Per-event connection rows for drill-down, pruned to 30 days |

## Data quality notes

This project is built on strict accounting discipline inherited from FlowLedger: observed deltas only, byte conservation, capacity flags, and honest degradation. In environments where DNS resolution happens inside the proxy core (DoH, hosts mapping), Windows DNS events are rare and direct endpoints are shown with bare IPs — by design, not a defect: no domain is ever attached without evidence.

## Verification

- 221 unit tests (`dotnet test` on the full solution) covering ledgers, parsers, proxy sources, DNS cache, storage and report math
- Validated live against Clash Verge Rev with Mihomo `v1.19.33` on a system-proxy setup (TUN explicitly out of scope): ~19k daily events, 200+ distinct domains, proxy-invisible direct traffic observed via ETW

## Upstream and license

Built on [FlowLedger](https://github.com/wxk38bdc/FlowLedger) — all upstream credit and design belong to its author. NetScope's changes are Apache-2.0 like the original; see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This tool is for monitoring **your own** machines or ones you are authorized to observe. NetScope captures connection metadata only (domains, ports, byte counts, process names) — never traffic content, never URL query parameters, never credentials.
