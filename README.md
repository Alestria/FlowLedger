# FlowLedger · Local Web Traffic Dashboard

A Windows-focused fork of [wxk8bdc/FlowLedger](https://github.com/wxk38bdc/FlowLedger) that turns its ETW-based traffic ledger into a **local web dashboard for Clash Verge Rev (Mihomo)** users running the system proxy.

Everything stays on your machine: no cloud, no CDN assets, no MITM certificates, no proxy configuration changes. The dashboard reads Mihomo's external controller and observes network traffic through ETW — it never intercepts or reroutes anything.

## What this fork adds over upstream

| Feature | Source of truth |
|---|---|
| Local web dashboard (`http://127.0.0.1:8940`) | ASP.NET Core host, zero frontend dependencies |
| Live connections with **application × domain × rule** attribution | Mihomo `/connections` joined with ETW per-process bytes |
| **Confirmed rule-hit statistics** (`DomainSuffix · chatgpt.com — 48 hits`) | `rule` / `rulePayload` fields reported by the core itself |
| Connection outcomes: **matched / blocked / dial-failed** | Mihomo log stream (`/logs`), keyword evidence only |
| Task-manager style process grouping | Parent-process tree from ETW process events |
| Domain ↔ application drill-down ("which app hit this domain, when") | Per-event SQLite ledger, 30-day retention |
| History reports (daily totals, top entities, 4 ledgers) | FlowLedger's SQLite facts + `UsageReports` aggregation |
| Real-time down/up speeds | Derived from per-connection deltas — monotonic, immune to connection churn |

Upstream's WPF desktop app and validation tooling are untouched; see `README.zh-CN.md` for the original project documentation.

## Requirements

- Windows 10/11
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Clash Verge Rev or any Mihomo instance with the **external controller** enabled
- Administrator rights are required for the ETW application layer; without elevation the dashboard automatically degrades to Clash-only data and says so in the UI

## Build and run

```powershell
dotnet build src/FlowLedger.Web/FlowLedger.Web.csproj -c Release
cd src/FlowLedger.Web/bin/Release/net10.0-windows
.\FlowLedger.Web.exe
```

Then open `http://127.0.0.1:8940`. First run: click ⚙ and fill in the controller URL (default `http://127.0.0.1:9097`), the external-controller secret, and the proxy port (default `7897`).

A desktop launcher shortcut (auto-elevating, starts the service if needed, waits until healthy, then opens the browser) is what this author uses; see `scripts/` notes below for the pattern.

## Configuration

Settings are persisted to `%LOCALAPPDATA%\FlowLedger\web-config.json` and reloaded on start. Environment variables override the file:

| Variable | Purpose | Default |
|---|---|---|
| `FLOWLEDGER_CONTROLLER` | Mihomo external controller URL | `http://127.0.0.1:9097` |
| `FLOWLEDGER_CONTROLLER_SECRET` | External controller secret | *(empty)* |
| `FLOWLEDGER_PROXY_PORT` | Local mixed-port used for attribution | `7897` |

The host binds **loopback only**. The secret is read from your local environment or typed into the UI; it lives in memory and in the local settings file, never in code and never off the machine.

## Storage

| File | Content |
|---|---|
| `%LOCALAPPDATA%\FlowLedger\history.sqlite3` | Aggregated observations (hosts, applications, routes, rules) |
| `%LOCALAPPDATA%\FlowLedger\connections.db` | Per-event connection rows for drill-down, pruned to 30 days |

Only observed deltas are written — missing data is never backfilled as zero, following upstream's accounting discipline.

## Verification

- 214 unit tests (`dotnet test` on the full solution) covering the ledger, parsers, proxy sources, storage and report math
- Validated live against Clash Verge Rev with Mihomo `v1.19.33` on a system-proxy setup (TUN explicitly out of scope)

## Upstream

This project is based on [FlowLedger](https://github.com/wxk38bdc/FlowLedger) — an exceptionally well-engineered ETW traffic ledger with 170+ tests, honest quality marking and a strict layer separation. All upstream credit and design belong to its author; this fork's changes are Apache-2.0 like the original.

## License

Apache-2.0 — see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
