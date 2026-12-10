# AGENTS.md — Network Diagnostics Studio

## Mission and operating contract

Build **Network Diagnostics Studio**, a production-quality, local-first Windows network monitoring, troubleshooting, and incident-correlation application. The primary use case is diagnosing intermittent 10–15-second network outages in a UniFi UDR7 home network with Hitron HT-EM4 MoCA 2.5 adapters and several MoCA-backhauled UniFi access points. The application must also work on generic home and business networks without UniFi or MoCA.

**Work autonomously through every milestone in this file, in order, without asking the user to prompt "continue" after each milestone.** Implement actual code, tests, documentation, and packaging, not just plans or stubs. Commit each completed milestone and push commits to the working development branch. Keep working through subsequent milestones in the same Codex run as long as the session and available tool permissions permit. A repository instruction file cannot itself guarantee endless execution, background operation, or continuation after the Codex session ends; make progress durable and resumable.

Do not declare the product complete until all acceptance criteria below are demonstrated. If blocked by hardware, unavailable credentials, missing Windows runners, inaccessible device APIs, or session/runtime constraints, finish all unblocked items; record exact blockers and test instructions in `docs/PROGRESS.md`, commit the work, and report honestly. Do not invent device data, test outcomes, successful builds, API endpoints, or integrations.

## Repository workflow and autonomy

1. Start by examining the repo, this file, and `docs/PROGRESS.md` if it exists. Preserve existing work.
2. Create or use a development branch named `codex/network-diagnostics-studio` (or the current Codex-managed branch if the environment controls branching). Do not force-push or overwrite others' work. Do not merge to `main` without explicit user authorization.
3. Create the solution and the initial version of `docs/PROGRESS.md` in M1. In that progress file maintain a table of milestones with statuses: Not Started, In Progress, Complete, or Blocked; include commit SHAs, evidence (test commands and outcomes), and next steps.
4. For each milestone: implement, add/update tests, update docs, run appropriate format/build/tests, fix failures, update `docs/PROGRESS.md`, then commit using `M#: description` and push. If the scope is large, make additional sensible checkpoint commits, but end with an auditable milestone completion commit.
5. After committing M#, immediately begin M#+1 without requiring another user message. Re-read this file and `docs/PROGRESS.md` after context compaction or a resumed session; pick up from the next incomplete item.
6. If a build fails, inspect logs, fix the actual cause and rerun checks. Do not bypass failing tests, silently remove checks, or mark a milestone complete without evidence.
7. Maintain a changelog, meaningful README setup instructions, architecture docs, security guidance, and current project status. Prefer clear, small, reviewable changes with conventional code quality.
8. Use existing GitHub Actions for CI and releases; release installers and portable packages as downloadable artifacts. CI must build and test on `windows-latest`; cross-platform components should also test on Ubuntu.
9. Research current supported SDK/library versions and actual API capabilities before integrating; pin dependencies and avoid abandoned or unnecessary packages. Prefer .NET 10 LTS, C#, WPF for Windows desktop, .NET Worker/Generic Host for background services, SQLite, MVVM, Serilog or equivalent, and a maintained charting library. Shared monitoring/core code should be cross-platform to allow future Linux agents.
10. Avoid introducing hard dependencies on unavailable home hardware. Implement adapters behind interfaces and provide fixtures, mocked/simulated telemetry, graceful fallback, and manual configuration. Device-specific capabilities must be verified against vendor docs or actual observations before being advertised as supported.
11. Do not request secrets in source code or log credentials. Use OS-backed secure storage for credentials. Never commit real IPs, passwords, API keys, captured private traffic, or personal network inventories.

## Functional requirements

