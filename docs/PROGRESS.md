# Network Diagnostics Studio — Development Progress

Last updated: 2026-12-10

This is the durable handoff for development sessions. Read `AGENTS.md` first. Build and test evidence below records commands actually run; hardware validation remains separate from simulation.

| Milestone | Scope | Status | Commit | Evidence / next steps |
|---|---|---|---|---|
| M1 | Foundation and architecture | Complete | `9c3b29c` | .NET 10 solution/projects, CI, docs, configuration conventions and baseline harness. `dotnet build NetworkDiagnosticsStudio.slnx -c Release --no-restore --disable-build-servers -m:1` succeeded with 0 warnings/errors; baseline harness passed 1/1. |
| M2 | Core monitoring engine | Complete | `579e28c` | ICMP/DNS/TCP/HTTP(S), bounded scheduler, backoff, jitter, timeout/cancellation, target validation and fault isolation. Full solution build succeeded with 0 warnings/errors; six local probe checks passed, including a loopback TCP test run with elevated process context. |
| M3 | Storage and incident detection | Complete | `7df0470` | Versioned SQLite schema, bounded retention and online backup, event/outbox persistence, evidence-based incident correlation, dedupe/recovery and before/during/after context. Full solution build succeeded with 0 warnings/errors; 10/10 integration/scenario/restart/lock checks passed. |
| M4 | Modern Windows desktop | Complete | `d9a7f5e` | WPF dashboard, persisted targets, monitoring controls, live samples/chart, incident drill-down, theme switching and system tray. `dotnet build NetworkDiagnosticsStudio.slnx -c Release --no-restore --disable-build-servers -m:1` succeeded (0 warnings/errors); core suite passed 10/10, desktop view-model test passed 1/1, and the exact Windows executable launched as PID 14492 with a titled main window and isolated SQLite database. Interactive visual review is pending because Computer Use mapped the launch permission request to unrelated LocalNote AI; see `docs/DESKTOP.md`. |
| M5 | Discovery and topology | Complete | `374860a` | Local adapter/address/gateway/DNS inventory; Windows/Linux route and neighbor parsers; operator-confirmed IPv4 ICMP scanning constrained to an assigned local interface and capped at 256 hosts; user-supplied OUI CSV; editable device parent links and topology graph; SQLite device migrations through schema v3. Full Release solution build succeeded (0 warnings/errors); core/storage/discovery suite passed 14/14 and desktop view-model suite passed 1/1. The Windows executable launched from its exact path as PID 53848 with title `Network Diagnostics Studio` and an isolated database. Subnet scans were tested with deterministic fixtures only; live network coverage remains operator validation. |
| M6 | Incident diagnostics and reports | Complete | `457c71a` | Added a bounded incident diagnostics channel and hosted worker; persisted local interface/route/neighbor/Wi-Fi snapshots, bounded ICMP TTL traces and system-versus-configured-DNS comparisons; added CSV/JSON/HTML/PDF incident exports and CSV formula neutralization. `dotnet build NetworkDiagnosticsStudio.slnx -c Release --no-restore --disable-build-servers -m:1 -v:minimal` succeeded (0 warnings/errors), core harness passed 18/18 including loopback resolver, export/round-trip and injection cases, and desktop harness passed 1/1. Exact executable launch verified PID 55864, process/assembly `NetworkDiagnosticsStudio`, title/product/file description/company `Network Diagnostics Studio`, runtime config and hosting dependency present, isolated DB created, and process remained alive after startup. Interactive visual QA remains skipped due the unrelated Computer Use app resolution; no LocalNote AI resources were accessed. See `docs/DIAGNOSTICS.md` for bounds and validation limits. |
| M7 | Distributed agents | Complete | `f1dd411` | Windows service/console agent, authenticated HTTPS controller, explicit certificate enrollment, desktop trust management, SQLite outbox/retry/deduplication, clock alignment, and cross-agent incident correlation. Full Release solution build succeeded with 0 warnings/errors; core/integration harness passed 22/22 and desktop harness 1/1. `dotnet publish src/Nds.Agent/Nds.Agent.csproj -c Release -r win-x64 --self-contained true -o src/Nds.Agent/bin/m7-agent-win-x64` succeeded; the published `Nds.Agent.exe help` ran successfully. Service installation, private-key ACLs, firewall scope, and real multi-host validation remain operator checks. See `docs/AGENTS-AND-SYNC.md`. |
| M8 | UniFi integration | Not Started | — | Next: read-only documented API adapter and fixtures. |
| M9 | Hitron HT-EM4 integration | Not Started | — | Next: manual/capability-gated behavior; validate accessible telemetry before claims. |
| M10 | Advanced utilities | Not Started | — | Next: explicit opt-in and bounded scanner, iPerf3 and packet-capture providers. |
| M11 | Polish, packaging and release | Not Started | — | Next: full CI artifacts, release/security review and end-to-end verification. |

## Current state

M1 (`9c3b29c`), M2 (`579e28c`), M3 (`7df0470`), M4 (`d9a7f5e`), M5 (`374860a`), M6 (`457c71a`), and M7 (`f1dd411`) are committed on `codex/network-diagnostics-studio`. M8 is next. .NET 10.0.404 and the .NET 10 Windows Desktop runtime are installed. No user network scan was run. Hardware access and UniFi credentials have not been provided.

## Known verification limits

- Loopback TCP integration tests are denied by the restricted sandbox and passed when run with the authorized elevated process context.
- Computer Use's launch approval resolved the target to LocalNote AI. No LocalNote AI files, settings, windows, or resources were accessed or modified; interactive visual QA is skipped until the helper can reliably target Network Diagnostics Studio. Product metadata and the actual executable path/process/window were verified using local Windows tooling.
- Live UniFi/Hitron hardware validation, Windows installer execution, code signing, and service installation require a real target environment and are not claimed by simulation.

## Next action

M7 is complete. Begin M8 by reviewing current official UniFi API documentation and implement only documented, read-only capabilities with fixtures, throttling, credential protection, and clear unsupported behavior. Continue sequentially through M11 without waiting for another prompt.
