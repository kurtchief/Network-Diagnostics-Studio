# Network Diagnostics Studio — Development Progress

Last updated: 2026-12-10

This is the durable handoff for development sessions. Read `AGENTS.md` first. Build and test evidence below records commands actually run; hardware validation remains separate from simulation.

| Milestone | Scope | Status | Commit | Evidence / next steps |
|---|---|---|---|---|
| M1 | Foundation and architecture | Complete | `9c3b29c` | .NET 10 solution/projects, CI, docs, configuration conventions and baseline harness. `dotnet build NetworkDiagnosticsStudio.slnx -c Release --no-restore --disable-build-servers -m:1` succeeded with 0 warnings/errors; baseline harness passed 1/1. |
| M2 | Core monitoring engine | Complete | `579e28c` | ICMP/DNS/TCP/HTTP(S), bounded scheduler, backoff, jitter, timeout/cancellation, target validation and fault isolation. Full solution build succeeded with 0 warnings/errors; six local probe checks passed, including a loopback TCP test run with elevated process context. |
| M3 | Storage and incident detection | Complete | Recorded at next checkpoint | Versioned SQLite schema, bounded retention and online backup, event/outbox persistence, evidence-based incident correlation, dedupe/recovery and before/during/after context. Full solution build succeeded with 0 warnings/errors; 10/10 integration/scenario/restart/lock checks passed. |
| M4 | Modern Windows desktop | Not Started | — | Next: WPF dashboard, configuration, charts and incident drill-down. |
| M5 | Discovery and topology | Not Started | — | Next: local inventory, bounded opt-in scanning and topology editing. |
| M6 | Incident diagnostics and reports | Not Started | — | Next: bounded diagnostic queue and CSV/JSON/HTML/PDF feasibility. |
| M7 | Distributed agents | Not Started | — | Next: authenticated TLS transport, local queue/replay and Windows service integration. |
| M8 | UniFi integration | Not Started | — | Next: read-only documented API adapter and fixtures. |
| M9 | Hitron HT-EM4 integration | Not Started | — | Next: manual/capability-gated behavior; validate accessible telemetry before claims. |
| M10 | Advanced utilities | Not Started | — | Next: explicit opt-in and bounded scanner, iPerf3 and packet-capture providers. |
| M11 | Polish, packaging and release | Not Started | — | Next: full CI artifacts, release/security review and end-to-end verification. |

## Current state

M1 (`9c3b29c`) and M2 (`579e28c`) are committed and pushed on `codex/network-diagnostics-studio`; M3 is ready for its milestone commit. The development working tree may contain later milestone code; only committed code is durable at the branch head. .NET 10.0.404 is installed. NuGet restore was permitted for the pinned SQLite provider. Hardware access and UniFi credentials have not been provided.

## Known verification limits

- Loopback TCP integration tests are denied by the restricted sandbox and passed when run with the authorized elevated process context.
- Live UniFi/Hitron hardware validation, Windows installer execution, code signing, and service installation require a real target environment and are not claimed by simulation.

## Next action

Continue with M4: replace the WPF template with a working dashboard connected to the local store and probe scheduler. Then continue sequentially through M11 without waiting for another prompt.
