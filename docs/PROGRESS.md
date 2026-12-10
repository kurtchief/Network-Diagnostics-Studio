# Network Diagnostics Studio — Development Progress

Last updated: 2026-12-10

This is the durable handoff for development sessions. Read `AGENTS.md` first. Build and test evidence below records commands actually run; hardware validation remains separate from simulation.

| Milestone | Scope | Status | Commit | Evidence / next steps |
|---|---|---|---|---|
| M1 | Foundation and architecture | Complete | `9c3b29c` | .NET 10 solution/projects, CI, docs, configuration conventions and baseline harness. `dotnet build NetworkDiagnosticsStudio.slnx -c Release --no-restore --disable-build-servers -m:1` succeeded with 0 warnings/errors; baseline harness passed 1/1. |
| M2 | Core monitoring engine | Complete | `579e28c` | ICMP/DNS/TCP/HTTP(S), bounded scheduler, backoff, jitter, timeout/cancellation, target validation and fault isolation. Full solution build succeeded with 0 warnings/errors; six local probe checks passed, including a loopback TCP test run with elevated process context. |
| M3 | Storage and incident detection | Complete | `7df0470` | Versioned SQLite schema, bounded retention and online backup, event/outbox persistence, evidence-based incident correlation, dedupe/recovery and before/during/after context. Full solution build succeeded with 0 warnings/errors; 10/10 integration/scenario/restart/lock checks passed. |
| M4 | Modern Windows desktop | Complete | `d9a7f5e` | WPF dashboard, persisted targets, monitoring controls, live samples/chart, incident drill-down, theme switching and system tray. `dotnet build NetworkDiagnosticsStudio.slnx -c Release --no-restore --disable-build-servers -m:1` succeeded (0 warnings/errors); core suite passed 10/10, desktop view-model test passed 1/1, and the exact Windows executable launched as PID 14492 with a titled main window and isolated SQLite database. Interactive visual review is pending because Computer Use mapped the launch permission request to unrelated LocalNote AI; see `docs/DESKTOP.md`. |
| M5 | Discovery and topology | Complete | this milestone commit | Local adapter/address/gateway/DNS inventory; Windows/Linux route and neighbor parsers; operator-confirmed IPv4 ICMP scanning constrained to an assigned local interface and capped at 256 hosts; user-supplied OUI CSV; editable device parent links and topology graph; SQLite device migrations through schema v3. Full Release solution build succeeded (0 warnings/errors); core/storage/discovery suite passed 14/14 and desktop view-model suite passed 1/1. The Windows executable launched from its exact path as PID 53848 with title `Network Diagnostics Studio` and an isolated database. Subnet scans were tested with deterministic fixtures only; live network coverage remains operator validation. |
| M6 | Incident diagnostics and reports | In Progress | — | Implement bounded incident-triggered diagnostics, adapter/Wi-Fi snapshots, route/DNS comparison and CSV/JSON/HTML/PDF exports. |
| M7 | Distributed agents | Not Started | — | Next: authenticated TLS transport, local queue/replay and Windows service integration. |
| M8 | UniFi integration | Not Started | — | Next: read-only documented API adapter and fixtures. |
| M9 | Hitron HT-EM4 integration | Not Started | — | Next: manual/capability-gated behavior; validate accessible telemetry before claims. |
| M10 | Advanced utilities | Not Started | — | Next: explicit opt-in and bounded scanner, iPerf3 and packet-capture providers. |
| M11 | Polish, packaging and release | Not Started | — | Next: full CI artifacts, release/security review and end-to-end verification. |

## Current state

M1 (`9c3b29c`), M2 (`579e28c`), M3 (`7df0470`), and M4 (`d9a7f5e`) are committed and pushed on `codex/network-diagnostics-studio`; M5 is complete in this milestone commit and M6 is starting. M5's exact SHA is recorded in the follow-up progress update. .NET 10.0.404 and the .NET 10 Windows Desktop runtime are installed. No user network scan was run. Hardware access and UniFi credentials have not been provided.

## Known verification limits

- Loopback TCP integration tests are denied by the restricted sandbox and passed when run with the authorized elevated process context.
- Computer Use's launch approval resolved the target to LocalNote AI. No LocalNote AI files, settings, windows, or resources were accessed or modified; interactive visual QA is skipped until the helper can reliably target Network Diagnostics Studio. Product metadata and the actual executable path/process/window were verified using local Windows tooling.
- Live UniFi/Hitron hardware validation, Windows installer execution, code signing, and service installation require a real target environment and are not claimed by simulation.

## Next action

Continue M6: implement bounded diagnostics and evidence-backed report exports; then continue sequentially through M11 without waiting for another prompt.