- **Monitoring:** concurrent, cancellation-aware, configurable ICMP, DNS, TCP, and HTTPS probes with accurate timestamps, success/failure, latency, errors, configurable intervals/timeouts, bounded concurrency, jitter, and backoff. IPv4 and IPv6, multiple public destinations, gateway, local devices.
- **Incident engine:** correlate synchronized outages across nodes and probe types; deduplicate transient probe failures; store before/during/after context; classify probable segments with evidence and uncertainty, including WAN, local gateway, DNS, client Wi-Fi, MoCA-backhaul/AP, and external endpoint outages. Do not imply causality from one lost ping.
- **Storage:** versioned SQLite schema, migration strategy, bounded retention, backups, reliable behavior during database locks and process restarts; incident, device, telemetry, diagnostic, configuration, and agent records.
- **UI:** modern accessible WPF dashboard, light/dark themes, high-DPI support, live charts, monitoring targets, topology, outage timeline, incident drill-down, filters, device details, logs, and system tray controls. Show source and timestamp for all conclusions; simulated data must be clearly labeled.
- **Network discovery:** local adapter/gateway/DNS inventory; opt-in bounded subnet scanning, ARP/neighbor data, reverse DNS, MAC vendor identification from a maintained or user-supplied dataset, topology editing and manual device addition. Never run unrestricted invasive scans automatically.
- **Diagnostics:** incident-triggered traceroute, DNS comparison, TCP/HTTPS tests, local interface details, gateway/route changes, ARP neighbor snapshots, Wi-Fi BSSID/RSSI/roaming when supported; explicitly label unsupported privileges or unavailable commands. Optional packet capture and iPerf3 must be opt-in, off by default.
- **Distributed agents:** standalone desktop/controller plus lightweight Windows service monitoring agent; authenticated/encrypted communication, per-agent identity, local offline SQLite queue, durable synchronization/retry/deduplication, time alignment and clock skew handling. Do not assume a central controller is always reachable.
- **UniFi integration:** optional, least-privilege and read-only; prefer documented/current APIs for device, gateway, WAN, Wi-Fi, client, port and event data. Support connection testing, version detection, credential protection, throttling and graceful feature gating. No undocumented SSH or private APIs as a required path; clearly label optional advanced access.
- **Hitron HT-EM4 integration:** optional monitoring using verified access to management UI/API/metrics. Implement capability detection, periodic polling with timeouts, validated parsing, fixture tests, and a manual/unsupported mode. Do NOT invent HT-EM4 MAC prefixes, credentials, metric endpoints or counter semantics. Support adapters that do not appear as DHCP clients; leave user-guided discovery and accessible telemetry as best-effort.
- **Reports:** real CSV/JSON/HTML incident export, PDF export if feasible with a maintained library and license-compatible implementation; accurate summaries, graph snapshots, investigation suggestions, evidence and confidence.
- **Advanced tools:** opt-in iPerf3, constrained network port scanning, optional Wi-Fi diagnostics and packet capture; warn about required privileges; no unauthorized external scans.
- **Distribution:** Windows self-contained installer and portable ZIP, CI tests, signed-binary workflow documentation (do not pretend unsigned builds are signed), versioning, changelog, update strategy that is user-controlled.
- **Security:** local-first with no telemetry/cloud dependency; authenticate remote agents; TLS where data leaves loopback; least privilege; verify certificates; protect input; avoid unsafe process invocation; bounded logging; default no packet capture; no scan beyond a user's authorized networks; code signing and credential storage guidance.

## Milestone execution plan and completion gates

### M1 — Foundation and architecture
Create solution structure (Core, Probes, Storage, Desktop, Agent, Integrations, Diagnostics, Tests), dependency injection, logging, configuration, README, architecture/ADR docs, GitHub CI (Windows build, tests; Linux core tests), editorconfig, gitignore and project status. **Gate:** solution restores and builds; basic test suite passes; CI exists.

### M2 — Core monitoring engine
Implement real ICMP/DNS/TCP/HTTPS probes, scheduled concurrent execution, configurable target groups and intervals/timeouts, cancellation and fault isolation, basic results models. **Gate:** integration/unit tests for success, timeout, DNS error, HTTPS error and cancellation; cross-platform tests.

### M3 — Storage and incident detection
SQLite persistence/migrations/retention; incident correlation, duration and dedupe, time stamps and event snapshots. Deterministic synthetic scenarios (WAN, DNS, gateway, MoCA segment, client Wi-Fi) with evidence and uncertainty. **Gate:** DB and scenario tests, recovery/restart tests.

### M4 — Modern Windows desktop
WPF MVVM desktop application, onboarding, targets/config editing, monitoring start/stop, live dashboard and charts, incident list/details, accessibility and dark/light themes, safe error states and system tray support. **Gate:** Windows build and UI/view-model tests, screenshots or documented manual verification.

### M5 — Discovery and topology
Interface and route inventory; authorized local scanning with scope/limits, neighbor and DNS enumeration, manual device entry, vendor lookup, topology graph/editor. **Gate:** test fixtures for networks with/without discovery and no privileged access.

### M6 — Incident-triggered diagnostics and reporting
Bounded diagnostics queue, traceroute, DNS comparator, network adapter snapshots and Wi-Fi state where available, CSV/JSON/HTML and PDF report export, incident evidence/report UI. **Gate:** export round-trip/tests and deterministic outage reports.

### M7 — Distributed monitoring agents
Windows service, agent enrollment/identity, authenticated TLS controller communication, durable offline queue and recovery, backfill, timestamps and UI agent management. **Gate:** multi-agent integration tests covering controller downtime and replay, plus Windows service build.

### M8 — UniFi integration
Read-only UniFi connector using verified supported API endpoints, optional credentials, discovery/status/health/event collection, throttling, permission errors and graceful degradation. **Gate:** mocked fixture tests + clear real-device validation instructions, no untested API claims.

### M9 — Hitron HT-EM4 MoCA integration
Device configuration, reachable management discovery options, documented diagnostics where feasible, validated HTTP/client parsing with fixtures; MoCA segment correlation; fallback to ping-only and manual management when UI endpoints or credentials unavailable. **Gate:** fixture tests and documented boundaries of verified vs unverified telemetry.

### M10 — Advanced utilities
Opt-in iPerf3 integration, bounded authorized port scanner, optional Wi-Fi analysis, optional packet trace provider, privilege checks and UI. **Gate:** opt-in safety tests and tool-unavailable graceful handling.

### M11 — Polish, packaging, release readiness
Full solution CI, clean Windows installer + portable self-contained ZIP artifacts, version/update documentation, developer/operator guides, recovery flows, error and stress tests, dependency/license/security review, final real and simulated end-to-end validation. **Gate:** complete builds/tests in CI, downloadable installable artifacts, documented manual hardware validation, no known critical defects.

## Operational use-case acceptance scenarios

Test and document these simulated observations:
1. Wired monitor reaches gateway and public IPs, remote wireless agent loses local AP: identify remote Wi-Fi/AP/backhaul segment; do not blame ISP.
2. All agents reach gateway but fail two public IPs and HTTPS: flag WAN/upstream/gateway forwarding, distinguish inability to determine precise cause.
3. Public IP reachability succeeds but DNS resolution fails: classify DNS path.
4. Both local gateway and WAN fail on multiple independent local wired agents: flag gateway/LAN with uncertain underlying hardware cause.
5. One external endpoint fails while other endpoints work: avoid calling a network-wide outage.
6. MoCA management unavailable: system continues useful monitoring and accurately displays unsupported telemetry.
7. Remote agent loses controller connectivity and later returns: data is retained and synchronized without duplicate incidents.
8. Every incident includes start/end, duration, samples, impacted agents/targets, probable segments, confidence and contrary evidence.

## Definition of done

All M1–M11 are complete with actual implementation and passing CI, final release artifacts available, and `docs/PROGRESS.md` links to evidence. If external hardware testing cannot be performed, mark that specific validation pending and do not claim full end-to-end device verification. Provide a summary of completed milestone commits, tests, artifact locations, unresolved risks, and setup steps.

## Session boundaries and handoff

Do not stop just because a milestone was committed. Continue to the next. Before session termination, always commit current coherent work (even a checkpoint), update `docs/PROGRESS.md` with exact current state and next actionable task, and push if allowed. Do not claim that Codex will run indefinitely or resume by itself when the environment stops it. On a subsequent Codex session, the kickoff prompt can simply say: "Read AGENTS.md and docs/PROGRESS.md; resume with the next incomplete milestone and continue autonomously."
